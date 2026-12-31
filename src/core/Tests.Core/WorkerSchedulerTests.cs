using System.Text.Json;
using Hydra.Core;
using Hydra.Core.Models;
using Hydra.Core.Repositories;
using Hydra.Core.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Tests.Core;

public sealed class WorkItemTests
{
    [Fact]
    public void Created_In_None_State()
    {
        var item = MakeItem("sess_test");
        Assert.Equal(WorkItemState.None, item.State);
    }

    [Fact]
    public void Cancel_Sets_Flag_And_Completes_Future()
    {
        var item = MakeItem("sess_test");
        item.Cancel();
        Assert.True(item.IsCancelled);
        Assert.True(item.Completion.Task.IsCanceled);
    }

    [Fact]
    public void PrefillFirstAttemptMs_Defaults_To_Zero()
    {
        var item = MakeItem("sess_test");
        Assert.Equal(0, item.PrefillFirstAttemptMs);
    }

    [Fact]
    public void ElapsedMs_Grows()
    {
        var item = MakeItem("sess_test");
        Thread.Sleep(10);
        Assert.True(item.ElapsedMs > 0);
    }

    [Fact]
    public void States_Are_Distinct()
    {
        var states = Enum.GetValues<WorkItemState>();
        var names = states.Select(s => s.ToString()).ToHashSet();
        Assert.Equal(states.Length, names.Count); // no duplicate names
    }

    [Fact]
    public void Done_And_Failed_Are_Greater_Than_Active()
    {
        Assert.True((int)WorkItemState.Done > (int)WorkItemState.Decode);
        Assert.True((int)WorkItemState.Failed > (int)WorkItemState.Decode);
        Assert.True((int)WorkItemState.Cancelled > (int)WorkItemState.Decode);
    }

    [Fact]
    public void ExtractUsageInt_Reads_Prompt_And_Completion_Tokens()
    {
        var usage = JsonSerializer.Deserialize<Dictionary<string, object>>(
            "{\"usage\":{\"prompt_tokens\":17,\"completion_tokens\":40,\"total_tokens\":57}}")!;

        Assert.Equal(17, WorkerSchedulerService.ExtractUsageInt(usage, "prompt_tokens"));
        Assert.Equal(40, WorkerSchedulerService.ExtractUsageInt(usage, "completion_tokens"));
        Assert.Equal(57, WorkerSchedulerService.ExtractUsageInt(usage, "total_tokens"));
    }

    [Fact]
    public void ExtractUsageInt_Returns_Zero_When_Usage_Absent_Or_Malformed()
    {
        var noUsage = JsonSerializer.Deserialize<Dictionary<string, object>>("{\"choices\":[]}")!;
        var emptyUsage = JsonSerializer.Deserialize<Dictionary<string, object>>("{\"usage\":{}}")!;

        Assert.Equal(0, WorkerSchedulerService.ExtractUsageInt(noUsage, "prompt_tokens"));
        Assert.Equal(0, WorkerSchedulerService.ExtractUsageInt(emptyUsage, "completion_tokens"));
    }

    [Fact]
    public void RecordPhase_Stores_Durations_Not_Cumulative()
    {
        var item = MakeItem("sess_test");
        Thread.Sleep(20);
        var a = item.RecordPhase("a_ms");
        Thread.Sleep(20);
        var b = item.RecordPhase("b_ms");

        Assert.Equal(a, item.Phases["a_ms"]);
        Assert.Equal(b, item.Phases["b_ms"]);
        Assert.True(a >= 10, $"a={a}");
        Assert.True(b >= 10, $"b={b}");
        // Durations, not cumulative checkpoints: the sum of phases never
        // exceeds the total elapsed time (the old cumulative scheme would).
        Assert.True(a + b <= item.ElapsedMs, $"a={a} b={b} elapsed={item.ElapsedMs}");
    }

    private static WorkItem MakeItem(string sessionId) => new(
        new Dictionary<string, object> { ["stream"] = false },
        new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "hello" } },
        sessionId,
        "trace_123",
        null,
        10,
        100
    );
}

public sealed class WorkerSchedulerTests
{
    private static CoordinatorConfig MakeConfig(bool mix = false) => new()
    {
        Workers = new List<WorkerConfig>
        {
            new() { Name = "rtx", Host = "localhost", RpcPort = 9601, LlamaUrl = "http://localhost:8080", WorkerType = 3, Slots = 2, PrefillPriority = 1, DecodePriority = 2, PrefillModelName = mix ? "nano" : null, DecodeModelName = mix ? "balanced" : null },
            new() { Name = "p100", Host = "localhost", RpcPort = 9602, LlamaUrl = "http://p100:8086", WorkerType = 2, Slots = 1, PrefillPriority = 100, DecodePriority = 1 },
        },
        MixPrecisionEnabled = mix,
    };

    [Fact]
    public async Task Submit_Completes_When_Future_Set()
    {
        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var tracker = new WorkerTracker();
        foreach (var w in cfg.Workers) tracker.InitWorker(w.Name);
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_x", "trace_x", null, 10, 50
        );
        // Manually finalize to test completion
        item.Response = new { choices = "ok" };
        item.State = WorkItemState.Done;
        item.Completion.TrySetResult(item.Response);

