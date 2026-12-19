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
}
