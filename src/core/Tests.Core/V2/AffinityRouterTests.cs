using Hydra.Core.V2;

namespace Tests.Core.V2;

public sealed class AffinityRouterTests
{
    private static AffinityRouter Router(PrefixDirectory dir) => new(dir);

    [Fact]
    public void Longest_Prefix_Wins_Even_When_Another_Head_Is_Newer()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-a", free: 2));
        heads.Register(V2Fixtures.Head("head-b", free: 1));
        var compat = V2Fixtures.Template();
        ulong[] hashes = [11, 22, 33];
        dir.Record(compat, 11, "head-a", 0, 100);
        dir.Record(compat, 22, "head-a", 0, 101);
        dir.Record(compat, 11, "head-b", 0, 10);
        dir.Record(compat, 22, "head-b", 0, 11);
        dir.Record(compat, 33, "head-b", 0, 12);

        var decision = Router(dir).Route(compat, hashes, 384, heads);

        Assert.Equal("head-b", decision.HeadId);
        Assert.Equal(3, decision.MatchedBlocks);
        Assert.Equal(384, decision.RecomputeFromToken);
        Assert.Equal("prefix_hit", decision.Reason);
        Assert.False(decision.IsFallback);
    }

    [Fact]
    public void Equal_Length_Prefix_Tie_Breaks_On_Most_Recent_Block()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-a"));
        heads.Register(V2Fixtures.Head("head-b"));
        var compat = V2Fixtures.Template();
        dir.Record(compat, 11, "head-a", 0, 10);
        dir.Record(compat, 22, "head-a", 0, 11);
        dir.Record(compat, 11, "head-b", 0, 20);
        dir.Record(compat, 22, "head-b", 0, 21);

        var decision = Router(dir).Route(compat, [11, 22], 256, heads);
        Assert.Equal("head-b", decision.HeadId);
        Assert.Equal(2, decision.MatchedBlocks);
    }

    [Fact]
    public void Evicted_Slot_Forces_Suffix_Recompute_On_Least_Loaded_Head()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-a", free: 1));
        heads.Register(V2Fixtures.Head("head-b", free: 3));
        var compat = V2Fixtures.Template();
        dir.Record(compat, 11, "head-a", 0, 1);
        dir.Record(compat, 22, "head-a", 0, 2);
        dir.Record(compat, 33, "head-b", 0, 3);
        dir.EvictSlot("head-b", 0);
        heads.Heartbeat("head-a", 0, true); // head-a has no free slot any more

        var decision = Router(dir).Route(compat, [11, 22, 33], 384, heads);

        Assert.Equal("head-b", decision.HeadId);
        Assert.Equal(0, decision.MatchedBlocks);
        Assert.Equal(256, decision.RecomputeFromToken); // block 2 was tombstoned
        Assert.Equal("suffix_recompute", decision.Reason);
        Assert.True(decision.IsFallback);
    }

    [Fact]
    public void Cold_Route_Uses_Least_Loaded_Head_Without_KV()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-a", free: 1));
        heads.Register(V2Fixtures.Head("head-b", free: 4));

        var decision = Router(dir).Route(V2Fixtures.Template(), [11], 128, heads);
        Assert.Equal("head-b", decision.HeadId);
        Assert.Equal("cold_route", decision.Reason);
        Assert.Equal(0, decision.RecomputeFromToken);
    }

    [Fact]
    public void No_Healthy_Head_Throws_And_Engine_Mismatch_Excludes_Head()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        var router = Router(dir);
        Assert.Throws<InvalidOperationException>(() =>
            router.Route(V2Fixtures.Template("strata"), [1], 128, heads));

        heads.Register(V2Fixtures.Head("p100", engine: "llama-shim"));
        Assert.Throws<InvalidOperationException>(() =>
            router.Route(V2Fixtures.Template("strata"), [1], 128, heads));
    }

    [Fact]
    public void Heterogeneous_Engine_Versions_Match_Live_And_Tombstone_Independently()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(new V2HeadInfo("head-v1", "strata", "abi1", 2, true, "127.0.0.1", 9501));
        heads.Register(new V2HeadInfo("head-v2", "strata", "abi2", 4, true, "127.0.0.1", 9502));
        var template = V2Fixtures.Template("strata");
        var compatV1 = template.WithEngine("strata", "abi1");
        var compatV2 = template.WithEngine("strata", "abi2");

        // Only head-v2 has a live prefix for blocks [10, 20]
        dir.BindSlot(compatV2, [10, 20], "head-v2", 0, 100);
        dir.BindSlot(compatV1, [10], "head-v1", 0, 200);

        var liveDecision = Router(dir).Route(template, [10, 20, 30], 300, heads);
        Assert.Equal("head-v2", liveDecision.HeadId);
        Assert.Equal(compatV2, liveDecision.Compat);
        Assert.Equal(2, liveDecision.MatchedBlocks);
        Assert.Equal(256, liveDecision.RecomputeFromToken);
        Assert.Equal("prefix_hit", liveDecision.Reason);
        Assert.False(liveDecision.IsFallback);

        // Evict both slots; head-v1 has tombstone at block 2, head-v2 has tombstone at block 1
        dir.Clear();
        dir.Record(compatV1, 30, "head-v1", 0, 10);
        dir.Record(compatV2, 20, "head-v2", 0, 20);
        dir.EvictHead("head-v1");
        dir.EvictHead("head-v2");

        var tombstoneDecision = Router(dir).Route(template, [10, 20, 30], 300, heads);
        Assert.Equal("head-v2", tombstoneDecision.HeadId); // most free slots
        Assert.Equal(compatV2, tombstoneDecision.Compat);
        Assert.Equal(0, tombstoneDecision.MatchedBlocks);
        Assert.Equal(128, tombstoneDecision.RecomputeFromToken); // earliest tombstone is block 1
        Assert.Equal("suffix_recompute", tombstoneDecision.Reason);
        Assert.True(tombstoneDecision.IsFallback);

        // Replacing evicted slots via BindSlot clears tombstones -> cold_route
        dir.BindSlot(compatV1, [99], "head-v1", 0, 30);
        dir.BindSlot(compatV2, [99], "head-v2", 0, 30);
        Assert.Equal(0, dir.EvictedEntryCount);

        var coldDecision = Router(dir).Route(template, [10, 20, 30], 300, heads);
        Assert.Equal("cold_route", coldDecision.Reason);
        Assert.Equal(0, coldDecision.RecomputeFromToken);
    }

    [Fact]
    public void Equal_Prefix_And_Timestamp_Tie_Breaks_By_Ordinal_HeadId_And_Clamps_Recompute()
    {
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-b", free: 4));
        heads.Register(V2Fixtures.Head("head-a", free: 1));
        var compat = V2Fixtures.Template();

        dir.Record(compat, 11, "head-b", 0, 50);
        dir.Record(compat, 22, "head-b", 0, 50);
        dir.Record(compat, 11, "head-a", 0, 50);
        dir.Record(compat, 22, "head-a", 0, 50);

        // promptTokens (200) < MatchedBlocks * blockSize (2 * 128 = 256) -> clamped to 200
        var decision = Router(dir).Route(compat, [11, 22], 200, heads);
        Assert.Equal("head-a", decision.HeadId);
        Assert.Equal(2, decision.MatchedBlocks);
        Assert.Equal(200, decision.RecomputeFromToken);
        Assert.Equal("prefix_hit", decision.Reason);
    }
}
