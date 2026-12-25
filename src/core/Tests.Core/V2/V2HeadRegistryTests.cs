using Hydra.Core.V2;

namespace Tests.Core.V2;

public sealed class V2HeadRegistryTests
{
    private static int Free(V2HeadRegistry heads) => Assert.Single(heads.Snapshot()).FreeSlots;

    [Fact]
    public void Dispatch_Takes_A_Slot_Until_Its_Lease_Is_Disposed()
    {
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-a", free: 2));

        var first = heads.BeginDispatch("head-a");
        Assert.Equal(1, Free(heads));
        Assert.False(heads.AnyBusy("strata"));

        var second = heads.BeginDispatch("head-a");
        Assert.Equal(0, Free(heads));
        Assert.True(heads.AnyBusy("strata"));
        Assert.False(heads.AnyBusy("llama-shim"));

        first.Dispose();
        first.Dispose(); // a second dispose must not free a second slot
        Assert.Equal(1, Free(heads));
        second.Dispose();
        Assert.Equal(2, Free(heads));
    }

    [Fact]
    public void Heartbeat_And_ReRegister_Keep_In_Flight_Work_Counted()
    {
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-a", free: 4));
        using var lease = heads.BeginDispatch("head-a");

        heads.Heartbeat("head-a", freeSlots: 3, healthy: true); // the Head counts the same request
        Assert.Equal(3, Free(heads));

        heads.Register(V2Fixtures.Head("head-a", free: 4));
        Assert.Equal(3, Free(heads));
    }

    [Fact]
    public void Dispatch_To_An_Unknown_Head_Throws() =>
        Assert.Throws<InvalidOperationException>(() => new V2HeadRegistry().BeginDispatch("nope"));
}
