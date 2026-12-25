using Hydra.Core.Controllers;
using Hydra.Core.Caching;
using Hydra.Core.Models;
using Hydra.Core.Repositories;
using Hydra.Shared;
using Hydra.Core.Services;
using Hydra.Core.V2;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace Hydra.Core.Extensions;

public static class CoordinatorServiceExtensions
{
    public static IServiceCollection AddCoordinator(this IServiceCollection services, CoordinatorConfig config, V2HeadRegistry? headRegistry = null)
    {
		// Config
		services.AddSingleton(config);

		// Sync global chunk size constants
		if (config.EnableChunks)
		{
			ChunkEngine.CHUNK_SIZE = config.ChunkSize;
			ChunkConstants.ChunkSize = config.ChunkSize;
		}

		// HTTP client factory for llama-server health/chat calls
		services.AddHttpClient();

		// Gap 2-A: Restore sessions from Store on startup
        services.AddSingleton(sp =>
        {
            var cfg = sp.GetRequiredService<CoordinatorConfig>();
            var ledger = sp.GetRequiredService<ISessionLedger>();
            var log = Serilog.Log.ForContext("component", "startup");
            _ = Task.Run(async () =>
            {
                try
                {
                    await ledger.RestoreFromStoreAsync(cfg.StoreHost, cfg.StorePort, CancellationToken.None);
                    log.Information("session_table_restored Count={Count}", ledger.ActiveCount);
                }
                catch (Exception ex)
                {
                    log.Warning(ex, "session_table_restore_failed");
                }
            });
            return ledger;
        });

        // Repositories
        services.AddSingleton<ISessionLedger, SessionLedger>();
        services.AddSingleton<IWorkerTracker>(sp =>
        {
            var cfg = sp.GetRequiredService<CoordinatorConfig>();
            var tracker = new WorkerTracker(cfg.WorkerErrorThreshold);
            foreach (var w in cfg.Workers)
                tracker.InitWorker(w.Name, w.Slots);
            return tracker;
        });

        // Services
        services.AddSingleton<ICompletionProxyService>(sp => new CompletionProxyService(config.LlamaRequestTimeoutS));
        if (config.V2Enabled)
        {
            RegisterV2Scheduler(services, headRegistry);
        }
        else
        {
            // V1 path is byte-for-byte unchanged when HYDRA_V2_ENABLED is false.
            services.AddSingleton<IWorkerScheduler, WorkerSchedulerService>(sp =>
            {
                var cfg = sp.GetRequiredService<CoordinatorConfig>();
                var ledger = sp.GetRequiredService<ISessionLedger>();
                var tracker = sp.GetRequiredService<IWorkerTracker>();
                var proxy = sp.GetRequiredService<ICompletionProxyService>();
                var health = sp.GetRequiredService<IHealthMonitorService>();
                var storeClient = new Hydra.Shared.RpcClient(cfg.StoreHost, cfg.StorePort);
                var log = Serilog.Log.ForContext("component", "coordinator");
                var chunkCache = cfg.EnableChunks
                    ? sp.GetRequiredService<LocalChunkCache>()
                    : null;
                return new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, storeClient, sp, log, chunkCache);
            });
        }

		services.AddSingleton<IHealthMonitorService, HealthMonitorService>(sp =>
		{
			var cfg = sp.GetRequiredService<CoordinatorConfig>();
			var tracker = sp.GetRequiredService<IWorkerTracker>();
			var httpFactory = sp.GetRequiredService<IHttpClientFactory>();
			var log = Serilog.Log.ForContext("component", "health");
			return new HealthMonitorService(cfg, cfg.Workers, tracker, httpFactory, log);
		});
        // V2 Heads report liveness over the binary RPC; polling V1 workers would
        // open the internal HTTP connections V2 exists to remove.
        if (!config.V2Enabled)
            services.AddHostedService(sp => (HealthMonitorService)sp.GetRequiredService<IHealthMonitorService>());

        // Session eviction background loop (Gap 5)
        services.AddSingleton<SessionEvictionService>(sp =>
        {
            var cfg = sp.GetRequiredService<CoordinatorConfig>();
            var ledger = sp.GetRequiredService<ISessionLedger>();
            var tracker = sp.GetRequiredService<IWorkerTracker>();
            var scheduler = sp.GetRequiredService<IWorkerScheduler>();
            var log = Serilog.Log.ForContext("component", "eviction");
            return new SessionEvictionService(cfg, ledger, tracker, scheduler, log);
        });
        if (!config.V2Enabled)
            services.AddHostedService(sp => sp.GetRequiredService<SessionEvictionService>());

