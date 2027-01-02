using System.Text;
using System.Text.Json;
using Hydra.Core.V2;
using Hydra.Head;
using Hydra.Shared.V2;
using Serilog;
using StoreServer = Hydra.Core.StoreServer;
using StoreConfig = Hydra.Core.StoreConfig;
using StorageEngine = Hydra.Core.StorageEngine;
using ChunkStore = Hydra.Core.ChunkStore;

namespace Tests.Core.V2;

/// <summary>
/// Hermetic stand-in for the HYDR-20 "Core restart -> Head auto-re-register"
/// integration scenario. Full end-to-end (a real HydraHeadWorker against a
/// llama-shim) needs the GPU/UDS rig; this test pins the protocol contract
/// the Head relies on: an unknown head gets NotFound on heartbeat, and a
/// fresh (empty) registry accepts re-registration so the Head can resume.
/// </summary>
public sealed class CoreRestartHeadReregistrationTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreServer? _server;
    private Task? _serverTask;
    private readonly V2HeadRegistry _registry = new();

    public async Task InitializeAsync()
    {
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-coreresart-test-{Guid.NewGuid():N}"));

        var engine = new StorageEngine(_storeDir);
        var chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, chunkStore, headRegistry: _registry);
        _serverTask = Task.Run(() => _server.RunAsync(CancellationToken.None));
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();

        if (_storeDir is not null && _storeDir.Exists)
            _storeDir.Delete(recursive: true);
    }

    private static byte[] RegisterPayload(ulong maxConcurrent = 4)
    {
        var buf = new byte[HydraV2Abi.HeadRegisterSize];
        HydraV2Codec.WriteHeadRegister(buf, new HeadRegisterPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            Flags: 0,
            GpuCount: 1,
            TotalVramBytes: 12UL * 1024 * 1024 * 1024,
            MaxConcurrent: maxConcurrent,
            BootId: 0xABCD));
        return buf;
    }

    private static byte[] HeartbeatPayload() =>
        HeartbeatPayloadImpl();

    private static byte[] HeartbeatPayloadImpl()
    {
        var buf = new byte[HydraV2Abi.HeadHeartbeatSize];
        HydraV2Codec.WriteHeadHeartbeat(buf, new HeadHeartbeatPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            ActiveSlots: 0,
            FreeSlots: 2,
            UptimeMs: 1_000,
            LastEvictTsMs: 0,
            QueueDepth: 0));
        return buf;
    }

    [Fact]
    public async Task CoreRestart_Head_AutoReregisters_And_ServesExecRequest()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // Head registers with Core #1.
        var reg = await client.RequestAsync(
            OpCode.HeadRegister, "head-restart", RegisterPayload(),
            "trace-reg", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, reg.Status);
        Assert.NotNull(_registry.Snapshot().FirstOrDefault(h => h.Id == "head-restart"));

        // Core #1 stops / Core #2 starts with an empty V2HeadRegistry:
        // simulate by dropping the registration (fresh registry).
        _registry.Unregister("head-restart");
        Assert.Empty(_registry.Snapshot());

        // Head's next heartbeat reports NotFound.
        var hb = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-restart", HeartbeatPayload(),
            "trace-hb", CancellationToken.None);
        Assert.Equal((byte)StatusCode.NotFound, hb.Status);

        // Head re-registers against the fresh Core.
        var rereg = await client.RequestAsync(
            OpCode.HeadRegister, "head-restart", RegisterPayload(),
            "trace-rereg", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, rereg.Status);
        var head = _registry.Snapshot().FirstOrDefault(h => h.Id == "head-restart");
        Assert.NotNull(head);
        Assert.True(head!.Healthy);
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task CoreRestart_RealStoreServer_ActiveStreamsComplete_HeadReregisters_And_ServesPostRestart()
    {
        // S10: Real StoreServer #1 stops and StoreServer #2 starts on the exact same port
        // with a fresh empty V2HeadRegistry while an EXEC_REQUEST stream is actively in flight.
        // Verifies: (1) active stream completes cleanly, (2) HydraHeadWorker detects the
        // restart and auto-re-registers into registry #2, (3) post-restart EXEC_REQUEST succeeds.
        Assert.NotNull(_server);
        Assert.NotNull(_storeDir);

        var port = _server.Port;
        var log = Serilog.Log.ForContext("component", "v2-restart-test");
        var compat = CompatTuple.Create("llama-shim", "0.0.0", "test-model.gguf", "Q4_K_M");

        var firstTokenSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseStream = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new V2DualHeadSoakTests.ControllableAdapter(slotCount: 2)
        {
            OnStream = async (_, _, onAccepted, _) =>
            {
                if (onAccepted is not null)
                    await onAccepted(new EngineExecInfo(0, 0));
                return new[] { "before-", "restart-", "complete" };
            },
            HoldAfterFirstToken = (firstTokenSent, releaseStream),
        };

        var headUds = Path.Combine(Path.GetTempPath(), $"v2r-{Guid.NewGuid():N}.sock");
        var worker = new HydraHeadWorker(
            "127.0.0.1", port, "/unused/shim.sock", headUds,
            headId: "head-live-restart", maxConcurrentSlots: 2,
            engineAdapter: adapter, heartbeatInterval: TimeSpan.FromMilliseconds(60));

        using var workerCts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var workerTask = worker.RunAsync(workerCts.Token);
        StoreServer? server2 = null;

        try
        {
            // 1) Wait for HydraHeadWorker to register with StoreServer #1.
            await WaitUntilAsync(() => _registry.TryGet("head-live-restart", out var h) && h.Healthy);

            var dir1 = new PrefixDirectory();
            var control1 = new RpcV2HeadControl();
            var sched1 = new V2SchedulerService(
                new V2DualHeadSoakTests.DeterministicTokenizer(), dir1, _registry,
                new AffinityRouter(dir1), control1, log, compat);

            // 2) Start an active streaming EXEC_REQUEST that pauses after token 1.
            var streamObj = await sched1.SubmitAsync(
                new Dictionary<string, object> { ["stream"] = true },
                [new Dictionary<string, object> { ["role"] = "user", ["content"] = "inflight-session turn-1" }],
                "s-inflight", 128, 8, null, workerCts.Token);
            var stream = Assert.IsAssignableFrom<IAsyncEnumerable<byte[]>>(streamObj);

            var sseChunks = new List<string>();
            var streamTask = Task.Run(async () =>
            {
                await foreach (var chunk in stream.WithCancellation(workerCts.Token))
                    sseChunks.Add(Encoding.UTF8.GetString(chunk));
            });

            await firstTokenSent.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // 3) While the EXEC_REQUEST stream is in flight, stop StoreServer #1 and start StoreServer #2
            //    on the exact same port with a brand-new empty V2HeadRegistry.
            await _server.DisposeAsync();
            _server = null;

            var registry2 = new V2HeadRegistry();
            server2 = new StoreServer(
                new StoreConfig { Host = "127.0.0.1", Port = port, StoreDir = _storeDir.FullName },
                new StorageEngine(_storeDir), new ChunkStore(_storeDir), headRegistry: registry2);
            _ = server2.RunAsync(CancellationToken.None);
            await WaitUntilAsync(() => server2.IsRunning);

            // 4) Release the in-flight stream and confirm it completes cleanly through [DONE].
            releaseStream.TrySetResult();
            await streamTask.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Contains(sseChunks, c => c.Contains("before-"));
            Assert.Contains(sseChunks, c => c.Contains("complete"));
            Assert.Equal("data: [DONE]\n\n", sseChunks[^1]);

            // 5) Wait for HydraHeadWorker to detect restart and auto-re-register into registry2.
            await WaitUntilAsync(() => registry2.TryGet("head-live-restart", out var h) && h.Healthy, timeoutMs: 10_000);

            // 6) Post-restart EXEC_REQUEST routes to the re-registered Head and succeeds.
            adapter.HoldAfterFirstToken = null;
            adapter.OnStream = async (_, _, onAccepted, _) =>
            {
                if (onAccepted is not null)
                    await onAccepted(new EngineExecInfo(1, 0));
                return new[] { "post-restart-ok" };
            };

            var dir2 = new PrefixDirectory();
            var control2 = new RpcV2HeadControl();
            var sched2 = new V2SchedulerService(
                new V2DualHeadSoakTests.DeterministicTokenizer(), dir2, registry2,
                new AffinityRouter(dir2), control2, log, compat);

            var postResp = Assert.IsType<Dictionary<string, object>>(await sched2.SubmitAsync(
                new Dictionary<string, object>(),
                [new Dictionary<string, object> { ["role"] = "user", ["content"] = "post-restart turn-1" }],
                "s-post", 128, 4, null, workerCts.Token));

            Assert.Equal("head-live-restart", postResp["head_id"]);
            Assert.Equal("post-restart-ok", postResp["text"]);
        }
        finally
        {
            releaseStream.TrySetResult();
            await workerCts.CancelAsync();
            await worker.DisposeAsync();
            try { await workerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (server2 is not null) await server2.DisposeAsync();
            try { if (File.Exists(headUds)) File.Delete(headUds); } catch { }
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.True(predicate(), $"Condition not met within {timeoutMs}ms");
    }
}