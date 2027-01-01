using Hydra.Core.V2;
using Xunit;

namespace Tests.Core.V2;

public sealed class V2MultiEngineRoutingTests
{
    [Fact]
    public void V2HeadInfo_StoresEngine()
    {
        var h = new V2HeadInfo("h1", "basalt", "0.11.0", 2, true, "127.0.0.1", 9501);
        Assert.Equal("basalt", h.Engine);
    }
}