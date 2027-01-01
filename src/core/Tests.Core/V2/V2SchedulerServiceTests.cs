using System.Runtime.CompilerServices;
using System.Text;
using Hydra.Core.V2;
using Serilog;

namespace Tests.Core.V2;

public sealed class V2SchedulerServiceTests
{
    private static readonly ILogger Log = Serilog.Log.ForContext("component", "v2-test");

    private static (V2SchedulerService Scheduler, PrefixDirectory Directory, V2HeadRegistry Heads, FakeHeadControl Control, CompatTuple Template)
        Build(int tokenCount = 300)
    {
        var tokens = V2Fixtures.Tokens(tokenCount);
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-3060"));
        var control = new FakeHeadControl();
        var template = V2Fixtures.Template();
        var scheduler = new V2SchedulerService(new FakeTokenizer(tokens), dir, heads,
            new AffinityRouter(dir), control, Log, template);
        return (scheduler, dir, heads, control, template);
    }

    private static List<Dictionary<string, object>> Messages(string content) =>
        [new Dictionary<string, object> { ["role"] = "user", ["content"] = content }];

    [Fact]
    public async Task MultiTurn_Routes_To_Local_Head_With_Zero_Kv_Through_Main()
    {
        var (scheduler, dir, _, control, _) = Build();
        var request = new Dictionary<string, object>();

        var first = Assert.IsType<Dictionary<string, object>>(
            await scheduler.SubmitAsync(request, Messages("turn 1"), "s-1", 300, 32, null, default));
        Assert.Equal("head-3060", first["head_id"]);
        Assert.Equal(0, first["prefix_blocks_hit"]);
        Assert.Equal(0L, first["kv_bytes_through_main"]);
        Assert.Equal(3, dir.EntryCount);

        var second = Assert.IsType<Dictionary<string, object>>(
            await scheduler.SubmitAsync(request, Messages("turn 2"), "s-1", 300, 32, null, default));
        Assert.Equal("head-3060", second["head_id"]);
        Assert.Equal(3, second["prefix_blocks_hit"]);
        Assert.Equal(300, second["recompute_from_token"]); // clamped to prompt length
        Assert.Equal("prefix_hit", second["route_reason"]);
        Assert.Equal(0L, second["kv_bytes_through_main"]);
        Assert.Equal("head-3060", scheduler.LastDispatchedNode);
        Assert.Equal(3, dir.EntryCount); // no new metadata for already-cached blocks

        Assert.Equal(2, control.Requests.Count);
        Assert.All(control.Requests, r =>
        {
            Assert.Equal(300, r.PromptTokens.Length);
            Assert.Equal(3, r.BlockHashes.Length);
            Assert.Contains(r.RecomputeFromToken, new[] { 0, 300 });
        });
        Assert.Equal(300, control.Requests[1].RecomputeFromToken);
    }

    [Fact]
    public async Task Streaming_Result_Is_An_Async_Enumerable_Of_Bytes()
    {
        var (scheduler, _, _, control, _) = Build();
        control.Stream = OneChunk();
        var request = new Dictionary<string, object> { ["stream"] = true };

        var result = await scheduler.SubmitAsync(request, Messages("hi"), "s-2", 300, 8, null, default);
        var stream = Assert.IsAssignableFrom<IAsyncEnumerable<byte[]>>(result);
        var chunks = new List<string>();
        await foreach (var chunk in stream)
            chunks.Add(Encoding.UTF8.GetString(chunk));
        Assert.All(chunks, c => Assert.StartsWith("data: ", c));
        Assert.Contains(chunks, c => c.Contains("\"content\":\"ok\""));
        Assert.Equal("data: [DONE]\n\n", chunks[^1]);
    }