        // Two-tier chunk cache (M3-P1 #332). L1 = tmpfs byte-LRU; L2 = PG
        // chunk_data_l2 age-LRU. Falls back to L1-only if the L2 backend
        // is disabled (HYDRA_CHUNK_CACHE_BACKEND=fs) or the PG connection
        // cannot be reached. We register IContentChunkStore conditionally
        // (so GetService<>() returns null when the L2 is unavailable) and
        // the LocalChunkCache facade handles the null L2 path.
        services.AddSingleton<LocalFsChunkCache>(_ =>
        {
            var cfg = new ChunkCacheConfig();
            return new LocalFsChunkCache(cfg.L1Dir, cfg.L1MaxBytes);
        });
        var l2Cfg = new ChunkCacheConfig();
        if (!string.Equals(l2Cfg.L2Backend, "fs", StringComparison.OrdinalIgnoreCase))
        {
            // Probe PG at boot. NpgsqlDataSourceBuilder.Build() is lazy and
            // opens no connection, so we open one here to catch unreachable
            // PG and fall back to L1-only (graceful degradation).
            var l2 = new PgChunkCache(l2Cfg);
            if (l2.TryProbe())
            {
                services.AddSingleton<IContentChunkStore>(l2);
            }
            else
            {
                Serilog.Log.ForContext("component", "chunkcache")
                    .Warning("L2 PG unreachable at boot; running with L1-only cache");
                l2.Dispose();
            }
        }
        services.AddSingleton<LocalChunkCache>(sp => new LocalChunkCache(
            sp.GetRequiredService<LocalFsChunkCache>(),
            sp.GetService<IContentChunkStore>()));

        // Periodic L1 LRU sweep (#615): the tmpfs byte-LRU eviction must run
        // on a timer or the L1 (and the shared /mnt/llm-ram mount) fills and
        // KV saves fail with ENOSPC. Logs chunk_cache_lru_sweep every 45 s.
        services.AddSingleton<ChunkCacheSweepService>(sp =>
        {
            var log = Serilog.Log.ForContext("component", "chunkcache");
            return new ChunkCacheSweepService(sp.GetRequiredService<LocalChunkCache>(), log);
        });
        services.AddHostedService(sp => sp.GetRequiredService<ChunkCacheSweepService>());

        // Scheduler background runner
        services.AddHostedService<SchedulerBackgroundRunner>();

        // Controllers
        services.AddControllers()
            .AddApplicationPart(typeof(CompletionsController).Assembly)
            .AddControllersAsServices();

        return services;
    }

    /// <summary>
    /// HYDRA_V2_ENABLED=true: register the parallel V2 scheduler and its
    /// metadata-only directory. No V1 scheduler/Store/HTTP-proxy construction.
    /// </summary>
    private static void RegisterV2Scheduler(IServiceCollection services, V2HeadRegistry? headRegistry = null)
    {
        services.AddSingleton<PrefixDirectory>();
        // HYDR-13: use the registry instance the RPC layer (StoreServer)
        // dispatches HEAD_REGISTER/HEAD_HEARTBEAT into, so the V2 scheduler
        // sees the same heads. Fall back to a fresh registry when the host
        // did not supply one.
        services.AddSingleton(headRegistry ?? new V2HeadRegistry());
        services.AddSingleton<AffinityRouter>();
        services.AddSingleton<IV2HeadControl, RpcV2HeadControl>();
        services.AddSingleton<IV2Tokenizer>(_ => new VocabLlamaTokenizer(
            Environment.GetEnvironmentVariable("HYDRA_V2_MODEL_PATH")
                ?? throw new InvalidOperationException("HYDRA_V2_MODEL_PATH is required when HYDRA_V2_ENABLED=true"),
            Environment.GetEnvironmentVariable("HYDRA_V2_LIBLLAMA")));
        services.AddSingleton<IWorkerScheduler>(sp => new V2SchedulerService(
            sp.GetRequiredService<IV2Tokenizer>(),
            sp.GetRequiredService<PrefixDirectory>(),
            sp.GetRequiredService<V2HeadRegistry>(),
            sp.GetRequiredService<AffinityRouter>(),
            sp.GetRequiredService<IV2HeadControl>(),
            Serilog.Log.ForContext("component", "v2-scheduler")));
        Serilog.Log.Information("scheduler_registration mode=V2 (V1 scheduler bypassed)");
    }
}

/// <summary>
/// Background-service wrapper that starts the scheduler's RunAsync loop.
/// </summary>
internal sealed class SchedulerBackgroundRunner : BackgroundService
{
    private readonly IWorkerScheduler _scheduler;
    public SchedulerBackgroundRunner(IWorkerScheduler s) => _scheduler = s;
    protected override Task ExecuteAsync(CancellationToken ct) => _scheduler.RunAsync(ct);
}
