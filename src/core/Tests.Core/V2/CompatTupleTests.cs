using Hydra.Core.Models;
using Hydra.Core.V2;

namespace Tests.Core.V2;

public sealed class CompatTupleTests
{
    [Fact]
    public void Create_Builds_Canonical_Ordinal_Key()
    {
        var tuple = CompatTuple.Create("strata", "abi1", "Qwen3.5-9B-Q4_K_M.gguf", "Q4_K_M");
        Assert.Equal("strata|abi1|Qwen3.5-9B-Q4_K_M.gguf|Q4_K_M|128", tuple.Key);
        Assert.Equal(128, tuple.BlockSize);
    }

    [Theory]
    [InlineData("", "abi1", "w", "q", 128)]
    [InlineData("strata", "", "w", "q", 128)]
    [InlineData("strata", "abi1", "", "q", 128)]
    [InlineData("strata", "abi1", "w", "", 128)]
    [InlineData("strata", "abi1", "w", "q", 0)]
    public void Create_Rejects_Incompatible_Or_Empty_Fields(string e, string v, string w, string q, int block)
    {
        Assert.ThrowsAny<ArgumentException>(() => CompatTuple.Create(e, v, w, q, block));
    }

    [Fact]
    public void ModelIdentity_And_GpuSpec_Extend_Into_Strict_Tuple()
    {
        var identity = new ModelIdentity
        {
            Tokenizer = "qwen3.5",
            ModelName = "Qwen3.5-9B-Q4_K_M.gguf",
            ModelQuant = "Q4_K_M",
        };
        var gpu = new GpuSpec { CudaArch = "sm_86", VramMb = 12288 };

        var fromIdentity = identity.ToCompatTuple("strata", "abi1");
        var fromGpu = gpu.ToCompatTuple(identity, "strata", "abi1");

        Assert.Equal("Qwen3.5-9B-Q4_K_M.gguf", fromIdentity.WeightsId);
        Assert.Equal("strata|abi1@sm_86|Qwen3.5-9B-Q4_K_M.gguf|Q4_K_M|128", fromGpu.Key);
        Assert.NotEqual(fromIdentity, fromGpu); // arch is part of strict compatibility
    }

    [Fact]
    public void WithEngine_Rebinds_Engine_Without_Losing_Weights()
    {
        var tuple = V2Fixtures.Template("llama-shim");
        var rebound = tuple.WithEngine("strata", "abi2");
        Assert.Equal("strata|abi2|Qwen3.5-9B-Q4_K_M.gguf|Q4_K_M|128", rebound.Key);
        Assert.Equal(tuple.HashSeed, rebound.HashSeed); // same prompt hashes across engines
    }

    [Fact]
    public void Key_And_HashSeed_Are_Cached_References()
    {
        var tuple = CompatTuple.Create("strata", "abi1", "Qwen3.5-9B-Q4_K_M.gguf", "Q4_K_M");
        Assert.Same(tuple.Key, tuple.Key);
        Assert.Same(tuple.HashSeed, tuple.HashSeed);
    }

    [Fact]
    public void WithEngine_Returns_Same_Instance_When_Engine_And_Version_Match_Ordinally()
    {
        var tuple = V2Fixtures.Template("llama-shim");
        Assert.Same(tuple, tuple.WithEngine("llama-shim", "abi1"));

        var differentCase = tuple.WithEngine("LLAMA-SHIM", "abi1");
        Assert.NotSame(tuple, differentCase);
        Assert.Equal("LLAMA-SHIM", differentCase.Engine);

        var differentVersion = tuple.WithEngine("llama-shim", "abi2");
        Assert.NotSame(tuple, differentVersion);
        Assert.Equal("abi2", differentVersion.Version);
    }
}