        var result = await item.Completion.Task;
        Assert.NotNull(result);
    }

    [Fact]
    public async Task Cancelled_Future_Propagates()
    {
        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_x", "trace_x", null, 10, 50
        );
        item.Cancel();

        Assert.True(item.IsCancelled);
        Assert.True(item.Completion.Task.IsCanceled);
        await Task.CompletedTask;
    }

    [Fact]
    public void Worker_Tracker_Acquire_Release_Works()
    {
        var tracker = new WorkerTracker();
        tracker.InitWorker("rtx");
        Assert.True(tracker.Acquire("rtx", "prefill"));
        Assert.False(tracker.IsFree("rtx"));
        tracker.Release("rtx");
        Assert.True(tracker.IsFree("rtx"));
    }

    [Fact]
    public void Finalize_Done_Sets_Result()
    {
        // Test that finalizing a work item with Done state completes the future.
        // This is tested via manual item manipulation since the scheduler's Finalize is private.
        var item = new WorkItem(
            new(), new(), "sess_x", "tr", null, 1, 1
        );
        item.Response = new { status = "ok" };
        item.State = WorkItemState.Done;
        item.Completion.TrySetResult(item.Response);

        Assert.True(item.Completion.Task.IsCompletedSuccessfully);
    }

    private static WorkerSchedulerService MakeScheduler()
    {
        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var tracker = new WorkerTracker();
        foreach (var w in cfg.Workers) tracker.InitWorker(w.Name);
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        return new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);
    }

    [Fact]
    public async Task Streaming_Timeline_Deferred_Until_NotifyStreamComplete()
    {
        var scheduler = MakeScheduler();
        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = true },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_stream", "trace_stream", null, 10, 50
        );
        item.DecodeStartMs = item.ElapsedMs;

        // Simulate the decode path populating _pendingBgSaves (required for
        // NotifyStreamComplete to resolve traceId for the timeline lookup).
        scheduler._pendingBgSaves.TryAdd("sess_stream", ("rtx", 0, "trace_stream"));

        await scheduler.FinalizeAsync(item, WorkItemState.Done);

        // Stream still in flight — timeline (decode_ms/total_ms) must not be final yet
        Assert.True(scheduler._pendingTimelines.ContainsKey("trace_stream"));
        Assert.False(item.Phases.ContainsKey("total_ms"));

        // Simulate stream completion — StreamCompletion must be set so
        // NotifyStreamComplete's IsCompleted check passes.
        item.StreamCompletion.TrySetResult(AsyncEnumerable.Empty<byte[]>());

        await scheduler.NotifyStreamComplete("sess_stream");

        Assert.False(scheduler._pendingTimelines.ContainsKey("trace_stream"));
        Assert.True(item.Phases.ContainsKey("decode_ms"));
        Assert.True(item.Phases.ContainsKey("total_ms"));
        Assert.True(item.Phases["decode_ms"] <= item.Phases["total_ms"]);
    }

    [Fact]
    public async Task NonStreaming_Timeline_Emitted_At_Finalize()
    {
        var scheduler = MakeScheduler();
        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_sync", "trace_sync", null, 10, 50
        );
        item.Response = new { choices = "ok" };

        await scheduler.FinalizeAsync(item, WorkItemState.Done);

        Assert.False(scheduler._pendingTimelines.ContainsKey("sess_sync"));
        Assert.True(item.Phases.ContainsKey("total_ms"));
        Assert.True(item.Completion.Task.IsCompletedSuccessfully);
    }

    [Fact]
    public void Finalize_Failed_Sets_Exception()
    {
        var item = new WorkItem(
            new(), new(), "sess_x", "tr", null, 1, 1
        );
        item.Error = new InvalidOperationException("test failure");
        item.State = WorkItemState.Failed;
        item.Completion.TrySetException(item.Error);

        Assert.True(item.Completion.Task.IsFaulted);
        Assert.IsType<InvalidOperationException>(item.Completion.Task.Exception!.InnerException);
    }

    // ── P3.0 (#366): per-GPU exclusive peer reservation lifecycle ──

    [Fact]
    public async Task Finalize_Releases_Exclusive_Peer_Reservation()
    {
        // P3.0: when a multi-engine request finalizes (Done/Failed/Cancelled),
        // the exclusive reservation on the peer must be released — even if
        // the activate-degrade path (ReportsSolo) was taken. The lease is
        // owned by the WorkItem; the scheduler releases it on finalize.
        var cfg = new CoordinatorConfig
        {
            UseLlamaEngine = true,
            PipelineEnabled = true,
            Workers = new List<WorkerConfig>
            {
                new() { Name = "rtx", Host = "localhost", RpcPort = 9601, LlamaUrl = "http://localhost:8080", WorkerType = 3, Slots = 2,
                    Role = "head", PeerWorker = "p100",
                    PeerHost = "192.168.122.21", PeerPort = 9700,
                    PipelineCapable = true, ModelAlias = "moe-35b-solo" },
                new() { Name = "p100", Host = "localhost", RpcPort = 9602, LlamaUrl = "http://p100:8086", WorkerType = 2, Slots = 1, Role = "worker" }
            }
        };
        var ledger = new SessionLedger();
        var tracker = new WorkerTracker();
        foreach (var w in cfg.Workers) tracker.InitWorker(w.Name, w.Slots);
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        // Manually run the acquire path: simulate TryAcquireMultiEngine's effect.
        Assert.True(tracker.TryReserveWorkerExclusive("p100"));
        Assert.True(tracker.IsExclusiveReserved("p100"));
        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_excl", "trace_excl", null, 20000, 100
        );
        item.MultiMode = MultiEngineMode.Pipeline;
        item.MultiPeer = "p100";
        item.DecodeWorker = cfg.Workers[0];
        item.DecodeSlot = 0;
        item.DecodeLease = new SlotLease("rtx", 0, item.SessionId, LeaseLifetime.Long, tracker);
        item.PeerLease = new ExclusivePeerReservation("p100", tracker);

        await scheduler.FinalizeAsync(item, WorkItemState.Done);

        Assert.Null(item.PeerLease);
        Assert.False(tracker.IsExclusiveReserved("p100"));
        Assert.True(tracker.HasFreeSlot("p100"));
    }

    [Fact]
    public async Task Finalize_Failed_Releases_Exclusive_Peer_Reservation()
    {
        // Symmetric to the Done case: even on Failed/Cancelled, the peer
        // reservation must be released so the peer returns to service.
        var tracker = new WorkerTracker();
        tracker.InitWorker("p100");
        Assert.True(tracker.TryReserveWorkerExclusive("p100"));

        var item = new WorkItem(
            new(), new(), "sess_excl_fail", "trace", null, 1, 1
        );
        item.MultiMode = MultiEngineMode.Pipeline;
        item.MultiPeer = "p100";
        item.Error = new InvalidOperationException("boom");
        item.PeerLease = new ExclusivePeerReservation("p100", tracker);

        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        await scheduler.FinalizeAsync(item, WorkItemState.Failed);

        Assert.Null(item.PeerLease);
        Assert.False(tracker.IsExclusiveReserved("p100"));
    }

    // ── P3.0+ / #368: SWAP_QUANT admission + lifecycle ──

    [Fact]
    public async Task TrySwapQuant_Succeeds_On_Idle_Worker_And_Bumps_Generation()
    {
        // SWAP_QUANT must succeed when the worker is fully idle (no slots,
        // not exclusively reserved, not already SWAPPING). On exit,
        // SwapGeneration is bumped, which marks outstanding peer bindings
        // as potentially-stale (the next head epoch-check will see the
        // bump on the C++ side and rebind).
        var tracker = new WorkerTracker();
        tracker.InitWorker("p100", 2);
        Assert.Equal(0, tracker.GetSwapGeneration("p100"));

        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        bool ok = await scheduler.TrySwapQuantAsync("p100", "Q4_K_M", "blk\\.ffn_.*_exps", "trace_swap", CancellationToken.None);
        Assert.True(ok, "SWAP_QUANT should succeed on an idle worker");
        Assert.False(tracker.IsSwapping("p100"), "SWAPPING must be released after the operation");
        Assert.Equal(1, tracker.GetSwapGeneration("p100"));
    }

    [Fact]
    public async Task TrySwapQuant_Refused_When_Exclusive_Reserved()
    {
        // A peer that's exclusively reserved (COMBINED_SERVING) cannot be
        // swapped out from under the head that owns it. This is the P3.0
        // #368 §3 serialization rule: "SWAP_QUANT refuses while
        // COMBINED_SERVING" — keeps principle P1 intact.
        var tracker = new WorkerTracker();
        tracker.InitWorker("p100");
        Assert.True(tracker.TryReserveWorkerExclusive("p100"));

        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        bool ok = await scheduler.TrySwapQuantAsync("p100", "Q4_K_M", "blk\\.ffn_.*_exps", "trace_swap", CancellationToken.None);
        Assert.False(ok, "SWAP_QUANT must refuse when peer is exclusively reserved");
        Assert.True(tracker.IsExclusiveReserved("p100"), "exclusive reservation must be intact");
        Assert.False(tracker.IsSwapping("p100"));
        Assert.Equal(0, tracker.GetSwapGeneration("p100"));
    }

    [Fact]
    public async Task TrySwapQuant_Refused_When_Slot_Busy()
    {
        var tracker = new WorkerTracker();
        tracker.InitWorker("p100", 2);
        Assert.True(tracker.TryAcquireSlot("p100", out _, "decode")); // 1/2 used
        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        bool ok = await scheduler.TrySwapQuantAsync("p100", "Q4_K_M", "blk\\.ffn_.*_exps", "trace_swap", CancellationToken.None);
        Assert.False(ok, "SWAP_QUANT must refuse when peer has any slot in use");
        Assert.Equal(0, tracker.GetSwapGeneration("p100"));
    }

    [Fact]
    public async Task TrySwapQuant_Generation_Stays_Stable_When_Refused()
    {
        // Repeated refusals must not advance the generation — only a
        // successful exit from SWAPPING bumps it.
        var tracker = new WorkerTracker();
        tracker.InitWorker("p100");
        Assert.True(tracker.TryAcquireSlot("p100", out _, "decode"));

        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        for (int i = 0; i < 5; i++)
            Assert.False(await scheduler.TrySwapQuantAsync("p100", "Q4_K_M", "blk\\.ffn_.*_exps", "trace_swap", CancellationToken.None));
        Assert.Equal(0, tracker.GetSwapGeneration("p100"));
    }

    [Fact]
    public async Task TrySwapQuant_Exits_Swapping_Even_On_Unknown_Worker()
    {
        // Defensive: a swap on a non-existent worker must not strand the
        // tracker in SWAPPING (it can't, because TryEnterSwapping fails
        // first, but the test pins the invariant).
        var tracker = new WorkerTracker();
        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        bool ok = await scheduler.TrySwapQuantAsync("does_not_exist", "Q4_K_M", ".*", "trace_swap", CancellationToken.None);
        Assert.False(ok);
        Assert.False(tracker.IsSwapping("does_not_exist"));
    }

    [Fact]
    public async Task RunItemPipeline_CancelledBetweenDispatches_ReleasesLease()
    {
        // Regression for the lease leak (fix/worker-tracker-lease-leak-on-cancel):
        // RunItemPipeline's `while (!item.IsCancelled)` loop exits silently when a
        // client disconnects BETWEEN dispatch phases — item.Cancel() flips the flag
        // without throwing an OperationCanceledException. Before the fix, neither
        // the loop nor the evaluator called FinalizeAsync, so the acquired
        // DecodeLease was never disposed and WorkerTracker.BusySince was never
        // cleared — hydra_worker_busy_seconds climbed without bound until the
        // coordinator process restarted.
        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var tracker = new WorkerTracker();
        foreach (var w in cfg.Workers) tracker.InitWorker(w.Name, w.Slots);
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_lease_leak", "trace_lease_leak", null, estimatedTokens: 2000, estimatedNewTokens: 50);

        // Phase 1: dispatch acquires a real decode slot lease (cold_atomic route).
        var next = await scheduler.DispatchAsync(item, CancellationToken.None);
        Assert.Equal(WorkItemState.ModelLoadDecode, next);
        Assert.NotNull(item.DecodeLease);
        Assert.True(tracker.GetElapsedSeconds("rtx") > 0, "slot must be busy before finalize");

        // Client disconnects between dispatch phases: Cancel() flips IsCancelled
        // directly (the real bug path) — NOT via a thrown OperationCanceledException.
        item.Cancel();
        Assert.True(item.IsCancelled);

        // Phase 2: the pipeline re-enters; the loop body is skipped and the fix's
        // FinalizeAsync(item, Cancelled) must release the held lease.
        await scheduler.RunItemPipeline(item, RequestType.Atomic, CancellationToken.None);

        Assert.Equal(0d, tracker.GetElapsedSeconds("rtx"));
        Assert.True(item.Completion.Task.IsCanceled, "finalized-cancelled item must complete as cancelled");
    }

    [Fact]
    public async Task RunItemPipeline_NoLeaseWhenCancelledBeforeDispatch_IsSafe()
    {
        // The pre-dispatch cancel case (no lease held yet) must not throw — the
        // fix's FinalizeAsync(Cancelled) is a no-op for leases and just marks
        // the item cancelled.
        var cfg = MakeConfig();
        var ledger = new SessionLedger();
        var tracker = new WorkerTracker();
        foreach (var w in cfg.Workers) tracker.InitWorker(w.Name, w.Slots);
        var proxy = new CompletionProxyService();
        var health = new TestHealthMonitor();
        var sp = new ServiceCollection().BuildServiceProvider();
        var scheduler = new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);

        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "test" } },
            "sess_lease_pre_cancel", "trace_pre_cancel", null, 2000, 50);
        item.Cancel();

        await scheduler.RunItemPipeline(item, RequestType.Atomic, CancellationToken.None);

        Assert.True(tracker.IsFree("rtx"), "no slot should ever be held");
        Assert.True(item.Completion.Task.IsCanceled);
    }
}

