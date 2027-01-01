using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>One decoded step from an engine: the V2 token event plus its raw text bytes
/// (a token can hold part of a UTF-8 character).</summary>
public readonly record struct EngineToken(TokenEventPayload Event, ReadOnlyMemory<byte> Text);

/// <summary>What the engine decided when it accepted a request.</summary>
public readonly record struct EngineExecInfo(int SlotId, int CachedTokens, int EvictedSlot = -1);

/// <summary>
/// Engine adapter boundary for Hydra.Head workers.
/// Manages communication with the underlying inference engine (llama-shim, strata).
/// </summary>
public interface IEngineAdapter : IAsyncDisposable
{
    /// <summary>Start the engine adapter and connect to the inference engine.</summary>
    Task StartAsync(CancellationToken ct);

    /// <summary>
    /// Send an execution request to the engine and stream token events back.
    /// The prompt text is passed separately (it travels in the V2 trace field,
    /// not in the 28B ExecRequestPayload).
    /// </summary>
    IAsyncEnumerable<TokenEventPayload> ExecuteAsync(
        ExecRequestPayload request,
        string prompt,
        CancellationToken ct);

    /// <summary>Abort an in-flight request.</summary>
    Task AbortAsync(ulong requestId, byte reason, CancellationToken ct);

    /// <summary>Check if the engine is healthy and ready.</summary>
    bool IsHealthy { get; }

    /// <summary>Configured slot count reported by the engine (ENGINE_INFO), fallback 4.</summary>
    Task<int> GetSlotsAsync(CancellationToken ct) => Task.FromResult(4);

    /// <summary>Evict a cache slot in the underlying engine (best-effort; no-op for adapters without slot state).</summary>
    Task EvictSlotAsync(int slotId, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>The engine could not be reached, so the request never started and is
/// safe to run on another Head.</summary>
public sealed class EngineUnavailableException(string message, Exception? inner = null)
    : Exception(message, inner);

/// <summary>
/// Optional capability for adapters (llama-shim) that accept the raw V2 trace
/// bytes: UTF-8 prompt text OR little-endian int32 prompt token IDs when the
/// ExecRequestPayload DecodeMode bit 0 is set. This is the Main -> Head -> shim
/// token bridge: Main sends metadata/token IDs only, so no C# tokenizer drift.
/// Implemented in addition to, not instead of, IEngineAdapter so stdio adapters
/// (strata --serve) keep the simple text surface.
/// </summary>
public interface ITokenTraceAdapter : IEngineAdapter
{
    /// <summary>True when the engine answers right now.</summary>
    Task<bool> ProbeAsync(CancellationToken ct);

    IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
        ExecRequestPayload request,
        ReadOnlyMemory<byte> trace,
        CancellationToken ct,
        Func<EngineExecInfo, Task>? onAccepted = null);
}

// ── POC1-3 (HYDR-8) convenience surface ───────────────────────────────────────
// The V2 streaming interface above is what HydraHeadWorker uses. These records
// are the POC-facing view of one generation, used by the demo harness and the
// hermetic protocol tests (they carry the prefix-reuse signal that the packed
// TokenEventPayload has no field for).

public sealed record GenerationOptions
{
    public uint MaxTokens { get; init; } = 64;
    public float Temperature { get; init; } = 0f;   // 0 = greedy
    public float TopP { get; init; } = 1f;
    public ulong RequestId { get; init; } = 1;
}

public sealed record GenerationResult
{
    public required string Text { get; init; }
    public required IReadOnlyList<uint> TokenIds { get; init; }
    public uint TokensGenerated { get; init; }
    public long ElapsedMs { get; init; }
    /// <summary>Prefix tokens reused from a previous turn (strata RESUME n;
    /// llama-shim reports 0 until it exposes its cache).</summary>
    public uint ReusedPrefixTokens { get; init; }
}
