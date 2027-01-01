using System.Runtime.CompilerServices;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>
/// Main Hydra.Head worker process. Registers with Hydra.Core, maintains
/// heartbeats, hosts an RpcServer for Main -> Head V2 control calls, and
/// dispatches execution requests to the engine adapter over UDS.
/// </summary>
public class HydraHeadWorker : IAsyncDisposable
{
    private readonly string _headId;
    private readonly string _coreHost;
    private readonly int _corePort;
    private readonly string _engineUdsPath;
    private readonly string _headRpcUdsPath;
    private RpcClient? _coreClient;
    private IEngineAdapter? _engineAdapter;
    private RpcServer? _rpcServer;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly long _bootId;
    private readonly DateTime _startTime;
    private int _maxConcurrentSlots = 4;
    private readonly bool _slotsExplicit;
    private readonly long _totalVramBytes;
    private int _activeSlots;
    private readonly string _engineKind;
    private readonly BasaltLaunchOptions? _basaltOptions;
    private string _engineVersion = "0.0.0";
    private string[] _capabilities = Array.Empty<string>();

    public HydraHeadWorker(string coreHost, int corePort, string engineUdsPath, string headRpcUdsPath,
        long totalVramBytes = 12L * 1024 * 1024 * 1024, string? headId = null, int? maxConcurrentSlots = null,
        string engineKind = "llama-shim", BasaltLaunchOptions? basaltOptions = null)
    {
        _engineKind = engineKind;
        _basaltOptions = basaltOptions;
        _slotsExplicit = maxConcurrentSlots.HasValue;
        if (maxConcurrentSlots.HasValue) _maxConcurrentSlots = Math.Max(1, maxConcurrentSlots.Value);
        _headId = string.IsNullOrWhiteSpace(headId) ? Environment.MachineName : headId;
        _coreHost = coreHost;
        _corePort = corePort;
        _engineUdsPath = engineUdsPath;
        _headRpcUdsPath = headRpcUdsPath;
        _totalVramBytes = totalVramBytes;
        _bootId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _startTime = DateTime.UtcNow;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        var token = linkedCts.Token;

        Console.WriteLine($"[Head] Boot ID: {_bootId}");

        await ConnectToCoreAsync(token);
        // Register last: Core routes to a Head as soon as it is registered.
        await InitializeEngineAdapterAsync(token);
        var rpcTask = RunRpcServerAsync(token);
        await RegisterWithCoreAsync(token);
        var heartbeatTask = HeartbeatLoopAsync(token);

        try
        {
            await Task.WhenAll(heartbeatTask, rpcTask);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[Head] Shutdown signal received");
        }
    }