    [Fact]
    public async Task Evicted_Prefix_Resumes_On_Another_Head_Without_Transferring_Kv()
    {
        var (scheduler, dir, heads, control, template) = Build(384);
        heads.Unregister("head-3060");
        heads.Register(V2Fixtures.Head("head-a", free: 1));
        heads.Register(V2Fixtures.Head("head-b", free: 3));
        var hashes = BlockHashChain.Compute(V2Fixtures.Tokens(384), template.HashSeed);
        dir.Record(template, hashes[0], "head-a", 0, 1);
        dir.Record(template, hashes[1], "head-a", 0, 2);
        dir.Record(template, hashes[2], "head-b", 0, 3);
        dir.EvictSlot("head-b", 0);
        heads.Heartbeat("head-a", 0, true);

        var result = Assert.IsType<Dictionary<string, object>>(
            await scheduler.SubmitAsync(new Dictionary<string, object>(), Messages("hi"),
                "s-3", 384, 8, null, default));

        Assert.Equal("head-b", result["head_id"]);
        Assert.Equal("suffix_recompute", result["route_reason"]);
        Assert.Equal(256, result["recompute_from_token"]);
        Assert.Equal(0L, result["kv_bytes_through_main"]);
        Assert.Equal(256, control.Requests[0].RecomputeFromToken);
    }

    [Fact]
    public async Task Head_Without_An_Engine_Is_Skipped_Until_Its_Next_Heartbeat()
    {
        var (scheduler, _, heads, control, _) = Build();
        heads.Register(V2Fixtures.Head("head-dead", free: 9)); // most free slots, so routed first
        control.DownHeads.Add("head-dead");
        async Task<object> Send() => Assert.IsType<Dictionary<string, object>>(await scheduler.SubmitAsync(
            new Dictionary<string, object>(), Messages("hi"), "s", 300, 8, null, default))["head_id"];

        Assert.Equal("head-3060", await Send());
        Assert.Equal("head-3060", await Send());
        Assert.Single(control.Requests, r => r.Head.Id == "head-dead");

        control.DownHeads.Add("head-3060");
        await Assert.ThrowsAsync<InvalidOperationException>(Send);

        control.DownHeads.Clear();
        heads.Heartbeat("head-dead", 9, true);
        Assert.Equal("head-dead", await Send());
        Assert.All(heads.Snapshot(), h => Assert.Equal(h.Id == "head-dead" ? 9 : 2, h.FreeSlots));
    }

    [Fact]
    public async Task V2_Migration_And_Quant_Swap_Are_Explicitly_Phase_Two()
    {
        var (scheduler, _, _, _, _) = Build();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            scheduler.MigrateSessionAsync("s", "other", default));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            scheduler.TrySwapQuantAsync("head", "Q4_K_M", ".*", "t", default));
    }

    [Fact]
    public void EvictSlot_Invalidates_Stale_PrefixDirectory_Bindings()
    {
        var (scheduler, dir, _, _, _) = Build();
        var request = new Dictionary<string, object>();

        _ = scheduler.SubmitAsync(request, Messages("turn 1"), "s-1", 300, 32, null, default)
            .GetAwaiter().GetResult();
        Assert.Equal(3, dir.EntryCount);

        var affected = scheduler.EvictSlot("head-3060", 7);
        Assert.Equal(3, affected);

        var compat = V2Fixtures.Template();
        var hashes = BlockHashChain.Compute(V2Fixtures.Tokens(300), compat.HashSeed);
        foreach (var h in hashes)
            Assert.All(dir.Lookup(compat, h), e => Assert.True(e.Evicted));
    }

    [Fact]
    public async Task EvictSlotAsync_Invalidates_Stale_PrefixDirectory_Bindings()
    {
        var (scheduler, dir, _, _, _) = Build();
        var request = new Dictionary<string, object>();

        await scheduler.SubmitAsync(request, Messages("turn 1"), "s-1", 300, 32, null, default);
        var affected = await scheduler.EvictSlotAsync("head-3060", 7, default);
        Assert.Equal(3, affected);
    }

    [Fact]
    public async Task Exec_Result_With_EvictedSlot_Equal_SlotId_Does_Not_Tombstone_Newly_Bound_Blocks()
    {
        var (scheduler, dir, _, control, _) = Build();
        control.SlotId = 7;
        control.EvictedSlot = 7; // LRU replaced the same slot id

        var request = new Dictionary<string, object>();
        await scheduler.SubmitAsync(request, Messages("turn 1"), "s-1", 300, 32, null, default);

        var compat = V2Fixtures.Template();
        var hashes = BlockHashChain.Compute(V2Fixtures.Tokens(300), compat.HashSeed);
        foreach (var h in hashes)
            Assert.All(dir.Lookup(compat, h), e => Assert.False(e.Evicted));
    }

    private static async IAsyncEnumerable<byte[]> OneChunk(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return Encoding.UTF8.GetBytes("ok");
    }
}
