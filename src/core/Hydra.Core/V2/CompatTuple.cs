using Hydra.Core.Models;

namespace Hydra.Core.V2;

/// <summary>
/// Hydra V2 strict cache-compatibility tuple: (engine, version, weights_id,
/// kv_quant, block_size). A cached KV block may only be reused when every one
/// of these fields matches exactly — a quant/template/engine mismatch is a
/// hard miss, not a soft hint. This is the V2 replacement for the V1
/// <see cref="ModelIdentity"/> + <see cref="GpuSpec"/> loose guard.
/// </summary>
public sealed record CompatTuple
{
    private CompatTuple(string engine, string version, string weightsId, string kvQuant, int blockSize)
    {
        Engine = engine;
        Version = version;
        WeightsId = weightsId;
        KvQuant = kvQuant;
        BlockSize = blockSize;
        var blockSizeText = blockSize.ToString(System.Globalization.CultureInfo.InvariantCulture);
        HashSeed = string.Concat(weightsId, "|", kvQuant, "|", blockSizeText);
        Key = string.Concat(engine, "|", version, "|", HashSeed);
    }

    public string Engine { get; }
    public string Version { get; }
    public string WeightsId { get; }
    public string KvQuant { get; }
    public int BlockSize { get; }

    /// <summary>Canonical directory key. Ordinal, stable across processes.</summary>
    public string Key { get; }

    /// <summary>
    /// Seed for block hashing. Deliberately excludes engine/version: identical
    /// prompt tokens must hash identically on llama-shim (P100) and Strata
    /// (3060) so their prefix directories can be compared, while the directory
    /// key still separates engine-specific KV state.
    /// </summary>
    public string HashSeed { get; }

    public static CompatTuple Create(
        string engine, string version, string weightsId, string kvQuant,
        int blockSize = BlockHashChain.TokensPerBlock)
    {
        if (string.IsNullOrWhiteSpace(engine)) throw new ArgumentException("engine is required", nameof(engine));
        if (string.IsNullOrWhiteSpace(version)) throw new ArgumentException("version is required", nameof(version));
        if (string.IsNullOrWhiteSpace(weightsId)) throw new ArgumentException("weightsId is required", nameof(weightsId));
        if (string.IsNullOrWhiteSpace(kvQuant)) throw new ArgumentException("kvQuant is required", nameof(kvQuant));
        if (blockSize <= 0) throw new ArgumentOutOfRangeException(nameof(blockSize), "blockSize must be positive");
        return new CompatTuple(engine.Trim(), version.Trim(), weightsId.Trim(), kvQuant.Trim(), blockSize);
    }

    /// <summary>Rebind a template tuple to a concrete Head's engine/version.</summary>
    public CompatTuple WithEngine(string engine, string version)
    {
        if (string.Equals(Engine, engine, StringComparison.Ordinal)
            && string.Equals(Version, version, StringComparison.Ordinal))
        {
            return this;
        }

        return Create(engine, version, WeightsId, KvQuant, BlockSize);
    }
}

/// <summary>Bridge from the V1 identity models to the strict V2 tuple.</summary>
public static class CompatTupleExtensions
{
    public static CompatTuple ToCompatTuple(
        this ModelIdentity identity, string engine, string version,
        int blockSize = BlockHashChain.TokensPerBlock) =>
        CompatTuple.Create(engine, version, identity.ModelName, identity.ModelQuant, blockSize);

    /// <summary>
    /// GpuSpec carries the physical arch; fold it into the version component so
    /// sm_60 / sm_86 / sm_120 KV states can never be confused for one another.
    /// </summary>
    public static CompatTuple ToCompatTuple(
        this GpuSpec gpu, ModelIdentity identity, string engine, string version,
        int blockSize = BlockHashChain.TokensPerBlock) =>
        CompatTuple.Create(engine,
            string.IsNullOrWhiteSpace(gpu.CudaArch) ? version : version + "@" + gpu.CudaArch.Trim(),
            identity.ModelName, identity.ModelQuant, blockSize);
}
