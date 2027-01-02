using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Hydra.Head;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Tests.Head;

/// <summary>
/// Deterministic tests for HydraHeadWorker using an injected ITokenTraceAdapter
/// and an in-process fake Core RpcServer:
///   - Probe degradation skips heartbeats and resumes on recovery
///   - Core NotFound and Core disconnect trigger backoff and re-registration
///   - Active-slot accounting increments during execution and decrements on normal or faulted exit
/// </summary>
public sealed class HydraHeadWorkerTests
{
    private static string UniqueUds() =>
        Path.Combine(Path.GetTempPath(), $"hw-{Guid.NewGuid():N}.sock");

    [Fact]
    public async Task ProbeDegradation_SkipsHeartbeats_AndResumesWhenProbeRecovers()
    {
        await using var core = new FakeCoreRpcServer(0);
        var coreTask = core.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => core.IsRunning);

        var adapter = new FakeTokenTraceAdapter { ProbeHealthy = true };
        var headUds = UniqueUds();
        await using var worker = new HydraHeadWorker(
            "127.0.0.1", core.Port, "/unused/shim.sock", headUds,
            headId: "head-probe", maxConcurrentSlots: 4,
            engineAdapter: adapter, heartbeatInterval: TimeSpan.FromMilliseconds(40));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = worker.RunAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => core.RegisterCount >= 1 && core.Heartbeats.Count >= 2);

            // Degrade probe: heartbeats must stop arriving.
            adapter.ProbeHealthy = false;
            await Task.Delay(80); // let any in-flight heartbeat finish
            var countWhileDegraded = core.Heartbeats.Count;
            await Task.Delay(220); // ~5 heartbeat intervals
            Assert.Equal(countWhileDegraded, core.Heartbeats.Count);

            // Recover probe: heartbeats must resume.
            adapter.ProbeHealthy = true;
            await WaitUntilAsync(() => core.Heartbeats.Count >= countWhileDegraded + 2);
            Assert.True(core.Heartbeats.Count >= countWhileDegraded + 2);
        }
        finally
        {
            await cts.CancelAsync();
            try { await workerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (File.Exists(headUds)) File.Delete(headUds);
        }
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task CoreNotFound_And_CoreRestart_TriggerReregistration()
    {
        var core1 = new FakeCoreRpcServer(0);
        _ = core1.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => core1.IsRunning);
        var port = core1.Port;

        var adapter = new FakeTokenTraceAdapter { ProbeHealthy = true };
        var headUds = UniqueUds();
        await using var worker = new HydraHeadWorker(
            "127.0.0.1", port, "/unused/shim.sock", headUds,
            headId: "head-rereg", maxConcurrentSlots: 3,
            engineAdapter: adapter, heartbeatInterval: TimeSpan.FromMilliseconds(40));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var workerTask = worker.RunAsync(cts.Token);
        FakeCoreRpcServer? core2 = null;

        try
        {
            await WaitUntilAsync(() => core1.RegisterCount == 1 && core1.Heartbeats.Count >= 1);

            // 1) Simulate Core returning NotFound on heartbeat -> Head must re-register.
            core1.ReturnNotFoundOnNextHeartbeat = true;
            await WaitUntilAsync(() => core1.RegisterCount >= 2);
            Assert.True(core1.RegisterCount >= 2);

            // 2) Stop Core #1 completely and restart Core #2 on the exact same port.
            await core1.DisposeAsync();
            core2 = new FakeCoreRpcServer(port);
            _ = core2.RunAsync(CancellationToken.None);
            await WaitUntilAsync(() => core2.IsRunning);

            // Worker detects heartbeat failure, backs off, reconnects, and registers on core2.
            await WaitUntilAsync(() => core2.RegisterCount >= 1 && core2.Heartbeats.Count >= 1, timeoutMs: 10_000);
            Assert.True(core2.RegisterCount >= 1);
            Assert.True(core2.Heartbeats.Count >= 1);
        }
        finally
        {
            await cts.CancelAsync();
            try { await workerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await core1.DisposeAsync();
            if (core2 is not null) await core2.DisposeAsync();
            if (File.Exists(headUds)) File.Delete(headUds);
        }
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task ActiveSlotAccounting_TracksConcurrentRequests_AndDecrementsOnError()
    {
        await using var core = new FakeCoreRpcServer(0);
        _ = core.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => core.IsRunning);

        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = 0;
        var adapter = new FakeTokenTraceAdapter
        {
            ProbeHealthy = true,
            OnExecute = async (req, trace, ct, onAccepted) =>
            {
                if (onAccepted is not null)
                    await onAccepted(new EngineExecInfo(0, 0));
                Interlocked.Increment(ref entered);
                await gate.Task.WaitAsync(ct);
                if (req.PromptHash == 2)
                    throw new IOException("simulated mid-stream engine crash");
                return [new EngineToken(new TokenEventPayload(req.PromptHash, 1, 1, 0f), "ok"u8.ToArray())];
            }
        };

        var headUds = UniqueUds();
        await using var worker = new HydraHeadWorker(
            "127.0.0.1", core.Port, "/unused/shim.sock", headUds,
            headId: "head-slots", maxConcurrentSlots: 4,
            engineAdapter: adapter, heartbeatInterval: TimeSpan.FromMilliseconds(30));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var workerTask = worker.RunAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => core.RegisterCount >= 1);

            var exec1 = ConsumeAsync(worker.ExecuteViaAdapterAsync(
                1, new ExecRequestPayload(1, 0, 0, 1, 4, 0f, 1f), "p1"u8.ToArray(), _ => Task.CompletedTask, cts.Token));
            var exec2 = ConsumeAsync(worker.ExecuteViaAdapterAsync(
                2, new ExecRequestPayload(1, 0, 0, 2, 4, 0f, 1f), "p2"u8.ToArray(), _ => Task.CompletedTask, cts.Token));

            await WaitUntilAsync(() => Volatile.Read(ref entered) == 2);
            Assert.Equal(2, worker.ActiveSlots);

            // Heartbeat emitted while 2 slots are active must report ActiveSlots=2, FreeSlots=2.
            await WaitUntilAsync(() => core.Heartbeats.Any(h => h.ActiveSlots == 2 && h.FreeSlots == 2));

            gate.TrySetResult();

            var count1 = await exec1;
            Assert.Equal(1, count1);
            await Assert.ThrowsAsync<IOException>(() => exec2);

            // Both normal and faulted executions must decrement ActiveSlots back to 0.
            Assert.Equal(0, worker.ActiveSlots);
            await WaitUntilAsync(() => core.Heartbeats.LastOrDefault() is { ActiveSlots: 0, FreeSlots: 4 });
        }
        finally
        {
            gate.TrySetResult();
            await cts.CancelAsync();
            try { await workerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            if (File.Exists(headUds)) File.Delete(headUds);
        }
    }

    private static async Task<int> ConsumeAsync(IAsyncEnumerable<EngineToken> stream)
    {
        int count = 0;
        await foreach (var _ in stream) count++;
        return count;
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.True(predicate(), $"Condition not met within {timeoutMs}ms");
    }

    internal sealed class FakeTokenTraceAdapter : ITokenTraceAdapter
    {
        public bool IsHealthy { get; set; } = true;
        public bool ProbeHealthy { get; set; } = true;
        public int Slots { get; set; } = 4;
        public Func<ExecRequestPayload, ReadOnlyMemory<byte>, CancellationToken, Func<EngineExecInfo, Task>?, Task<IReadOnlyList<EngineToken>>>? OnExecute { get; set; }
        public ConcurrentBag<(ulong RequestId, byte Reason)> Aborts { get; } = [];
        public ConcurrentBag<int> EvictedSlots { get; } = [];

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<int> GetSlotsAsync(CancellationToken ct) => Task.FromResult(Slots);
        public Task<bool> ProbeAsync(CancellationToken ct) => Task.FromResult(ProbeHealthy);

        public async IAsyncEnumerable<TokenEventPayload> ExecuteAsync(
            ExecRequestPayload request, string prompt, [EnumeratorCancellation] CancellationToken ct)
        {
            await foreach (var tok in ExecuteWithTraceAsync(request, Encoding.UTF8.GetBytes(prompt), ct))
                yield return tok.Event;
        }

        public async IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
            ExecRequestPayload request, ReadOnlyMemory<byte> trace,
            [EnumeratorCancellation] CancellationToken ct,
            Func<EngineExecInfo, Task>? onAccepted = null)
        {
            if (OnExecute is not null)
            {
                var tokens = await OnExecute(request, trace, ct, onAccepted);
                foreach (var t in tokens) yield return t;
                yield break;
            }
            if (onAccepted is not null)
                await onAccepted(new EngineExecInfo(0, 0));
            yield return new EngineToken(new TokenEventPayload(request.PromptHash, 1, 1, 0f), "ok"u8.ToArray());
        }

        public Task AbortAsync(ulong requestId, byte reason, CancellationToken ct)
        {
            Aborts.Add((requestId, reason));
            return Task.CompletedTask;
        }

        public Task EvictSlotAsync(int slotId, CancellationToken ct)
        {
            EvictedSlots.Add(slotId);
            return Task.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            IsHealthy = false;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class FakeCoreRpcServer : RpcServer
    {
        private int _registerCount;
        private readonly ConcurrentDictionary<string, byte> _registered = new(StringComparer.Ordinal);
        public int RegisterCount => Volatile.Read(ref _registerCount);
        public ConcurrentQueue<HeadHeartbeatPayload> Heartbeats { get; } = new();
        public volatile bool ReturnNotFoundOnNextHeartbeat;

        public FakeCoreRpcServer(int port) : base("127.0.0.1", port) { }

        protected override async Task HandleAsync(
            OpCode op, string key, string traceId, long payloadLen,
            PipeReader reader, PipeWriter writer, TcpClient client, CancellationToken ct)
        {
            var payload = await ReadPayloadAsync(reader, payloadLen, ct);
            switch (op)
            {
                case OpCode.HeadRegister:
                    _registered[key] = 1;
                    Interlocked.Increment(ref _registerCount);
                    var meta = """{"slot_budget":4,"abi_version":1}""";
                    await WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                    await WriteMetaAsync(writer, meta, ct);
                    break;

                case OpCode.HeadHeartbeat:
                    var hb = HydraV2Codec.ReadHeadHeartbeat(payload);
                    if (ReturnNotFoundOnNextHeartbeat || !_registered.ContainsKey(key))
                    {
                        ReturnNotFoundOnNextHeartbeat = false;
                        await WriteResponseHeaderAsync(writer, (byte)StatusCode.NotFound, 0, 0, ct);
                        return;
                    }
                    Heartbeats.Enqueue(hb);
                    await WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, 0, ct);
                    break;

                default:
                    await WriteResponseHeaderAsync(writer, (byte)StatusCode.NotImplemented, 0, 0, ct);
                    break;
            }
        }
    }
}
