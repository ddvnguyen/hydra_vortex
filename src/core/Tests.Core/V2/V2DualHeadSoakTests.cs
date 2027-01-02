using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hydra.Core;
using Hydra.Core.V2;
using Hydra.Head;
using Hydra.Shared.V2;
using Serilog;

namespace Tests.Core.V2;

/// <summary>
/// Deterministic dual-Head soak and fault-injection suite (S8 &amp; S9) running
/// real StoreServer, V2SchedulerService, RpcV2HeadControl, and in-process
/// HydraHeadWorker instances with mock adapters on CPU-only runners.
/// </summary>
public sealed class V2DualHeadSoakTests
{
    private static readonly ILogger Log = Serilog.Log.ForContext("component", "v2-soak-test");

    private static CompatTuple LlamaShimCompat(string weights = "test-model.gguf") =>
        CompatTuple.Create("llama-shim", "0.0.0", weights, "Q4_K_M");

    private static string UniqueUds() =>
        Path.Combine(Path.GetTempPath(), $"v2s-{Guid.NewGuid():N}.sock");

    private static List<Dictionary<string, object>> Messages(string content) =>
        [new Dictionary<string, object> { ["role"] = "user", ["content"] = content }];

    [Fact]
    public async Task MidStreamHeadDeath_FailsActiveStream_AndFailsOverSubsequentRequests()
    {
        // S8: Killing a Head mid-stream terminates the active stream promptly
        // and subsequent requests fail over cleanly to the surviving Head.
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-s8-{Guid.NewGuid():N}"));
        var registry = new V2HeadRegistry();
        var dir = new PrefixDirectory();
        var control = new RpcV2HeadControl();
        var server = new StoreServer(
            new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName },
            new StorageEngine(storeDir), new ChunkStore(storeDir), headRegistry: registry);
        _ = server.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => server.IsRunning);

        var firstTokenYielded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holdGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var adapterA = new ControllableAdapter(slotCount: 4)
        {
            OnStream = async (exec, _, onAccepted, ct) =>
            {
                if (onAccepted is not null)
                    await onAccepted(new EngineExecInfo(0, 0));
                return new[] { "first" };
            },
            HoldAfterFirstToken = (firstTokenYielded, holdGate),
        };
        var adapterB = new ControllableAdapter(slotCount: 2);

        var udsA = UniqueUds();
        var udsB = UniqueUds();
        var workerA = new HydraHeadWorker("127.0.0.1", server.Port, "/unused/a", udsA,
            headId: "head-a", maxConcurrentSlots: 4, engineAdapter: adapterA, heartbeatInterval: TimeSpan.FromMilliseconds(80));
        var workerB = new HydraHeadWorker("127.0.0.1", server.Port, "/unused/b", udsB,
            headId: "head-b", maxConcurrentSlots: 2, engineAdapter: adapterB, heartbeatInterval: TimeSpan.FromMilliseconds(80));

        using var ctsA = new CancellationTokenSource();
        using var ctsB = new CancellationTokenSource();
        var taskA = workerA.RunAsync(ctsA.Token);
        var taskB = workerB.RunAsync(ctsB.Token);

        try
        {
            await WaitUntilAsync(() => registry.Snapshot().Count == 2);

            var scheduler = new V2SchedulerService(
                new DeterministicTokenizer(), dir, registry, new AffinityRouter(dir), control, Log, LlamaShimCompat());

            // head-a has 4 free slots vs head-b's 2, so the cold request routes to head-a.
            var streamObj = await scheduler.SubmitAsync(
                new Dictionary<string, object> { ["stream"] = true },
                Messages("session-kill turn-1"), "s-kill", 128, 8, null, CancellationToken.None);
            var stream = Assert.IsAssignableFrom<IAsyncEnumerable<byte[]>>(streamObj);

            var receivedChunks = new List<string>();
            var streamTask = Task.Run(async () =>
            {
                await foreach (var chunk in stream)
                    receivedChunks.Add(Encoding.UTF8.GetString(chunk));
            });

            // Wait until head-a has yielded token 1 and is blocked mid-stream.
            await firstTokenYielded.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Kill head-a mid-stream.
            await ctsA.CancelAsync();
            await workerA.DisposeAsync();
            try { await taskA.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }

            // Active stream must fail promptly (EndOfStreamException / IOException) rather than hang.
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => streamTask.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(ex is EndOfStreamException or IOException,
                $"Expected EndOfStreamException or IOException on mid-stream Head death, got {ex.GetType().Name}: {ex.Message}");

            // Subsequent request must fail over to surviving head-b.
            var after = Assert.IsType<Dictionary<string, object>>(await scheduler.SubmitAsync(
                new Dictionary<string, object>(),
                Messages("session-after-death"), "s-after", 128, 4, null, CancellationToken.None));
            Assert.Equal("head-b", after["head_id"]);
        }
        finally
        {
            holdGate.TrySetResult();
            await ctsA.CancelAsync();
            await ctsB.CancelAsync();
            await workerA.DisposeAsync();
            await workerB.DisposeAsync();
            try { await Task.WhenAll(taskA, taskB).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await server.DisposeAsync();
            try { if (File.Exists(udsA)) File.Delete(udsA); } catch { }
            try { if (File.Exists(udsB)) File.Delete(udsB); } catch { }
            try { if (storeDir.Exists) storeDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task StaleHead_ExpiresAfterStaleAfter_WhenHeartbeatsStop()
    {
        // S8: When a Head's engine probe fails and heartbeats stop, V2HeadRegistry
        // expires the Head after StaleAfter; once heartbeats resume, it becomes healthy again.
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-stale-{Guid.NewGuid():N}"));
        var registry = new V2HeadRegistry(staleAfter: TimeSpan.FromMilliseconds(350));
        var server = new StoreServer(
            new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName },
            new StorageEngine(storeDir), new ChunkStore(storeDir), headRegistry: registry);
        _ = server.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => server.IsRunning);

        var adapter = new ControllableAdapter(slotCount: 2) { ProbeHealthy = true };
        var uds = UniqueUds();
        var worker = new HydraHeadWorker("127.0.0.1", server.Port, "/unused/s", uds,
            headId: "head-stale", maxConcurrentSlots: 2, engineAdapter: adapter,
            heartbeatInterval: TimeSpan.FromMilliseconds(50));

        using var cts = new CancellationTokenSource();
        var workerTask = worker.RunAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => registry.TryGet("head-stale", out var h) && h.Healthy);

            // Stop heartbeats by failing the engine probe.
            adapter.ProbeHealthy = false;
            await WaitUntilAsync(() => registry.TryGet("head-stale", out var h) && !h.Healthy, timeoutMs: 3000);

            // Restore probe -> next heartbeat restores Healthy = true.
            adapter.ProbeHealthy = true;
            await WaitUntilAsync(() => registry.TryGet("head-stale", out var h) && h.Healthy, timeoutMs: 3000);
        }
        finally
        {
            await cts.CancelAsync();
            await worker.DisposeAsync();
            try { await workerTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await server.DisposeAsync();
            try { if (File.Exists(uds)) File.Delete(uds); } catch { }
            try { if (storeDir.Exists) storeDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task DualHeadSoak_SlotSaturation_LruEviction_PrefixTombstoning_AndPrefixReuse()
    {
        // S9: Two real in-process HydraHeadWorkers (2 slots each = 4 total) under
        // 8 concurrent multi-turn conversations -> forces slot saturation, queueing,
        // LRU eviction, PrefixDirectory tombstoning, and prefix cache reuse.
        var storeDir = new DirectoryInfo(Path.Combine(Path.GetTempPath(), $"hydra-s9-{Guid.NewGuid():N}"));
        var registry = new V2HeadRegistry();
        var dir = new PrefixDirectory();
        var control = new RpcV2HeadControl();
        var server = new StoreServer(
            new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = storeDir.FullName },
            new StorageEngine(storeDir), new ChunkStore(storeDir), headRegistry: registry);
        _ = server.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => server.IsRunning);

        var adapterA = new LruSimulatingAdapter(slotCount: 2, tokenDelayMs: 10);
        var adapterB = new LruSimulatingAdapter(slotCount: 2, tokenDelayMs: 10);

        var udsA = UniqueUds();
        var udsB = UniqueUds();
        var workerA = new HydraHeadWorker("127.0.0.1", server.Port, "/unused/a", udsA,
            headId: "head-a", maxConcurrentSlots: 2, engineAdapter: adapterA, heartbeatInterval: TimeSpan.FromMilliseconds(100));
        var workerB = new HydraHeadWorker("127.0.0.1", server.Port, "/unused/b", udsB,
            headId: "head-b", maxConcurrentSlots: 2, engineAdapter: adapterB, heartbeatInterval: TimeSpan.FromMilliseconds(100));

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var taskA = workerA.RunAsync(cts.Token);
        var taskB = workerB.RunAsync(cts.Token);

        try
        {
            await WaitUntilAsync(() => registry.Snapshot().Count == 2);

            var scheduler = new V2SchedulerService(
                new DeterministicTokenizer(), dir, registry, new AffinityRouter(dir), control, Log, LlamaShimCompat());

            var headHits = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var prefixHits = 0;

            // 8 concurrent conversations x 3 turns = 24 requests across 4 total slots.
            var workers = Enumerable.Range(0, 8).Select(async conv =>
            {
                var sharedPrefix = $"conv-{conv}-shared-system-prefix";
                for (var turn = 1; turn <= 3; turn++)
                {
                    var resp = Assert.IsType<Dictionary<string, object>>(await scheduler.SubmitAsync(
                        new Dictionary<string, object>(),
                        Messages($"{sharedPrefix} turn-{turn}"), $"s-{conv}", 256, 4, null, cts.Token));
                    var headId = Assert.IsType<string>(resp["head_id"]);
                    headHits.AddOrUpdate(headId, 1, (_, c) => c + 1);
                    if (turn > 1 && (int)resp["prefix_blocks_hit"] > 0)
                        Interlocked.Increment(ref prefixHits);
                }
            });

            await Task.WhenAll(workers);

            Assert.Equal(2, headHits.Count);
            Assert.True(headHits["head-a"] > 0 && headHits["head-b"] > 0,
                $"Expected both Heads to serve traffic: head-a={headHits.GetValueOrDefault("head-a")}, head-b={headHits.GetValueOrDefault("head-b")}");
            Assert.True(adapterA.EvictionCount + adapterB.EvictionCount > 0,
                "Expected LRU slot evictions under 8-way concurrency on 4 total slots");
            Assert.True(prefixHits > 0, "Expected follow-up turns to reuse cached prefix blocks");

            // All dispatch leases must be returned cleanly after soak (allow one heartbeat to re-sync capacity).
            await WaitUntilAsync(() => registry.Snapshot().All(h => h.FreeSlots == 2), timeoutMs: 2000);
            Assert.All(registry.Snapshot(), h => Assert.Equal(2, h.FreeSlots));
        }
        finally
        {
            await cts.CancelAsync();
            await workerA.DisposeAsync();
            await workerB.DisposeAsync();
            try { await Task.WhenAll(taskA, taskB).WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
            await server.DisposeAsync();
            try { if (File.Exists(udsA)) File.Delete(udsA); } catch { }
            try { if (File.Exists(udsB)) File.Delete(udsB); } catch { }
            try { if (storeDir.Exists) storeDir.Delete(recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task MultiEngineRouting_IsolatesHeadsByEngine()
    {
        // S9: Multi-engine routing isolates llama-shim and strata Heads by CompatTuple.Engine.
        var registry = new V2HeadRegistry();
        var dir = new PrefixDirectory();
        var control = new RpcV2HeadControl();

        var adapterLlama = new ControllableAdapter(slotCount: 2);
        var adapterStrata = new ControllableAdapter(slotCount: 2);

        var workerLlama = new HydraHeadWorker("127.0.0.1", 0, "/unused/l", "127.0.0.1:0",
            headId: "head-llama", maxConcurrentSlots: 2, engineAdapter: adapterLlama);
        var workerStrata = new HydraHeadWorker("127.0.0.1", 0, "/unused/s", "127.0.0.1:0",
            headId: "head-strata", maxConcurrentSlots: 2, engineAdapter: adapterStrata);

        await using var rpcLlama = new HeadRpcServer(workerLlama, "127.0.0.1", 0);
        await using var rpcStrata = new HeadRpcServer(workerStrata, "127.0.0.1", 0);
        _ = rpcLlama.RunAsync(CancellationToken.None);
        _ = rpcStrata.RunAsync(CancellationToken.None);
        await WaitUntilAsync(() => rpcLlama.IsRunning && rpcStrata.IsRunning);

        try
        {
            registry.Register(new V2HeadInfo("head-llama", "llama-shim", "0.0.0", 2, true, "127.0.0.1", rpcLlama.Port));
            registry.Register(new V2HeadInfo("head-strata", "strata", "0.1.29", 2, true, "127.0.0.1", rpcStrata.Port));

            var llamaScheduler = new V2SchedulerService(
                new DeterministicTokenizer(), dir, registry, new AffinityRouter(dir), control, Log,
                CompatTuple.Create("llama-shim", "0.0.0", "qwen-9b.gguf", "Q4_K_M"));
            var strataScheduler = new V2SchedulerService(
                new DeterministicTokenizer(), dir, registry, new AffinityRouter(dir), control, Log,
                CompatTuple.Create("strata", "0.1.29", "gemma-26b.pack", "Q4_K_M"));

            var rLlama = Assert.IsType<Dictionary<string, object>>(await llamaScheduler.SubmitAsync(
                new Dictionary<string, object>(), Messages("llama prompt"), "s-l", 128, 4, null, CancellationToken.None));
            var rStrata = Assert.IsType<Dictionary<string, object>>(await strataScheduler.SubmitAsync(
                new Dictionary<string, object>(), Messages("strata prompt"), "s-s", 128, 4, null, CancellationToken.None));

            Assert.Equal("head-llama", rLlama["head_id"]);
            Assert.Equal("llama-shim", rLlama["engine"]);
            Assert.Equal("head-strata", rStrata["head_id"]);
            Assert.Equal("strata", rStrata["engine"]);
        }
        finally
        {
            await workerLlama.DisposeAsync();
            await workerStrata.DisposeAsync();
        }
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
            await Task.Delay(15);
        Assert.True(predicate(), $"Condition not met within {timeoutMs}ms");
    }

    /// <summary>Deterministic tokenizer that maps the shared prefix word to stable
    /// leading block tokens (128+ tokens per block) so PrefixDirectory tracks real hits.</summary>
    internal sealed class DeterministicTokenizer : IV2Tokenizer
    {
        public int[] TokenizeChat(IReadOnlyList<Dictionary<string, object>> messages)
        {
            var text = string.Join(" ", messages.Select(m => m.TryGetValue("content", out var c) ? c?.ToString() ?? "" : ""));
            var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var prefixKey = parts.Length > 0 ? parts[0] : "default";
            var suffixKey = parts.Length > 1 ? parts[^1] : "t0";

            int prefixSeed = Math.Abs(StringComparer.Ordinal.GetHashCode(prefixKey)) % 100_000 + 1000;
            int suffixSeed = Math.Abs(StringComparer.Ordinal.GetHashCode(suffixKey)) % 100_000 + 200_000;

            var tokens = new int[300];
            // First 256 tokens depend solely on the conversation prefix (2 full 128-token blocks).
            for (int i = 0; i < 256; i++) tokens[i] = prefixSeed + i;
            // Remaining 44 tokens depend on the turn suffix.
            for (int i = 256; i < 300; i++) tokens[i] = suffixSeed + i;
            return tokens;
        }

        public string LibraryPath => "deterministic-test";
        public void Dispose() { }
    }

    internal sealed class ControllableAdapter : ITokenTraceAdapter
    {
        private readonly int _slotCount;
        public bool IsHealthy { get; set; } = true;
        public bool ProbeHealthy { get; set; } = true;
        public Func<ExecRequestPayload, ReadOnlyMemory<byte>, Func<EngineExecInfo, Task>?, CancellationToken, Task<string[]>>? OnStream { get; set; }
        public (TaskCompletionSource FirstSent, TaskCompletionSource ReleaseGate)? HoldAfterFirstToken { get; set; }

        public ControllableAdapter(int slotCount = 2) => _slotCount = slotCount;

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<int> GetSlotsAsync(CancellationToken ct) => Task.FromResult(_slotCount);
        public Task<bool> ProbeAsync(CancellationToken ct) => Task.FromResult(ProbeHealthy);
        public Task AbortAsync(ulong requestId, byte reason, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() { IsHealthy = false; return ValueTask.CompletedTask; }

        public IAsyncEnumerable<TokenEventPayload> ExecuteAsync(ExecRequestPayload request, string prompt, CancellationToken ct)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
            ExecRequestPayload request, ReadOnlyMemory<byte> trace,
            [EnumeratorCancellation] CancellationToken ct,
            Func<EngineExecInfo, Task>? onAccepted = null)
        {
            string[] tokens;
            if (OnStream is not null)
            {
                tokens = await OnStream(request, trace, onAccepted, ct);
            }
            else
            {
                if (onAccepted is not null)
                    await onAccepted(new EngineExecInfo(0, 0));
                tokens = ["ok", "!"];
            }

            for (int i = 0; i < tokens.Length; i++)
            {
                yield return new EngineToken(
                    new TokenEventPayload(request.PromptHash, (uint)(i + 1), (ulong)(i + 1), 0f),
                    Encoding.UTF8.GetBytes(tokens[i]));

                if (i == 0 && HoldAfterFirstToken is { } hold)
                {
                    hold.FirstSent.TrySetResult();
                    await hold.ReleaseGate.Task.WaitAsync(ct);
                }
            }
        }
    }

    /// <summary>Simulates a bounded-slot LRU KV cache engine: tracks cached prefixes per slot,
    /// reports real CachedTokens on prefix match, and reports EvictedSlot when overwriting.</summary>
    private sealed class LruSimulatingAdapter : ITokenTraceAdapter
    {
        private readonly object _lock = new();
        private readonly int _slotCount;
        private readonly int _tokenDelayMs;
        private readonly int[]?[] _slotTokens;
        private readonly long[] _slotLastUsed;
        private long _clock;
        private int _evictionCount;

        public bool IsHealthy => true;
        public int EvictionCount => Volatile.Read(ref _evictionCount);

        public LruSimulatingAdapter(int slotCount, int tokenDelayMs)
        {
            _slotCount = slotCount;
            _tokenDelayMs = tokenDelayMs;
            _slotTokens = new int[slotCount][];
            _slotLastUsed = new long[slotCount];
        }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<int> GetSlotsAsync(CancellationToken ct) => Task.FromResult(_slotCount);
        public Task<bool> ProbeAsync(CancellationToken ct) => Task.FromResult(true);
        public Task AbortAsync(ulong requestId, byte reason, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public IAsyncEnumerable<TokenEventPayload> ExecuteAsync(ExecRequestPayload request, string prompt, CancellationToken ct)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
            ExecRequestPayload request, ReadOnlyMemory<byte> trace,
            [EnumeratorCancellation] CancellationToken ct,
            Func<EngineExecInfo, Task>? onAccepted = null)
        {
            var promptTokens = new int[trace.Length / 4];
            Buffer.BlockCopy(trace.ToArray(), 0, promptTokens, 0, promptTokens.Length * 4);

            int chosenSlot;
            int cachedTokens = 0;
            int evictedSlot = -1;

            lock (_lock)
            {
                // Find best matching slot or LRU slot.
                int bestMatchSlot = -1;
                int bestMatchLen = 0;
                for (int s = 0; s < _slotCount; s++)
                {
                    if (_slotTokens[s] is not { } existing) continue;
                    int match = 0;
                    int limit = Math.Min(existing.Length, promptTokens.Length);
                    while (match < limit && existing[match] == promptTokens[match]) match++;
                    if (match > bestMatchLen)
                    {
                        bestMatchLen = match;
                        bestMatchSlot = s;
                    }
                }

                if (bestMatchSlot >= 0 && bestMatchLen >= 128)
                {
                    chosenSlot = bestMatchSlot;
                    cachedTokens = bestMatchLen;
                }
                else
                {
                    // Pick empty slot or LRU occupied slot.
                    chosenSlot = 0;
                    for (int s = 1; s < _slotCount; s++)
                    {
                        if (_slotLastUsed[s] < _slotLastUsed[chosenSlot])
                            chosenSlot = s;
                    }
                    if (_slotTokens[chosenSlot] is not null)
                    {
                        evictedSlot = chosenSlot;
                        Interlocked.Increment(ref _evictionCount);
                    }
                }

                _slotTokens[chosenSlot] = promptTokens;
                _slotLastUsed[chosenSlot] = ++_clock;
            }

            if (onAccepted is not null)
                await onAccepted(new EngineExecInfo(chosenSlot, cachedTokens, evictedSlot));

            for (int i = 0; i < 2; i++)
            {
                if (_tokenDelayMs > 0) await Task.Delay(_tokenDelayMs, ct);
                yield return new EngineToken(
                    new TokenEventPayload(request.PromptHash, (uint)(i + 1), (ulong)(i + 1), 0f),
                    Encoding.UTF8.GetBytes($"t{i}"));
            }
        }
    }
}