    private async Task ConnectToCoreAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Connecting to Hydra.Core at {_coreHost}:{_corePort}");
        _coreClient = new RpcClient(_coreHost, _corePort);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await _coreClient.ConnectAsync(ct);
                Console.WriteLine("[Head] Connected to Hydra.Core");
                return;
            }
            catch (Exception ex) when (attempt < 4)
            {
                Console.WriteLine($"[Head] Connection attempt {attempt + 1} failed: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
            }
        }

        throw new InvalidOperationException("Failed to connect to Hydra.Core after 5 attempts");
    }

    private async Task<bool> RegisterWithCoreAsync(CancellationToken ct)
    {
        Console.WriteLine("[Head] Sending HEAD_REGISTER to Hydra.Core");
        var registerPayload = new HeadRegisterPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            Flags: 0,
            GpuCount: 1,
            TotalVramBytes: (ulong)_totalVramBytes,
            MaxConcurrent: (ushort)_maxConcurrentSlots,
            BootId: (ulong)_bootId,
            Endpoint: _headRpcUdsPath);

        var endpointBytes = System.Text.Encoding.UTF8.GetByteCount(_headRpcUdsPath);
        var payloadBytes = new byte[HydraV2Abi.HeadRegisterSize + endpointBytes];
        HydraV2Codec.WriteHeadRegister(payloadBytes, registerPayload);

        // HYDR-13: registration must never take the head down. Core may still
        // be booting (or an older Core without 0x50/0x51 dispatch may be up),
        // so retry with exponential backoff and degrade to a warning: the head
        // keeps serving locally and stays invisible to V2 scheduling until a
        // later registration succeeds.
        const int maxAttempts = 5;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var manifest = System.Text.Json.JsonSerializer.Serialize(new
        {
            engine = _engineKind,
            engine_version = _engineVersion,
            model_alias = Environment.GetEnvironmentVariable("HYDRA_V2_MODEL_ALIAS"),
            weights_id = Environment.GetEnvironmentVariable("HYDRA_V2_WEIGHTS_ID"),
            kv_quant = Environment.GetEnvironmentVariable("HYDRA_V2_KV_QUANT"),
            max_slots = _maxConcurrentSlots,
            capabilities = _capabilities,
        });
        var response = await _coreClient!.RequestAsync(
                    OpCode.HeadRegister, _headId, payloadBytes, traceId: manifest, ct,
                    requestTimeoutOverride: TimeSpan.FromSeconds(15), payloadIdleBudget: null);

                if ((StatusCode)response.Status == StatusCode.Ok)
                {
                    Console.WriteLine("[Head] Successfully registered with Hydra.Core");
                    return true;
                }

                Console.WriteLine($"[Head] HEAD_REGISTER rejected by Core (status {response.Status}); attempt {attempt + 1}/{maxAttempts}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Head] HEAD_REGISTER attempt {attempt + 1}/{maxAttempts} failed: {ex.Message}");
            }

            if (attempt < maxAttempts - 1)
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }

        Console.WriteLine($"[Head] WARNING: not registered with Hydra.Core after {maxAttempts} attempts; continuing unregistered (V2 scheduling will not see this head)");
        return false;
    }

    private async Task InitializeEngineAdapterAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Initializing engine adapter ({_engineKind}) for {_engineUdsPath}");
        if (string.Equals(_engineKind, "basalt", StringComparison.OrdinalIgnoreCase))
        {
            var opts = _basaltOptions ?? new BasaltLaunchOptions
            {
                BinaryPath = Environment.GetEnvironmentVariable("BASALT_BINARY") ?? "basalt",
                ModelPath = Environment.GetEnvironmentVariable("BASALT_MODEL"),
                MaxRunning = _maxConcurrentSlots,
            };
            var adapter = new BasaltPipeAdapter(opts);
            if (!string.IsNullOrWhiteSpace(opts.ModelPath))
            {
                try
                {
                    var tok = new BasaltTokenizer(opts.ModelPath);
                    adapter.SetTokenizer(null, ids => tok.DecodeTokenBytes((int)ids[0])); // per-token
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[Head] BasaltTokenizer init failed: {ex.Message}");
                }
            }
            _engineAdapter = adapter;
        }
        else
        {
            _engineAdapter = new LlamaShimAdapter(_engineUdsPath);
        }
        await _engineAdapter.StartAsync(ct);
        if (string.Equals(_engineKind, "basalt", StringComparison.OrdinalIgnoreCase))
        {
            _engineVersion = _engineAdapter is BasaltPipeAdapter bpa && bpa.Info.TryGetValue("version", out var v) ? v
                : (Environment.GetEnvironmentVariable("HYDRA_V2_ENGINE_VERSION") ?? "0.11.0");
            _capabilities = new[] { "batch", "text_prompt" };
            if (_basaltOptions?.Grammar is not null) _capabilities = _capabilities.Concat(new[]{"grammar"}).ToArray();
            if (_basaltOptions?.Vision is not null) _capabilities = _capabilities.Concat(new[]{"vision"}).ToArray();
        }
        else
        {
            _engineVersion = Environment.GetEnvironmentVariable("HYDRA_V2_ENGINE_VERSION") ?? "0.0.0";
            _capabilities = Array.Empty<string>();
        }
        if (!_slotsExplicit && _engineAdapter is IEngineAdapter engAdapter)
        {
            var slots = await engAdapter.GetSlotsAsync(ct);
            _maxConcurrentSlots = Math.Max(1, slots);
            Console.WriteLine($"[Head] Adopted engine slot count: {_maxConcurrentSlots}");
        }
        Console.WriteLine("[Head] Engine adapter initialized");
    }

    private async Task ReconnectAndRegisterAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                try { if (_coreClient != null) await _coreClient.DisposeAsync(); } catch { }
                _coreClient = null;
                await ConnectToCoreAsync(ct);
                if (await RegisterWithCoreAsync(ct))
                {
                    Console.WriteLine("[Head] Reconnected and re-registered with Hydra.Core");
                    return;
                }
                Console.WriteLine("[Head] Reconnect: registration not yet successful; retrying with backoff");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Head] Reconnect attempt failed: {ex.Message}; retrying with backoff");
            }

            var delaySeconds = Math.Min(16, 1 << Math.Min(attempt, 4));
            attempt++;
            try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        Console.WriteLine("[Head] Starting heartbeat loop");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                // No heartbeat without an engine: Core drops this Head from routing
                // and takes it back on the first heartbeat after the engine returns.
                if (_engineAdapter is ITokenTraceAdapter engine && !await engine.ProbeAsync(ct))
                {
                    Console.WriteLine("[Head] Engine is not answering; heartbeat skipped");
                    continue;
                }
                var uptime = DateTime.UtcNow - _startTime;
                var payload = new HeadHeartbeatPayload(
                    AbiVersion: HydraV2Abi.AbiVersion,
                    ActiveSlots: (ushort)_activeSlots,
                    FreeSlots: (ushort)Math.Max(0, _maxConcurrentSlots - _activeSlots),
                    UptimeMs: (ulong)uptime.TotalMilliseconds,
                    LastEvictTsMs: 0,
                    QueueDepth: 0);
                var payloadBytes = new byte[HydraV2Abi.HeadHeartbeatSize];
                HydraV2Codec.WriteHeadHeartbeat(payloadBytes, payload);
                var response = await _coreClient!.RequestAsync(OpCode.HeadHeartbeat, _headId,
                    payloadBytes, traceId: "", ct);
                if ((StatusCode)response.Status == StatusCode.NotFound)
                {
                    Console.WriteLine("[Head] Core reports unknown head (Core restarted); reconnecting");
                    await ReconnectAndRegisterAsync(ct);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Console.WriteLine($"[Head] Heartbeat failed: {ex.Message}; reconnecting");
                await ReconnectAndRegisterAsync(ct);
            }
        }
        Console.WriteLine("[Head] Heartbeat loop stopped");
    }

    private async Task RunRpcServerAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Hosting V2 RPC endpoint at {_headRpcUdsPath}");
        // "host:port" when Core is on another machine, otherwise a UDS path.
        var colon = _headRpcUdsPath.LastIndexOf(':');
        _rpcServer = !_headRpcUdsPath.Contains('/') && colon > 0
            ? new HeadRpcServer(this, _headRpcUdsPath[..colon], int.Parse(_headRpcUdsPath[(colon + 1)..]))
            : new HeadRpcServer(this, _headRpcUdsPath);
        await _rpcServer.RunAsync(ct);
    }

    /// <summary>Bridge a Main V2 EXEC_REQUEST to the engine, token by token.</summary>
    internal async IAsyncEnumerable<EngineToken> ExecuteViaAdapterAsync(
        ulong requestId, ExecRequestPayload exec, ReadOnlyMemory<byte> trace,
        Func<EngineExecInfo, Task> onAccepted, [EnumeratorCancellation] CancellationToken ct)
    {
        if (_engineAdapter is not ITokenTraceAdapter { IsHealthy: true } adapter)
            throw new InvalidOperationException("Engine adapter is not ready for token-trace execution");

        Interlocked.Increment(ref _activeSlots);
        var produced = 0;
        try
        {
            await foreach (var token in adapter.ExecuteWithTraceAsync(exec, trace, ct, onAccepted))
            {
                produced++;
                yield return token;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeSlots);
            Console.WriteLine($"[Head] request {requestId} ended: {produced} tokens");
        }
    }

    internal Task AbortViaAdapterAsync(ulong requestId, byte reason, CancellationToken ct)
    {
        var adapter = _engineAdapter ?? throw new InvalidOperationException("Engine adapter not initialized");
        return adapter.AbortAsync(requestId, reason, ct);
    }

    internal Task EvictSlotViaAdapterAsync(int slotId, CancellationToken ct)
    {
        if (_engineAdapter is IEngineAdapter adapter)
            return adapter.EvictSlotAsync(slotId, ct);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _stopCts.Cancel();
        if (_rpcServer is not null) await _rpcServer.DisposeAsync();
        if (_engineAdapter is not null) await _engineAdapter.DisposeAsync();
        if (_coreClient is not null) await _coreClient.DisposeAsync();
        _stopCts.Dispose();
        Console.WriteLine("[Head] Disposed");
    }
}