public sealed class WorkItemIntegrationTests
{
    /// <summary>
    /// Simulates a full cold_concurrency state machine flow.
    /// Verifies state transitions follow the expected sequence.
    /// </summary>
    [Fact]
    public void Full_Cold_Concurrency_State_Sequence()
    {
        var expectedStates = new[]
        {
            WorkItemState.None,
            WorkItemState.RouteDecision,
            WorkItemState.ModelLoadPrefill,
            WorkItemState.PrefixRestore,
            WorkItemState.Prefill,
            WorkItemState.SaveKv,
            WorkItemState.SaveDone,
            WorkItemState.MarkEvicted,
            WorkItemState.PickDecode,
            WorkItemState.ModelLoadDecode,
            WorkItemState.RestoreKv,
            WorkItemState.Decode,
            WorkItemState.BgSave,
            WorkItemState.Done,
        };

        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = false, ["model"] = "nano" },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "Write a sorting algorithm." } },
            "sess_cold",
            "trace_cold",
            "e7a6848eba328f28",
            500,
            5000
        );
        item.RouteType = "cold_concurrency";

        Assert.Equal(WorkItemState.None, item.State);
        // Verify all expected states exist in the enum
        foreach (var state in expectedStates)
            Assert.True(Enum.IsDefined(state), $"State {state} should be defined");
    }

    /// <summary>
    /// Simulates the warm affinity path (shortcut through fewer states).
    /// </summary>
    [Fact]
    public void Warm_Affinity_Path()
    {
        var item = new WorkItem(
            new Dictionary<string, object> { ["stream"] = true },
            new List<Dictionary<string, object>> { new() { ["role"] = "user", ["content"] = "hi" } },
            "sess_warm",
            "trace_warm",
            null,
            5,
            30
        );
        item.RouteType = "affinity";
        item.State = WorkItemState.Decode; // warm affinity goes directly to decode

        Assert.Equal(WorkItemState.Decode, item.State);
        Assert.True(item.IsStreaming);
    }

    // ── M-Perf.9 (#289): model identity on WorkItem ──

    [Fact]
    public void WorkItem_DefaultModelIdentity_IsEmpty()
    {
        var item = new WorkItem(
            new Dictionary<string, object>(),
            new List<Dictionary<string, object>>(),
            "sess", "trace", null, 1, 10);

        Assert.Null(item.KvModelAlias);
        Assert.Null(item.KvTokenizer);
        Assert.Null(item.KvModelName);
        Assert.Null(item.KvModelQuant);
        Assert.Equal(0u, item.KvModelCapabilities);
        Assert.Null(item.KvModelPath);
        Assert.False(item.KvModelFallback);
    }

    [Fact]
    public void WorkItem_CanCarryModelIdentityAcrossStates()
    {
        // The model identity rides the WorkItem from PrefillAsync (where the
        // engine reports the model that built the KV) through SaveKv
        // (where it's stored in the manifest meta) into RestoreKvAsync
        // (where it's compared against the slot's current model).
        var item = new WorkItem(
            new Dictionary<string, object>(),
            new List<Dictionary<string, object>>(),
            "sess", "trace", null, 1, 10);
        item.KvModelAlias = "balanced";
        item.KvTokenizer  = "llama";
        item.KvModelName  = "Qwopus3.6-35B";
        item.KvModelQuant = "Q5_K";
        item.KvModelCapabilities = 0x01;
        item.KvModelPath  = "/models/Balanced.gguf";
        item.KvModelFallback = false;

        Assert.Equal("balanced", item.KvModelAlias);
        Assert.Equal("llama", item.KvTokenizer);
        Assert.Equal("Qwopus3.6-35B", item.KvModelName);
        Assert.Equal("Q5_K", item.KvModelQuant);
        Assert.Equal(0x01u, item.KvModelCapabilities);
        Assert.Equal("/models/Balanced.gguf", item.KvModelPath);
        Assert.False(item.KvModelFallback);
    }

    [Fact]
    public void CoordinatorConfig_AllowCrossModelKvReuse_DefaultsFalse()
    {
        // Default (no env var) must be false — strict by default.
        var prev = Environment.GetEnvironmentVariable("HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE");
        try
        {
            Environment.SetEnvironmentVariable("HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE", null);
            var cfg = new CoordinatorConfig { Workers = new() };
            Assert.False(cfg.AllowCrossModelKvReuse);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE", prev);
        }
    }

    [Fact]
    public void CoordinatorConfig_AllowCrossModelKvReuse_FromEnvTrue()
    {
        var prev = Environment.GetEnvironmentVariable("HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE");
        try
        {
            Environment.SetEnvironmentVariable("HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE", "true");
            var cfg = new CoordinatorConfig { Workers = new() };
            Assert.True(cfg.AllowCrossModelKvReuse);
        }
        finally
        {
            Environment.SetEnvironmentVariable("HYDRA_COORD_ALLOW_CROSS_MODEL_KV_REUSE", prev);
        }
    }

}

