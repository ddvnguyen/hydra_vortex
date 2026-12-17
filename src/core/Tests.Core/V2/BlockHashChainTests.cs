using Hydra.Core.V2;

namespace Tests.Core.V2;

public sealed class BlockHashChainTests
{
    [Fact]
    public void Identical_Tokens_And_Seed_Are_Deterministic()
    {
        var tokens = V2Fixtures.Tokens(300);
        var a = BlockHashChain.Compute(tokens, "weights|Q4_K_M|128");
        var b = BlockHashChain.Compute(tokens, "weights|Q4_K_M|128");
        Assert.Equal(a, b);
        Assert.Equal(3, a.Length); // 300 tokens => 2 full + 1 partial block
    }

    [Fact]
    public void Different_Seed_Changes_Every_Block()
    {
        var tokens = V2Fixtures.Tokens(256);
        var a = BlockHashChain.Compute(tokens, "weights|Q4_K_M|128");
        var b = BlockHashChain.Compute(tokens, "other|Q4_K_M|128");
        Assert.Equal(2, a.Length);
        Assert.DoesNotContain(a[0], b);
    }

    [Fact]
    public void Chain_Propagation_Changes_All_Subsequent_Blocks()
    {
        var tokens = V2Fixtures.Tokens(384);
        var changed = tokens.ToArray();
        changed[5] += 1; // edit inside block 0
        var a = BlockHashChain.Compute(tokens, "seed");
        var b = BlockHashChain.Compute(changed, "seed");
        Assert.Equal(3, a.Length);
        Assert.NotEqual(a[0], b[0]);
        Assert.NotEqual(a[1], b[1]);
        Assert.NotEqual(a[2], b[2]);
    }

    [Fact]
    public void Partial_Block_Is_Hashed_And_Empty_Input_Has_No_Blocks()
    {
        var seed = V2Fixtures.Template().HashSeed;
        Assert.Single(BlockHashChain.Compute(V2Fixtures.Tokens(7), seed));
        Assert.Empty(BlockHashChain.Compute(Array.Empty<int>(), seed));
    }
}
