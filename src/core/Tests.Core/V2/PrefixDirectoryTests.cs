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

    [Fact]
    public void BindSlot_Replaces_Only_That_Slots_Blocks()
    {
        var dir = new PrefixDirectory();
        var compat = V2Fixtures.Template();
        dir.BindSlot(compat, [1, 2, 3], "head-a", 0, 1);
        dir.BindSlot(compat, [1, 2], "head-a", 1, 2);
        dir.BindSlot(compat, [1, 9], "head-a", 0, 3);

        Assert.Equal([0, 1], dir.Lookup(compat, 1).Select(e => e.SlotId).Order());
        Assert.Equal(1, Assert.Single(dir.Lookup(compat, 2)).SlotId);
        Assert.Empty(dir.Lookup(compat, 3));
        Assert.Equal(0, Assert.Single(dir.Lookup(compat, 9)).SlotId);
        Assert.Equal(4, dir.EntryCount);
    }

    [Fact]
    public void EvictedEntryCount_Tracks_Evict_Overwrite_Trim_BindSlot_And_Clear()
    {
        var dir = new PrefixDirectory(maxEntriesPerBlock: 2);
        var compat = V2Fixtures.Template();

        dir.Record(compat, 1, "head-a", 0, 10);
        dir.Record(compat, 1, "head-b", 0, 20);
        dir.Record(compat, 2, "head-a", 0, 30);
        Assert.Equal(0, dir.EvictedEntryCount);

        // Evict head-a slot 0 (blocks 1 and 2)
        Assert.Equal(2, dir.EvictSlot("head-a", 0));
        Assert.Equal(2, dir.EvictedEntryCount);
        // Re-evicting the same slot is a no-op
        Assert.Equal(0, dir.EvictSlot("head-a", 0));
        Assert.Equal(2, dir.EvictedEntryCount);

        // Trimming evicted oldest entry (head-a, block 1, ts=10) via _maxEntriesPerBlock decrements count
        dir.Record(compat, 1, "head-c", 0, 40);
        Assert.Equal(1, dir.EvictedEntryCount);
        Assert.DoesNotContain(dir.Lookup(compat, 1), e => e.HeadId == "head-a");

        // Overwriting evicted entry (head-a, block 2) via direct Record decrements count to 0
        dir.Record(compat, 2, "head-a", 0, 50);
        Assert.Equal(0, dir.EvictedEntryCount);

        // BindSlot replacing an evicted slot decrements count back to 0
        dir.BindSlot(compat, [10, 11], "head-b", 1, 60);
        Assert.Equal(2, dir.EvictSlot("head-b", 1));
        Assert.Equal(2, dir.EvictedEntryCount);
        dir.BindSlot(compat, [12], "head-b", 1, 70);
        Assert.Equal(0, dir.EvictedEntryCount);

        // EvictHead + Clear resets EvictedEntryCount to 0 (head-b has slot 0 block 1 and slot 1 block 12)
        Assert.Equal(2, dir.EvictHead("head-b"));
        Assert.Equal(2, dir.EvictedEntryCount);
        dir.Clear();
        Assert.Equal(0, dir.EvictedEntryCount);
        Assert.Equal(0, dir.EntryCount);
    }

    [Fact]
    public void EvictSlot_And_EvictHead_Work_Across_Multiple_Slots_And_Compats_After_Direct_Record()
    {
        var dir = new PrefixDirectory();
        var abi1 = CompatTuple.Create("strata", "abi1", "Qwen3.5-9B-Q4_K_M.gguf", "Q4_K_M");
        var abi2 = CompatTuple.Create("strata", "abi2", "Qwen3.5-9B-Q4_K_M.gguf", "Q4_K_M");

        dir.Record(abi1, 100, "head-a", 0, 1);
        dir.Record(abi2, 100, "head-a", 0, 2);
        dir.Record(abi1, 200, "head-a", 1, 3);
        dir.Record(abi1, 100, "head-b", 0, 4);

        Assert.Equal(2, dir.EvictSlot("head-a", 0));
        Assert.Equal(2, dir.EvictedEntryCount);
        Assert.True(dir.Lookup(abi1, 100).Single(e => e.HeadId == "head-a").Evicted);
        Assert.True(dir.Lookup(abi2, 100).Single(e => e.HeadId == "head-a").Evicted);
        Assert.False(dir.Lookup(abi1, 200).Single(e => e.HeadId == "head-a").Evicted);
        Assert.False(dir.Lookup(abi1, 100).Single(e => e.HeadId == "head-b").Evicted);

        // EvictHead only marks remaining live slot 1 on head-a
        Assert.Equal(1, dir.EvictHead("head-a"));
        Assert.Equal(3, dir.EvictedEntryCount);
        Assert.True(dir.Lookup(abi1, 200).Single(e => e.HeadId == "head-a").Evicted);
        Assert.False(dir.Lookup(abi1, 100).Single(e => e.HeadId == "head-b").Evicted);
    }
}