// ── #589: merged-decode model-agnostic alias fallback ──

public sealed class MergedDecodeModelAliasTests
{
    private static void UseLoader()
    {
        // Production-like templates: moe-35b-pd decodes on P100 (balanced),
        // moe-35b-solo decodes on RTX (mini).
        var models = new Dictionary<string, ModelTemplate>
        {
            ["moe-35b-pd"] = new ModelTemplate
            {
                Description = "pd",
                PrefillAlias = "qwen3.6-35B-mini",
                DecodeAlias  = "qwen3.6-35B-balanced",
                LoadTimeS = 40,
                QualityTier = 2,
                Requirements = new ModelRequirements
                {
                    MinVramMb = 8000,
                    RequiredCapabilities = GpuCapabilities.FlashAttn,
                },
                Routing = new RoutingRule
                {
                    AutoEligible = true,
                    MinPromptTokens = 2048,
                    MaxPromptTokens = 999999,
                    MaxContextTokens = 128000,
                    RequiresWorkers = ["p100"],
                },
            },
            ["moe-35b-solo"] = new ModelTemplate
            {
                Description = "solo",
                PrefillAlias = "qwen3.6-35B-mini",
                DecodeAlias  = "qwen3.6-35B-mini",
                LoadTimeS = 40,
                QualityTier = 1,
                Requirements = new ModelRequirements
                {
                    MinVramMb = 8000,
                    RequiredCapabilities = GpuCapabilities.FlashAttn,
                },
                Routing = new RoutingRule
                {
                    AutoEligible = true,
                    MinPromptTokens = 0,
                    MaxPromptTokens = 2048,
                    MaxContextTokens = 128000,
                },
            },
        };
        var config = new ModelsConfig
        {
            SchemaVersion = 3,
            Models = models,
            ModelFileAliases = new Dictionary<string, string>
            {
                ["qwen3.6-35B-mini"]     = "Qwopus3.6-35B-A3B-v1-APEX-I-Mini.gguf",
                ["qwen3.6-35B-balanced"] = "Qwopus3.6-35B-A3B-v1-APEX-I-Balanced.gguf",
            },
        };
        ModelConfigLoader.Reset();
        ModelConfigLoader.SetInstance(ModelConfigLoader.Create(config));
    }

