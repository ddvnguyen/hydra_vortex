using Hydra.Core.V2;

namespace Tests.Core.V2;

public sealed class PrefixDirectoryTests
{
    [Fact]
    public void Directory_Stores_Metadata_Only()
    {
        var dir = new PrefixDirectory();
        var compat = V2Fixtures.Template();
        dir.Record(compat, 42, "head-a", 3, 1000);

        Assert.Equal(0, dir.KvPayloadBytes);
        Assert.Equal(1, dir.EntryCount);
        var entry = Assert.Single(dir.Lookup(compat, 42));
        Assert.Equal("head-a", entry.HeadId);
        Assert.Equal(3, entry.SlotId);
        Assert.Equal(1000, entry.TimestampMs);
        Assert.False(entry.Evicted);
    }

    [Fact]
    public void Lookup_Is_Keyed_By_Compat_And_Hash_And_Bounded()
    {
        var dir = new PrefixDirectory(maxEntriesPerBlock: 2);
        var a = V2Fixtures.Template("strata");
        var b = V2Fixtures.Template("llama-shim");
        dir.Record(a, 1, "head-a", 0, 10);
        dir.Record(a, 1, "head-b", 0, 20);
        dir.Record(a, 1, "head-c", 0, 30);
        dir.Record(b, 1, "head-a", 0, 40);

        Assert.Equal(2, dir.Lookup(a, 1).Count);
        Assert.DoesNotContain(dir.Lookup(a, 1), e => e.HeadId == "head-a"); // oldest evicted by cap
        Assert.Empty(dir.Lookup(a, 999));
        Assert.Single(dir.Lookup(b, 1));
    }

    [Fact]
    public void EvictSlot_And_EvictHead_Leave_Tombstones()
    {
        var dir = new PrefixDirectory();
        var compat = V2Fixtures.Template();
        dir.Record(compat, 1, "head-a", 0, 1);
        dir.Record(compat, 2, "head-a", 0, 2);
        dir.Record(compat, 3, "head-b", 0, 3);

        Assert.Equal(2, dir.EvictSlot("head-a", 0));
        Assert.All(dir.Lookup(compat, 1), e => Assert.True(e.Evicted));
        Assert.False(dir.Lookup(compat, 3)[0].Evicted);

        Assert.Equal(1, dir.EvictHead("head-b"));
        Assert.True(dir.Lookup(compat, 3)[0].Evicted);
    }
}
