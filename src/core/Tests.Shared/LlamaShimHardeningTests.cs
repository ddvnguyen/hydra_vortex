using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Hydra.Core;
using Hydra.Core.V2;
using Hydra.Head;
using Hydra.Shared;
using Hydra.Shared.V2;
using Xunit;

namespace Tests.Shared;

public sealed class LlamaShimHardeningTests
{
    private static string TempPath(string prefix, string ext = ".sock") =>
        Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}{ext}");

    private sealed class FakeUdsShim : IAsyncDisposable
    {
        private readonly string _udsPath;
        private readonly Socket _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptTask;
        private readonly Func<OpCode, string, byte[], Socket, CancellationToken, Task> _handler;

        public FakeUdsShim(string udsPath, Func<OpCode, string, byte[], Socket, CancellationToken, Task> handler)
        {
            _udsPath = udsPath;
            _handler = handler;
            if (File.Exists(udsPath)) File.Delete(udsPath);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(udsPath));
            _listener.Listen(16);
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }

        private async Task AcceptLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                Socket client;
                try { client = await _listener.AcceptAsync(ct); }
                catch { break; }
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
        }

        private async Task HandleClientAsync(Socket s, CancellationToken ct)
        {
            using (s)
            {
                try
                {
                    var hdr = new byte[Protocol.REQUEST_HEADER_SIZE];
                    await ReadExactAsync(s, hdr, ct);
                    var req = Protocol.ReadRequest(hdr);
                    var keyBytes = req.KeyLen > 0 ? new byte[req.KeyLen] : [];
                    if (keyBytes.Length > 0) await ReadExactAsync(s, keyBytes, ct);
                    var payload = req.PayloadLen > 0 ? new byte[req.PayloadLen] : [];
                    if (payload.Length > 0) await ReadExactAsync(s, payload, ct);
                    var trace = req.TraceLen > 0 ? new byte[req.TraceLen] : [];
                    if (trace.Length > 0) await ReadExactAsync(s, trace, ct);
                    await _handler((OpCode)req.Op, Encoding.UTF8.GetString(keyBytes), payload, s, ct);
                }
                catch { }
            }
        }

        public static async Task WriteResponseAsync(Socket s, StatusCode status, string meta, CancellationToken ct)
        {
            var metaBytes = Encoding.UTF8.GetBytes(meta);
            var buf = new byte[Protocol.RESPONSE_HEADER_SIZE + metaBytes.Length];
            Protocol.WriteResponse(buf.AsSpan(0, Protocol.RESPONSE_HEADER_SIZE), (byte)status, (uint)metaBytes.Length, 0);
            metaBytes.CopyTo(buf, Protocol.RESPONSE_HEADER_SIZE);
            await s.SendAsync(buf, SocketFlags.None, ct);
        }

        private static async Task ReadExactAsync(Socket s, byte[] buf, CancellationToken ct)
        {
            var got = 0;
            while (got < buf.Length)
            {
                var n = await s.ReceiveAsync(buf.AsMemory(got), SocketFlags.None, ct);
                if (n <= 0) throw new EndOfStreamException();
                got += n;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Dispose();
            try { await _acceptTask; } catch { }
            _cts.Dispose();
            try { if (File.Exists(_udsPath)) File.Delete(_udsPath); } catch { }
        }
    }

    [Fact]
    public async Task ProbeAsync_Fails_WhenModelLoadedFalse_AndClearsIsHealthy()
    {
        var uds = TempPath("shim-probe-unloaded");
        var modelLoaded = true;
        await using var shim = new FakeUdsShim(uds, async (op, _, _, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                var json = $"{{\"engine\":\"llama-shim\",\"abi\":1,\"model_loaded\":{(modelLoaded ? "true" : "false")},\"slots\":4,\"in_flight\":0,\"last_progress_ns\":0,\"now_ns\":1000,\"instance_id\":101}}";
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok, json, ct);
            }
        });

        var unhealthyReasons = new ConcurrentQueue<string>();
        await using var adapter = new LlamaShimAdapter(uds, new LlamaShimAdapterOptions
        {
            StartupProbeAttempts = 5,
            StartupProbeInterval = TimeSpan.FromMilliseconds(50),
        });
        adapter.UnhealthyDetected += r => unhealthyReasons.Enqueue(r);

        await adapter.StartAsync(CancellationToken.None);
        Assert.True(adapter.IsHealthy);
        Assert.Equal(101UL, adapter.LastInstanceId);

        modelLoaded = false;
        Assert.False(await adapter.ProbeAsync(CancellationToken.None));
        Assert.False(adapter.IsHealthy);
        Assert.Single(unhealthyReasons);
    }

    [Fact]
    public async Task ProbeAsync_Fails_WhenActiveDecodeStalled_AndClearsIsHealthy()
    {
        var uds = TempPath("shim-probe-stall");
        var stalled = false;
        await using var shim = new FakeUdsShim(uds, async (op, _, _, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                var lastProgress = 1_000_000_000L;
                var nowNs = stalled ? 2_500_000_000L : 1_050_000_000L;
                var json = $"{{\"engine\":\"llama-shim\",\"abi\":1,\"model_loaded\":true,\"slots\":4,\"in_flight\":1,\"last_progress_ns\":{lastProgress},\"now_ns\":{nowNs},\"instance_id\":202}}";
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok, json, ct);
            }
        });

        await using var adapter = new LlamaShimAdapter(uds, new LlamaShimAdapterOptions
        {
            StallThreshold = TimeSpan.FromMilliseconds(500),
            StartupProbeAttempts = 5,
            StartupProbeInterval = TimeSpan.FromMilliseconds(50),
        });
        await adapter.StartAsync(CancellationToken.None);
        Assert.True(await adapter.ProbeAsync(CancellationToken.None));
        Assert.True(adapter.IsHealthy);

        stalled = true;
        Assert.False(await adapter.ProbeAsync(CancellationToken.None));
        Assert.False(adapter.IsHealthy);
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_MapsPreAcceptanceCrash_ToEngineUnavailableException_AndClearsIsHealthy()
    {
        var uds = TempPath("shim-preaccept-crash");
        await using var shim = new FakeUdsShim(uds, async (op, _, _, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"engine":"llama-shim","abi":1,"model_loaded":true,"slots":4,"in_flight":0,"last_progress_ns":0,"now_ns":1000,"instance_id":303}""", ct);
            }
            else if (op == OpCode.ExecRequest)
            {
                // Simulate shim crash immediately before sending acceptance header.
                sock.Close();
            }
        });

        await using var adapter = new LlamaShimAdapter(uds, new LlamaShimAdapterOptions
        {
            StartupProbeAttempts = 5,
            StartupProbeInterval = TimeSpan.FromMilliseconds(50),
        });
        await adapter.StartAsync(CancellationToken.None);
        Assert.True(adapter.IsHealthy);

        var req = new ExecRequestPayload(HydraV2Abi.AbiVersion, 0, 0, 12345, 4, 0f, 1f);
        await Assert.ThrowsAsync<EngineUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.ExecuteWithTraceAsync(req, Encoding.UTF8.GetBytes("hi"), CancellationToken.None))
            {
            }
        });
        Assert.False(adapter.IsHealthy);
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_InterTokenTimeout_ClearsIsHealthy()
    {
        var uds = TempPath("shim-intertoken-timeout");
        await using var shim = new FakeUdsShim(uds, async (op, _, _, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"engine":"llama-shim","abi":1,"model_loaded":true,"slots":4,"in_flight":0,"last_progress_ns":0,"now_ns":1000,"instance_id":404}""", ct);
            }
            else if (op == OpCode.ExecRequest)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"slot_id":0,"prompt_tokens":1,"cached_tokens":0,"evicted_slot":-1}""", ct);
                // Send 1 token frame, then wedge before token 2.
                var text = Encoding.UTF8.GetBytes("a");
                var frame = new byte[4 + HydraV2Abi.TokenEventSize + text.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(HydraV2Abi.TokenEventSize + text.Length));
                HydraV2Codec.WriteTokenEvent(frame.AsSpan(4, HydraV2Abi.TokenEventSize), new TokenEventPayload(12345, 1, 1, 0f));
                text.CopyTo(frame, 4 + HydraV2Abi.TokenEventSize);
                await sock.SendAsync(frame, SocketFlags.None, ct);
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
        });

        await using var adapter = new LlamaShimAdapter(uds, new LlamaShimAdapterOptions
        {
            PrefillTimeout = TimeSpan.FromSeconds(2),
            InterTokenTimeout = TimeSpan.FromMilliseconds(250),
            StartupProbeAttempts = 5,
            StartupProbeInterval = TimeSpan.FromMilliseconds(50),
        });
        await adapter.StartAsync(CancellationToken.None);

        var req = new ExecRequestPayload(HydraV2Abi.AbiVersion, 0, 0, 12345, 4, 0f, 1f);
        var received = 0;
        await Assert.ThrowsAsync<TimeoutException>(async () =>
        {
            await foreach (var _ in adapter.ExecuteWithTraceAsync(req, Encoding.UTF8.GetBytes("hi"), CancellationToken.None))
                received++;
        });
        Assert.Equal(1, received);
        Assert.False(adapter.IsHealthy);
    }

    [Fact]
    public async Task Supervisor_CleansStaleFiles_RestartsWithBackoff_AndTripsCircuitBreaker()
    {
        var uds = TempPath("sup-cb");
        var shmName = $"/hydra-test-cb-{Guid.NewGuid():N}";
        var shmFile = Path.Combine("/dev/shm", shmName.TrimStart('/'));
        await File.WriteAllTextAsync(uds, "stale-uds");
        await File.WriteAllTextAsync(shmFile, "stale-shm");

        // Script exits immediately with code 1 to trigger crash loop.
        var scriptPath = TempPath("fake-crash-shim", ".sh");
        await File.WriteAllTextAsync(scriptPath, "#!/usr/bin/env bash\nexit 1\n");
        File.SetUnixFileMode(scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            await using var sup = new LlamaShimSupervisor(new LlamaShimOptions
            {
                BinaryPath = scriptPath,
                ModelPath = "dummy.gguf",
                UdsPath = uds,
                ShmName = shmName,
                InitialBackoff = TimeSpan.FromMilliseconds(20),
                MaxBackoff = TimeSpan.FromMilliseconds(40),
                MaxConsecutiveFailures = 2,
                StopGracePeriod = TimeSpan.FromMilliseconds(200),
            });

            await sup.EnsureStartedAsync(CancellationToken.None);
            Assert.False(File.Exists(uds));
            Assert.False(File.Exists(shmFile));

            Assert.True(await sup.RecoverAsync("crash-1", CancellationToken.None));
            Assert.True(await sup.RecoverAsync("crash-2", CancellationToken.None));
            Assert.False(sup.IsCircuitOpen);

            // Third consecutive failure exceeds MaxConsecutiveFailures (2) -> circuit opens.
            Assert.False(await sup.RecoverAsync("crash-3", CancellationToken.None));
            Assert.True(sup.IsCircuitOpen);
            Assert.Equal(2, sup.RestartCount);
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { }
            try { File.Delete(uds); } catch { }
            try { File.Delete(shmFile); } catch { }
        }
    }

    [Fact]
    public async Task Supervisor_EscalatesSigtermToSigkill_WhenChildIgnoresSigterm()
    {
        var uds = TempPath("sup-sigkill");
        var scriptPath = TempPath("fake-wedged-shim", ".sh");
        await File.WriteAllTextAsync(scriptPath, "#!/usr/bin/env bash\ntrap '' TERM\nsleep 30\n");
        File.SetUnixFileMode(scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        try
        {
            await using var sup = new LlamaShimSupervisor(new LlamaShimOptions
            {
                BinaryPath = scriptPath,
                ModelPath = "dummy.gguf",
                UdsPath = uds,
                StopGracePeriod = TimeSpan.FromMilliseconds(250),
            });

            await sup.EnsureStartedAsync(CancellationToken.None);
            var pid = sup.CurrentProcessId;
            Assert.NotNull(pid);
            Assert.True(sup.IsProcessAlive);

            var sw = Stopwatch.StartNew();
            await sup.StopAsync(CancellationToken.None);
            sw.Stop();

            Assert.False(sup.IsProcessAlive);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"StopAsync took too long: {sw.Elapsed}");
        }
        finally
        {
            try { File.Delete(scriptPath); } catch { }
            try { File.Delete(uds); } catch { }
        }
    }

    [Fact]
    public async Task Supervisor_AttachOnlyMode_DoesNotSpawnProcess()
    {
        var uds = TempPath("sup-attach");
        await using var sup = new LlamaShimSupervisor(new LlamaShimOptions { UdsPath = uds });
        Assert.False(sup.IsManaged);
        await sup.EnsureStartedAsync(CancellationToken.None);
        Assert.Null(sup.CurrentProcessId);
        Assert.False(await sup.RecoverAsync("test", CancellationToken.None));
    }

    [Fact]
    public async Task HydraHeadWorker_RpcServerFault_CancelsHeartbeatLoopImmediately()
    {
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-rpcfault-{Guid.NewGuid():N}"));
        var engine = new StorageEngine(storeDir);
        var chunkStore = new ChunkStore(storeDir);
        var registry = new V2HeadRegistry();
        var cfg = new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName };
        await using var coreServer = new StoreServer(cfg, engine, chunkStore, headRegistry: registry);
        var coreTask = Task.Run(() => coreServer.RunAsync(CancellationToken.None));
        await Task.Delay(200);

        var uds = TempPath("worker-rpcfault-shim");
        var headRpc = TempPath("worker-rpcfault-head");
        await using var shim = new FakeUdsShim(uds, async (op, _, _, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"engine":"llama-shim","abi":1,"model_loaded":true,"slots":4,"in_flight":0,"last_progress_ns":0,"now_ns":1000,"instance_id":505}""", ct);
            }
        });

        await using var worker = new HydraHeadWorker(
            "127.0.0.1", coreServer.Port, uds, headRpc,
            headId: "head-rpc-fault",
            adapterOptions: new LlamaShimAdapterOptions { StartupProbeAttempts = 5, StartupProbeInterval = TimeSpan.FromMilliseconds(50) },
            heartbeatInterval: TimeSpan.FromMilliseconds(100));

        worker.RpcServerRunnerOverride = async ct =>
        {
            await Task.Delay(150, ct);
            throw new InvalidOperationException("simulated HeadRpcServer fault");
        };

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<InvalidOperationException>(() => worker.RunAsync(CancellationToken.None));
        sw.Stop();
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"RunAsync did not abort promptly on RPC fault: {sw.Elapsed}");

        await coreServer.DisposeAsync();
        try { await coreTask; } catch { }
        if (storeDir.Exists) storeDir.Delete(recursive: true);
    }

    [Fact]
    public async Task HeadRpcServer_ClientEofDuringExec_CancelsAndForwardsAbort()
    {
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-eofabort-{Guid.NewGuid():N}"));
        var engine = new StorageEngine(storeDir);
        var chunkStore = new ChunkStore(storeDir);
        var registry = new V2HeadRegistry();
        var cfg = new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName };
        await using var coreServer = new StoreServer(cfg, engine, chunkStore, headRegistry: registry);
        var coreTask = Task.Run(() => coreServer.RunAsync(CancellationToken.None));
        await Task.Delay(200);

        var abortReceived = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var uds = TempPath("eof-abort-shim");
        var headRpc = TempPath("eof-abort-head");

        await using var shim = new FakeUdsShim(uds, async (op, _, payload, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"engine":"llama-shim","abi":1,"model_loaded":true,"slots":4,"in_flight":0,"last_progress_ns":0,"now_ns":1000,"instance_id":606}""", ct);
            }
            else if (op == OpCode.ExecRequest)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"slot_id":0,"prompt_tokens":2,"cached_tokens":0,"evicted_slot":-1}""", ct);
                execStarted.TrySetResult();
                // Simulate long prefill until aborted or cancelled.
                await Task.Delay(TimeSpan.FromSeconds(10), ct);
            }
            else if (op == OpCode.Abort)
            {
                var ab = HydraV2Codec.ReadAbort(payload);
                abortReceived.TrySetResult(ab.RequestId);
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok, "", ct);
            }
        });

        using var workerCts = new CancellationTokenSource();
        await using var worker = new HydraHeadWorker(
            "127.0.0.1", coreServer.Port, uds, headRpc,
            headId: "head-eof-abort",
            adapterOptions: new LlamaShimAdapterOptions { StartupProbeAttempts = 5, StartupProbeInterval = TimeSpan.FromMilliseconds(50) },
            heartbeatInterval: TimeSpan.FromSeconds(30));

        var workerTask = Task.Run(() => worker.RunAsync(workerCts.Token));
        for (var i = 0; i < 40 && !File.Exists(headRpc); i++)
            await Task.Delay(50);
        Assert.True(File.Exists(headRpc));

        // Open a raw client connection to HeadRpcServer, send EXEC_REQUEST, then drop socket (EOF) without sending OpCode.Abort.
        var reqKey = "req-eof-test-42";
        var expectedId = HydraV2Codec.StableRequestId(reqKey);
        using (var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            await client.ConnectAsync(new UnixDomainSocketEndPoint(headRpc));
            var body = JsonSerializer.SerializeToUtf8Bytes(new { tokens = new[] { 1, 2 }, max_tokens = 8, temperature = 0f, top_p = 1f });
            var keyBytes = Encoding.UTF8.GetBytes(reqKey);
            var buf = new byte[Protocol.REQUEST_HEADER_SIZE + keyBytes.Length + body.Length];
            Protocol.WriteRequest(buf, Protocol.CreateRequestHeader(OpCode.ExecRequest, (ushort)keyBytes.Length, (ulong)body.Length, 0));
            keyBytes.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE);
            body.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE + keyBytes.Length);
            await client.SendAsync(buf, SocketFlags.None);

            await execStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            // Drop the client connection -> triggers EOF watcher in HeadRpcServer!
        }

        var abortedId = await abortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(expectedId, abortedId);

        workerCts.Cancel();
        try { await workerTask; } catch { }
        await worker.DisposeAsync();
        await coreServer.DisposeAsync();
        try { await coreTask; } catch { }
        if (storeDir.Exists) storeDir.Delete(recursive: true);
    }

    [Fact]
    public async Task HeadRpcServer_PreAcceptanceEngineUnavailable_ReturnsStatusCodeBusy()
    {
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-busy-{Guid.NewGuid():N}"));
        var engine = new StorageEngine(storeDir);
        var chunkStore = new ChunkStore(storeDir);
        var registry = new V2HeadRegistry();
        var cfg = new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName };
        await using var coreServer = new StoreServer(cfg, engine, chunkStore, headRegistry: registry);
        var coreTask = Task.Run(() => coreServer.RunAsync(CancellationToken.None));
        await Task.Delay(200);

        var uds = TempPath("busy-shim");
        var headRpc = TempPath("busy-head");
        await using var shim = new FakeUdsShim(uds, async (op, _, _, sock, ct) =>
        {
            if (op == OpCode.EngineInfo)
            {
                await FakeUdsShim.WriteResponseAsync(sock, StatusCode.Ok,
                    """{"engine":"llama-shim","abi":1,"model_loaded":true,"slots":4,"in_flight":0,"last_progress_ns":0,"now_ns":1000,"instance_id":707}""", ct);
            }
            else if (op == OpCode.ExecRequest)
            {
                // Drop connection before acceptance header to simulate pre-acceptance crash.
                sock.Close();
            }
        });

        using var workerCts = new CancellationTokenSource();
        await using var worker = new HydraHeadWorker(
            "127.0.0.1", coreServer.Port, uds, headRpc,
            headId: "head-busy",
            adapterOptions: new LlamaShimAdapterOptions { StartupProbeAttempts = 5, StartupProbeInterval = TimeSpan.FromMilliseconds(50) },
            heartbeatInterval: TimeSpan.FromSeconds(30));

        var workerTask = Task.Run(() => worker.RunAsync(workerCts.Token));
        for (var i = 0; i < 40 && !File.Exists(headRpc); i++)
            await Task.Delay(50);

        var control = new RpcV2HeadControl();
        var head = new V2HeadInfo("head-busy", "llama-shim", "1", 4, true, SocketPath: headRpc);
        var compat = CompatTuple.Create("llama-shim", "1", "m", "q4");
        await Assert.ThrowsAsync<V2HeadUnavailableException>(() =>
            control.ExecuteAsync(new V2ExecRequest("req-busy-1", "tr-1", head, compat, [1, 2], [10UL], 0, 4, 0f, 1f), CancellationToken.None));

        workerCts.Cancel();
        try { await workerTask; } catch { }
        await worker.DisposeAsync();
        await coreServer.DisposeAsync();
        try { await coreTask; } catch { }
        if (storeDir.Exists) storeDir.Delete(recursive: true);
    }

    [Fact]
    public async Task HydraHeadWorker_SigkillSupervisedShim_DrainsRestartsRefreshesSlotsRotatesBootIdAndReregisters()
    {
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-sigkill-e2e-{Guid.NewGuid():N}"));
        var engine = new StorageEngine(storeDir);
        var chunkStore = new ChunkStore(storeDir);
        var registry = new V2HeadRegistry();
        var rebootedHeads = new ConcurrentQueue<string>();
        registry.HeadRebooted += id => rebootedHeads.Enqueue(id);
        var cfg = new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName };
        await using var coreServer = new StoreServer(cfg, engine, chunkStore, headRegistry: registry);
        var coreTask = Task.Run(() => coreServer.RunAsync(CancellationToken.None));
        await Task.Delay(200);

        // Minimal python3 fake llama-shim child process that speaks ENGINE_INFO over UDS,
        // creates a SHM file, and reports slots=4 on first launch and slots=6 on second launch.
        var counterFile = TempPath("shim-boot-count", ".txt");
        var scriptPath = TempPath("fake-py-shim", ".py");
        var uds = TempPath("supervised-shim");
        var headRpc = TempPath("supervised-head");
        var shmName = $"/hydra-test-sup-{Guid.NewGuid():N}";
        var shmFile = Path.Combine("/dev/shm", shmName.TrimStart('/'));

        var pyScript = $$"""
#!/usr/bin/env python3
import os, sys, socket, struct, signal, json, time

model = sys.argv[1]
uds_path = sys.argv[2]
shm_name = None
for i in range(3, len(sys.argv)):
    if sys.argv[i] == "--shm" and i + 1 < len(sys.argv):
        shm_name = sys.argv[i + 1]

counter_file = {{JsonSerializer.Serialize(counterFile)}}
count = 0
if os.path.exists(counter_file):
    with open(counter_file, "r") as f:
        count = int(f.read().strip() or "0")
count += 1
with open(counter_file, "w") as f:
    f.write(str(count))

slots = 4 if count == 1 else 6
instance_id = os.getpid() * 1000 + count

if shm_name:
    with open("/dev/shm/" + shm_name.lstrip("/"), "wb") as f:
        f.write(b"\x00" * 64)

if os.path.exists(uds_path):
    os.unlink(uds_path)

srv = socket.socket(socket.AF_UNIX, socket.SOCK_STREAM)
srv.bind(uds_path)
srv.listen(8)
srv.settimeout(0.1)

running = True
def on_term(signum, frame):
    global running
    running = False
signal.signal(signal.SIGTERM, on_term)
signal.signal(signal.SIGINT, on_term)

while running:
    try:
        conn, _ = srv.accept()
    except socket.timeout:
        continue
    except OSError:
        break
    with conn:
        hdr = conn.recv(16)
        if len(hdr) < 16:
            continue
        magic, op = struct.unpack_from("<HB", hdr, 0)
        if op == 0x41:
            meta = json.dumps({
                "engine": "llama-shim",
                "abi": 1,
                "model_loaded": True,
                "slots": slots,
                "in_flight": 0,
                "last_progress_ns": 0,
                "now_ns": int(time.monotonic() * 1e9),
                "instance_id": instance_id,
            }).encode("utf-8")
            ml = len(meta)
            rh = bytes([0, ml & 0xFF, (ml >> 8) & 0xFF, (ml >> 16) & 0xFF]) + struct.pack("<Q", 0)
            conn.sendall(rh + meta)

srv.close()
if os.path.exists(uds_path):
    os.unlink(uds_path)
if shm_name:
    p = "/dev/shm/" + shm_name.lstrip("/")
    if os.path.exists(p):
        os.unlink(p)
""";
        await File.WriteAllTextAsync(scriptPath, pyScript);
        File.SetUnixFileMode(scriptPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        using var workerCts = new CancellationTokenSource();
        try
        {
            await using var worker = new HydraHeadWorker(
                "127.0.0.1", coreServer.Port, uds, headRpc,
                headId: "head-supervised-sigkill",
                shimOptions: new LlamaShimOptions
                {
                    BinaryPath = scriptPath,
                    ModelPath = "dummy.gguf",
                    UdsPath = uds,
                    ShmName = shmName,
                    InitialBackoff = TimeSpan.FromMilliseconds(50),
                    MaxBackoff = TimeSpan.FromMilliseconds(100),
                    StopGracePeriod = TimeSpan.FromMilliseconds(500),
                },
                adapterOptions: new LlamaShimAdapterOptions
                {
                    StartupProbeAttempts = 30,
                    StartupProbeInterval = TimeSpan.FromMilliseconds(100),
                },
                heartbeatInterval: TimeSpan.FromMilliseconds(200));

            var workerTask = Task.Run(() => worker.RunAsync(workerCts.Token));

            // Wait for initial registration with 4 slots.
            V2HeadInfo? initial = null;
            for (var i = 0; i < 60; i++)
            {
                if (registry.TryGet("head-supervised-sigkill", out var h))
                {
                    initial = h;
                    break;
                }
                await Task.Delay(100);
            }
            Assert.NotNull(initial);
            Assert.Equal(4, initial!.FreeSlots);
            var bootId1 = initial.BootId;
            var pid1 = worker.Supervisor.CurrentProcessId;
            Assert.NotNull(pid1);

            // SIGKILL the supervised llama-shim child!
            Process.GetProcessById(pid1!.Value).Kill();

            // Wait for drain -> restart -> slot refresh (6) -> new BootId -> re-registration.
            V2HeadInfo? recovered = null;
            for (var i = 0; i < 80; i++)
            {
                if (registry.TryGet("head-supervised-sigkill", out var h) && h.BootId != bootId1 && h.FreeSlots == 6)
                {
                    recovered = h;
                    break;
                }
                await Task.Delay(100);
            }
            Assert.NotNull(recovered);
            Assert.NotEqual(bootId1, recovered!.BootId);
            Assert.Equal(6, recovered.FreeSlots);
            Assert.Contains("head-supervised-sigkill", rebootedHeads);
            Assert.True(worker.Supervisor.RestartCount >= 1);

            // Clean shutdown tears down supervised child and removes UDS & SHM files.
            workerCts.Cancel();
            try { await workerTask; } catch { }
            await worker.DisposeAsync();

            Assert.False(worker.Supervisor.IsProcessAlive);
            Assert.False(File.Exists(uds));
            Assert.False(File.Exists(headRpc));
            Assert.False(File.Exists(shmFile));
        }
        finally
        {
            await coreServer.DisposeAsync();
            try { await coreTask; } catch { }
            if (storeDir.Exists) storeDir.Delete(recursive: true);
            try { File.Delete(scriptPath); } catch { }
            try { File.Delete(counterFile); } catch { }
            try { File.Delete(uds); } catch { }
            try { File.Delete(headRpc); } catch { }
            try { File.Delete(shmFile); } catch { }
        }
    }
}