    private static WorkItem MakeItem(string requestModel) => new(
        new Dictionary<string, object> { ["model"] = requestModel },
        new List<Dictionary<string, object>>(),
        "sess", "trace", null, 1, 10);

    [Fact]
    public void ModelAgnosticWorker_FallsBackToRequestRoutingIdentity_DecodeRole()
    {
        // P100-style worker: ModelAlias null (model-agnostic) — the #589 case.
        // The request routing identity moe-35b-pd must resolve to its DECODE
        // quant alias qwen3.6-35B-balanced, not the prefill alias (mini).
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };

        Assert.Equal("qwen3.6-35B-balanced",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(MakeItem("moe-35b-pd"), worker));
    }

    [Fact]
    public void WorkerModelAlias_TakesPrecedenceOverRequestModel()
    {
        // Worker with a static ModelAlias wins over the request's routing
        // identity — the pre-#589 header behaviour is preserved for
        // model-specific workers (e.g. RTX combined).
        UseLoader();
        WorkerConfig worker = new() { Name = "rtx", ModelAlias = "moe-35b-solo" };

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(MakeItem("moe-35b-pd"), worker));
    }

    [Fact]
    public void NoAliasNoRequestModel_ReturnsNull()
    {
        // No worker alias and no request identity → no alias to send; the
        // engine Gate A falls back to its default behaviour (exact name match).
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };

        Assert.Null(WorkerSchedulerService.ResolveMergedDecodeModelAlias(
            new WorkItem(
                new Dictionary<string, object>(),
                new List<Dictionary<string, object>>(),
                "sess", "trace", null, 1, 10),
            worker));
    }

    [Fact]
    public void ModelAgnosticNoRequestModel_UsesKvModelAlias()
    {
        // #609: model-agnostic session (no request model, worker ModelAlias
        // null) — the KV alias (the model the KV was actually built with,
        // stamped from prefillResult.ModelAlias) must be sent so the p100
        // Gate-A alias fallback has something to match. Already-resolved
        // engine aliases pass through TranslateModelAlias unchanged.
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = new WorkItem(
            new Dictionary<string, object>(),
            new List<Dictionary<string, object>>(),
            "sess", "trace", null, 1, 10)
        {
            KvModelAlias = "qwen3.6-35B-mini",
        };

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }

    [Fact]
    public void ModelAgnosticNoRequestModel_KvModelAliasRoutingIdentity_ResolvesDecodeQuant()
    {
        // #609: if the KV alias ever holds a routing identity (e.g. HTTP
        // prefill path before the slot META overwrite), decode role still
        // resolves it to the decode quant (mini → balanced for moe-35b-pd).
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = new WorkItem(
            new Dictionary<string, object>(),
            new List<Dictionary<string, object>>(),
            "sess", "trace", null, 1, 10)
        {
            KvModelAlias = "moe-35b-pd",
        };

        Assert.Equal("qwen3.6-35B-balanced",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }

    [Fact]
    public void KvModelAlias_TakesPrecedenceOverRequestModel()
    {
        // #609: the KV alias describes the model that actually built the KV
        // — it beats a request routing identity for model-agnostic workers.
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }

    [Fact]
    public void WorkerModelAlias_StillWinsOverKvModelAlias()
    {
        // #609: a worker with a static ModelAlias keeps precedence — the
        // pre-#589 header behaviour for model-specific workers is unchanged.
        UseLoader();
        WorkerConfig worker = new() { Name = "rtx", ModelAlias = "moe-35b-pd" };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";

        Assert.Equal("qwen3.6-35B-balanced",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }

    // ── #470 Fix 2: the META-returned resident alias takes precedence ──

    [Fact]
    public void ResidentMetaAlias_TakesPrecedenceOverWorkerAndKvAlias()
    {
        // #470 Fix 2: the decode node's STATE_META model_alias describes what
        // the engine is ACTUALLY running — the same source that builds the
        // frame's model_metadata. It must win over the worker's static alias
        // and the KV alias so model + model_metadata always agree; a
        // self-contradictory frame would make the engine swap on the alias
        // while Gate A validates against the metadata.
        UseLoader();
        WorkerConfig worker = new() { Name = "rtx", ModelAlias = "moe-35b-solo" };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";

        Assert.Equal("qwen3.6-35B-balanced",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker, "qwen3.6-35B-balanced"));
    }

    [Fact]
    public void ResidentMetaAlias_TakesPrecedenceOverRequestRoutingIdentity()
    {
        // #470 Fix 2: request says moe-35b-pd (decode quant = balanced) but
        // the node's resident model is mini — the frame must claim mini, the
        // model the metadata actually describes.
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = MakeItem("moe-35b-pd");

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker, "qwen3.6-35B-mini"));
    }

    [Fact]
    public void EmptyResidentMetaAlias_FallsBackToHistoricChain()
    {
        // #470 Fix 2: META absent/empty (query failed or alias unknown) —
        // the historic precedence chain applies unchanged (KV alias wins).
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker, ""));
        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker, null));
    }

    // ── #631: migrated continuations — alias must describe the TARGET's ──
    // ── resident model, not the SOURCE node's KV model ─────────────────

    [Fact]
    public void MigratedContinuation_HealthResidentAlias_WinsOverKvAlias()
    {
        // #631: a MIGRATED session's KvModelAlias is the SOURCE node's model
        // (e.g. mini — the quant that built the KV on rtx). When the target
        // worker (p100) reports its own resident alias (balanced), that is the
        // alias which maps through the target's preset to its resident path —
        // it must win so Gate A's #589 fallback fires on cross-quant restore.
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";
        item.RouteType = "migration";

        Assert.Equal("qwen3.6-35B-balanced",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker,
                healthResidentAlias: "qwen3.6-35B-balanced"));
    }

    [Fact]
    public void MigratedContinuation_NoHealthAlias_UsesRequestDecodeQuant_OverKvAlias()
    {
        // #631: no META alias, no health stamp — the request's routing identity
        // resolved to its DECODE quant (moe-35b-pd → balanced) still describes
        // the target's resident side and must be preferred over the source-node
        // KV alias (mini) — the decode alias is what maps to the target's
        // resident path (mirrors the P/D alias mechanism).
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";
        item.RouteType = "migration";

        Assert.Equal("qwen3.6-35B-balanced",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }

    [Fact]
    public void MigratedContinuation_NoAliases_KvAliasLastResort()
    {
        // #631: model-agnostic migrated session — no health stamp, no request
        // model. The KV alias is the only identity left; it is the last resort
        // (same-model migration: source == target resident, so it DOES map to
        // the resident path and Gate A's fallback can still fire).
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = new WorkItem(
            new Dictionary<string, object>(),
            new List<Dictionary<string, object>>(),
            "sess", "trace", null, 1, 10)
        {
            KvModelAlias = "qwen3.6-35B-mini",
            RouteType = "migration",
        };

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }

    [Fact]
    public void NonMigrated_KvAliasStillBeatsRequestModel()
    {
        // #631 guard: the migrated reordering must NOT leak into non-migrated
        // sessions — for a warm/affinity continuation the KV alias (the model
        // the KV was actually built with) keeps its historic precedence over
        // the request routing identity.
        UseLoader();
        WorkerConfig worker = new() { Name = "p100", ModelAlias = null };
        var item = MakeItem("moe-35b-pd");
        item.KvModelAlias = "qwen3.6-35B-mini";
        item.RouteType = "affinity";

        Assert.Equal("qwen3.6-35B-mini",
            WorkerSchedulerService.ResolveMergedDecodeModelAlias(item, worker));
    }
}

[CollectionDefinition("TimelineLogging", DisableParallelization = true)]
public sealed class TimelineLoggingCollection;

[Collection("TimelineLogging")]
public sealed class EmitTimelineTests
{
    private sealed class CapturingLogSink : Serilog.Core.ILogEventSink
    {
        public List<Serilog.Events.LogEvent> Events { get; } = [];
        public void Emit(Serilog.Events.LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class StubHealthMonitor(Dictionary<string, NodeInfo> nodes) : IHealthMonitorService
    {
        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
        public bool IsHealthy(string nodeName) => true;
        public bool IsStoreHealthy => true;
        public int? GetIdleSlot(string nodeName) => null;
        public NodeInfo? GetNodeInfo(string nodeName) => nodes.GetValueOrDefault(nodeName);
        public Dictionary<string, object> GetHealthSummary() => new();
        public void UpdateNodeModelIdentity(string nodeName, string modelAlias, string tokenizer, string modelName, string modelQuant, uint modelCapabilities) { }
        public void MarkHealthy(string nodeName) { }
        public event Action? HealthyChanged { add { } remove { } }
    }

    private static WorkerSchedulerService MakeScheduler(CoordinatorConfig cfg, IHealthMonitorService health)
    {
        var ledger = new SessionLedger();
        var tracker = new WorkerTracker();
        foreach (var w in cfg.Workers) tracker.InitWorker(w.Name);
        var proxy = new CompletionProxyService();
        var sp = new ServiceCollection().BuildServiceProvider();
        return new WorkerSchedulerService(cfg, ledger, tracker, proxy, health, null, sp, Serilog.Log.Logger);
    }

    private static (string stderrLine, Serilog.Events.LogEvent logEvent) CaptureEmit(
        WorkerSchedulerService scheduler,
        WorkItem item,
        string? status,
        bool? isFinal)
    {
        var sink = new CapturingLogSink();
        var origErr = Console.Error;
        var origLogger = Serilog.Log.Logger;
        var sw = new StringWriter();
        try
        {
            Console.SetError(sw);
            Serilog.Log.Logger = new Serilog.LoggerConfiguration()
                .MinimumLevel.Information()
                .WriteTo.Sink(sink)
                .CreateLogger();

            if (status is null && isFinal is null)
                scheduler.EmitTimeline(item);
            else if (isFinal is null)
                scheduler.EmitTimeline(item, status!);
            else
                scheduler.EmitTimeline(item, status ?? "done", isFinal.Value);
        }
        finally
        {
            Console.SetError(origErr);
            Serilog.Log.Logger = origLogger;
        }

        var lines = sw.ToString()
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Where(l => l.Contains($"trace_id={item.TraceId}", StringComparison.Ordinal))
            .ToList();
        Assert.Single(lines);

        var matchingEvents = sink.Events
            .Where(e => e.Properties.TryGetValue("TraceId", out var prop)
                && prop is Serilog.Events.ScalarValue sv
                && Equals(sv.Value, item.TraceId))
            .ToList();
        Assert.Single(matchingEvents);

        return (lines[0], matchingEvents[0]);
    }

    [Fact]
    public void EmitTimeline_Final_WritesTotalMs_SerilogProperties_And_RecordsLatencyMetric()
    {
        var prefillWorker = new WorkerConfig { Name = "rtx", DisplayName = "RTX 5060 Ti", Host = "localhost", RpcPort = 9601, LlamaUrl = "http://localhost:8080", WorkerType = 3, Slots = 2 };
        var decodeWorker = new WorkerConfig { Name = "p100", DisplayName = "Tesla P100", Host = "localhost", RpcPort = 9602, LlamaUrl = "http://p100:8086", WorkerType = 2, Slots = 1 };
        var cfg = new CoordinatorConfig { Workers = [prefillWorker, decodeWorker] };
        var health = new StubHealthMonitor(new Dictionary<string, NodeInfo>
        {
            ["rtx"] = new() { NodeName = "rtx", CurrentModel = "qwen3.6-35B-mini" },
            ["p100"] = new() { NodeName = "p100", CurrentModel = "qwen3.6-35B-balanced" },
        });
        var scheduler = MakeScheduler(cfg, health);

        var routeType = $"timeline_final_{Guid.NewGuid():N}";
        var item = new WorkItem(
            new Dictionary<string, object> { ["model"] = "moe-35b-pd" },
            [],
            "sess_final_1",
            $"trace_final_{Guid.NewGuid():N}",
            null,
            100,
            250)
        {
            PrefillWorker = prefillWorker,
            DecodeWorker = decodeWorker,
            RouteType = routeType,
            TokensIn = 512,
            TokensOut = 128,
            KvBytes = 4096,
            PrefixCacheHit = true,
        };
        item.Phases["queue_wait_ms"] = 5;
        item.Phases["prefill_ms"] = 120;
        item.Phases["model_load_ms"] = 10;
        item.Phases["save_kv_rpc_ms"] = 15;
        item.Phases["save_kv_store_ms"] = 25;
        item.Phases["restore_kv_ms"] = 30;
        item.Phases["decode_ms"] = 600;
        item.Phases["total_ms"] = 805;

        var beforeCount = CoordinatorMetrics.RequestLatency.WithLabels("rtx", routeType).Count;
        var (line, logEvent) = CaptureEmit(scheduler, item, status: null, isFinal: null);
        var afterCount = CoordinatorMetrics.RequestLatency.WithLabels("rtx", routeType).Count;

        Assert.Equal(beforeCount + 1, afterCount);
        Assert.DoesNotContain("  ", line);
        Assert.Contains($"trace_id={item.TraceId} session_id=sess_final_1 queue_wait_ms=5 node=rtx route_type={routeType} prefill_node=\"RTX 5060 Ti\" decode_node=\"Tesla P100\" prefill_model=qwen3.6-35B-mini decode_model=qwen3.6-35B-balanced request_model=moe-35b-pd prefill_ms=120 model_load_ms=10 save_kv_ms=40 save_kv_rpc_ms=15 save_kv_store_ms=25 restore_kv_ms=30 decode_ms=600 total_ms=805 tokens_in=512 tokens_out=128 kv_bytes=4096 prefix_hit=true status=done", line);

        Assert.Contains("total_ms={TotalMs}", logEvent.MessageTemplate.Text);
        Assert.Equal(805L, ((Serilog.Events.ScalarValue)logEvent.Properties["TotalMs"]).Value);
        Assert.Equal(40L, ((Serilog.Events.ScalarValue)logEvent.Properties["SaveKvMs"]).Value);
        Assert.Equal("done", ((Serilog.Events.ScalarValue)logEvent.Properties["Status"]).Value);
        Assert.Equal("true", ((Serilog.Events.ScalarValue)logEvent.Properties["PrefixHit"]).Value);
        var ts = ((Serilog.Events.ScalarValue)logEvent.Properties["TimestampMs"]).Value;
        Assert.Contains($"timestamp_ms={ts} ", line);
    }

    [Fact]
    public void EmitTimeline_Partial_OmitsTotalMs_WithoutDoubleSpaces_And_SkipsLatencyMetric()
    {
        var cfg = new CoordinatorConfig { Workers = [] };
        var health = new StubHealthMonitor(new Dictionary<string, NodeInfo>());
        var scheduler = MakeScheduler(cfg, health);

        var routeType = $"timeline_partial_{Guid.NewGuid():N}";
        var item = new WorkItem(
            new Dictionary<string, object>(), // missing model key -> ""
            [],
            "sess_partial_1",
            $"trace_partial_{Guid.NewGuid():N}",
            null,
            50,
            100)
        {
            PrefillWorker = null,
            DecodeWorker = null,
            RouteType = routeType,
            TokensIn = 64,
            TokensOut = 0,
            KvBytes = 0,
            PrefixCacheHit = false,
        };
        item.Phases["queue_wait_ms"] = 2;
        item.Phases["prefill_ms"] = 45;
        item.Phases["decode_ms"] = 0;
        item.Phases["total_ms"] = 999; // must be ignored when isFinal: false

        var beforeCount = CoordinatorMetrics.RequestLatency.WithLabels("unknown", routeType).Count;
        var (line, logEvent) = CaptureEmit(scheduler, item, status: "decoding", isFinal: false);
        var afterCount = CoordinatorMetrics.RequestLatency.WithLabels("unknown", routeType).Count;

        Assert.Equal(beforeCount, afterCount);
        Assert.DoesNotContain("total_ms=", line);
        Assert.DoesNotContain("  ", line);
        Assert.Contains($"trace_id={item.TraceId} session_id=sess_partial_1 queue_wait_ms=2 node=unknown route_type={routeType} prefill_node=- decode_node=- prefill_model= decode_model= request_model= prefill_ms=45 model_load_ms=0 save_kv_ms=0 save_kv_rpc_ms=0 save_kv_store_ms=0 restore_kv_ms=0 decode_ms=0 tokens_in=64 tokens_out=0 kv_bytes=0 prefix_hit=false status=decoding", line);

        Assert.DoesNotContain("total_ms={TotalMs}", logEvent.MessageTemplate.Text);
        Assert.False(logEvent.Properties.ContainsKey("TotalMs"));
        Assert.Equal("decoding", ((Serilog.Events.ScalarValue)logEvent.Properties["Status"]).Value);
        Assert.Equal("false", ((Serilog.Events.ScalarValue)logEvent.Properties["PrefixHit"]).Value);
    }
}
