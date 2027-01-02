using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;

namespace Hydra.Shared.V2;

// ─────────────────────────────────────────────────────────────────────────────
// Hydra V2 wire structs (HYDR-5 / POC1-1).
//
// These are the cross-language payload layouts shared with the C++ engine
// adapters via engines/common/hydra_ipc.h. Every struct is:
//   - packed (Pack = 1, no padding) — mirrors #pragma pack(push, 1) in C++;
//   - little-endian on the wire (x86-64 native, matching BinaryPrimitives LE);
//   - fixed-size: all variable-length data travels in the framing layer
//     (RequestHeader.KeyLen/PayloadLen/TraceLen), never inside these structs.
//
// Sizes (authoritative, mirrored by static assertions in hydra_ipc.h):
//   HeadRegisterPayload    32   (u16 + u8 + u32 + u64*3, packed)
//   HeadHeartbeatPayload   34   (u16 + u32*2 + u64*3, packed)
//   PrefixDeltaPayload     28   (u16 + u8*2 + u64*2 + u32, packed)
//   ExecRequestPayload     28   (u32 + u8*2 + u64 + u32 + f32*2, packed)
//   TokenEventPayload      28   (u64 + u32 + u64 + f32, packed)
//   AbortPayload            9   (u64 + u8, packed)
//   SlotEvictPayload       17   (u64*2 + u8, packed)
//
// The conformance test in Tests.Shared/EngineAbiTests.cs compiles hydra_ipc.h
// with the host C++ compiler and asserts these sizes/offsets match exactly.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>Version tag for the packed structs. Bump when a layout changes
/// incompatibly; both sides must match or the conformance test fails.</summary>
public static class HydraV2Abi
{
    public const ushort AbiVersion = 2;
    public const int  HeadRegisterSize   = 32;
    public const int  HeadHeartbeatSize  = 34;
    public const int  PrefixDeltaSize    = 28;
    public const int  ExecRequestSize    = 28;
    public const int  TokenEventSize     = 28;
    public const int  AbortSize          = 9;
    public const int  SlotEvictSize      = 17;
}

/// <summary>HEAD_REGISTER (0x50): a Hydra.Head announces itself to Hydra.Core.
/// Key = UTF-8 node id; TraceLen = 0. Response meta carries the slot budget.
/// Endpoint (UDS path and/or host:port) is variable-length and travels in the
/// framing payload AFTER the fixed 32-byte struct (see HydraV2Codec); it is
/// NOT part of the fixed packed layout, so the cross-language struct size
/// stays 32 bytes. Null/empty means "no dial-back endpoint" (legacy).</summary>
public readonly record struct HeadRegisterPayload(
    ushort AbiVersion,  // 0
    byte Flags,  // 2
    uint GpuCount,  // 3
    ulong TotalVramBytes,  // 8
    ulong MaxConcurrent,  // 16
    ulong BootId,  // 24
    string? Endpoint = null  // variable-length, trailing in the payload
); // 32 bytes fixed + optional endpoint

/// <summary>HEAD_HEARTBEAT (0x51): periodic liveness + slot pressure report.
/// Key = node id. Response status only.</summary>
[StructLayout(LayoutKind.Explicit, Size = 34)]
public readonly record struct HeadHeartbeatPayload(
    [field: FieldOffset(0)] ushort AbiVersion,  // 0
    [field: FieldOffset(2)] uint ActiveSlots,  // 2
    [field: FieldOffset(6)] uint FreeSlots,  // 6
    [field: FieldOffset(10)] ulong UptimeMs,  // 10
    [field: FieldOffset(18)] ulong LastEvictTsMs,  // 18
    [field: FieldOffset(26)] ulong QueueDepth  // 26
); // 34 bytes

/// <summary>PREFIX_DELTA (0x52): notify the coordinator of a prefix-tree change.
/// Key = node id; TraceLen = 0. Response status only.</summary>
[StructLayout(LayoutKind.Explicit, Size = 28)]
public readonly record struct PrefixDeltaPayload(
    [field: FieldOffset(0)] ushort AbiVersion,  // 0
    [field: FieldOffset(2)] byte Op,  // 2
    [field: FieldOffset(3)] byte Kind,  // 3
    [field: FieldOffset(8)] ulong BlockHash,  // 8
    [field: FieldOffset(16)] ulong TokenStart,  // 16
    [field: FieldOffset(24)] uint TokenCount  // 24
); // 28 bytes

/// <summary>EXEC_REQUEST (0x53): coordinator asks a head/engine to run a
/// generation. Key = request id; TraceLen = trace id. Response meta = JSON
/// {"token_event_fd":…} when streaming, or the final status in meta.</summary>
[StructLayout(LayoutKind.Explicit, Size = 28)]
public readonly record struct ExecRequestPayload(
    [field: FieldOffset(0)] uint AbiVersion,  // 0
    [field: FieldOffset(4)] byte DecodeMode,  // 4
    [field: FieldOffset(5)] byte Quant,  // 5
    [field: FieldOffset(8)] ulong PromptHash,  // 8
    [field: FieldOffset(16)] uint MaxTokens,  // 16
    [field: FieldOffset(20)] float Temperature,  // 20
    [field: FieldOffset(24)] float TopP  // 24
); // 28 bytes

/// <summary>TOKEN_EVENT (0x54): engine streams one decode step back to the head.
/// Key = request id; TraceLen = 0. Response status only (fire-and-forget).</summary>
[StructLayout(LayoutKind.Explicit, Size = 28)]
public readonly record struct TokenEventPayload(
    [field: FieldOffset(0)] ulong RequestId,  // 0
    [field: FieldOffset(8)] uint TokenCount,  // 8
    [field: FieldOffset(16)] ulong NPast,  // 16
    [field: FieldOffset(24)] float Logprob  // 24
); // 28 bytes

/// <summary>ABORT (0x55): cancel an in-flight request. Key = request id;
/// TraceLen = 0. Response status only.</summary>
[StructLayout(LayoutKind.Explicit, Size = 9)]
public readonly record struct AbortPayload(
    [field: FieldOffset(0)] ulong RequestId,  // 0
    [field: FieldOffset(8)] byte Reason  // 8
); // 9 bytes

/// <summary>SLOT_EVICT (0x56): coordinator evicts a cache slot. Key = slot id.
/// Response status only.</summary>
[StructLayout(LayoutKind.Explicit, Size = 17)]
public readonly record struct SlotEvictPayload(
    [field: FieldOffset(0)] ulong SlotId,  // 0
    [field: FieldOffset(8)] ulong RequestId,  // 8
    [field: FieldOffset(16)] byte Reason  // 16
); // 17 bytes

/// <summary>Serialize/deserialize helpers for the V2 payloads. Read validates
/// the exact byte length (throws InvalidDataException on mismatch — treated as
/// a framing error by the RPC layer, which drops the connection).</summary>
public static class HydraV2Codec
{
    public static void WriteHeadRegister(Span<byte> buf, HeadRegisterPayload p)
    {
        // Fixed 32-byte part + optional trailing endpoint UTF-8 bytes.
        if (buf.Length < HydraV2Abi.HeadRegisterSize)
            throw new InvalidDataException(
                $"{nameof(HeadRegisterPayload)} payload length {buf.Length} < fixed {HydraV2Abi.HeadRegisterSize}");
        BinaryPrimitives.WriteUInt16LittleEndian(buf, p.AbiVersion);
        buf[2] = p.Flags;
        BinaryPrimitives.WriteUInt32LittleEndian(buf[3..], p.GpuCount);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], p.TotalVramBytes);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[16..], p.MaxConcurrent);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[24..], p.BootId);
        // Variable-length endpoint travels in the framing payload after the
        // fixed struct (PayloadLen covers both parts).
        var ep = p.Endpoint;
        if (!string.IsNullOrEmpty(ep))
        {
            var epBytes = Encoding.UTF8.GetBytes(ep!);
            if (buf.Length < HydraV2Abi.HeadRegisterSize + epBytes.Length)
                throw new InvalidDataException(
                    $"{nameof(HeadRegisterPayload)} buffer too small for endpoint ({buf.Length} < {HydraV2Abi.HeadRegisterSize + epBytes.Length})");
            epBytes.CopyTo(buf[HydraV2Abi.HeadRegisterSize..]);
        }
    }

    public static HeadRegisterPayload ReadHeadRegister(ReadOnlySpan<byte> buf)
    {
        if (buf.Length < HydraV2Abi.HeadRegisterSize)
            throw new InvalidDataException(
                $"{nameof(HeadRegisterPayload)} payload length {buf.Length} < fixed {HydraV2Abi.HeadRegisterSize}");
        string? endpoint = null;
        if (buf.Length > HydraV2Abi.HeadRegisterSize)
            endpoint = Encoding.UTF8.GetString(buf[HydraV2Abi.HeadRegisterSize..]);
        return new HeadRegisterPayload(
            BinaryPrimitives.ReadUInt16LittleEndian(buf),
            buf[2],
            BinaryPrimitives.ReadUInt32LittleEndian(buf[3..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[16..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[24..]),
            endpoint);
    }

    public static void WriteHeadHeartbeat(Span<byte> buf, HeadHeartbeatPayload p)
    {
        EnsureSize(buf, HydraV2Abi.HeadHeartbeatSize, nameof(HeadHeartbeatPayload));
        BinaryPrimitives.WriteUInt16LittleEndian(buf, p.AbiVersion);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[2..], p.ActiveSlots);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[6..], p.FreeSlots);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[10..], p.UptimeMs);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[18..], p.LastEvictTsMs);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[26..], p.QueueDepth);
    }

    public static HeadHeartbeatPayload ReadHeadHeartbeat(ReadOnlySpan<byte> buf)
    {
        EnsureSize(buf, HydraV2Abi.HeadHeartbeatSize, nameof(HeadHeartbeatPayload));
        return new HeadHeartbeatPayload(
            BinaryPrimitives.ReadUInt16LittleEndian(buf),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[2..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[6..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[10..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[18..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[26..]));
    }

    public static void WritePrefixDelta(Span<byte> buf, PrefixDeltaPayload p)
    {
        EnsureSize(buf, HydraV2Abi.PrefixDeltaSize, nameof(PrefixDeltaPayload));
        BinaryPrimitives.WriteUInt16LittleEndian(buf, p.AbiVersion);
        buf[2] = p.Op;
        buf[3] = p.Kind;
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], p.BlockHash);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[16..], p.TokenStart);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[24..], p.TokenCount);
    }

    public static PrefixDeltaPayload ReadPrefixDelta(ReadOnlySpan<byte> buf)
    {
        EnsureSize(buf, HydraV2Abi.PrefixDeltaSize, nameof(PrefixDeltaPayload));
        return new PrefixDeltaPayload(
            BinaryPrimitives.ReadUInt16LittleEndian(buf),
            buf[2],
            buf[3],
            BinaryPrimitives.ReadUInt64LittleEndian(buf[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[16..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[24..]));
    }

    public static void WriteExecRequest(Span<byte> buf, ExecRequestPayload p)
    {
        EnsureSize(buf, HydraV2Abi.ExecRequestSize, nameof(ExecRequestPayload));
        BinaryPrimitives.WriteUInt32LittleEndian(buf, p.AbiVersion);
        buf[4] = p.DecodeMode;
        buf[5] = p.Quant;
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], p.PromptHash);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[16..], p.MaxTokens);
        BinaryPrimitives.WriteSingleLittleEndian(buf[20..], p.Temperature);
        BinaryPrimitives.WriteSingleLittleEndian(buf[24..], p.TopP);
    }

    public static ExecRequestPayload ReadExecRequest(ReadOnlySpan<byte> buf)
    {
        EnsureSize(buf, HydraV2Abi.ExecRequestSize, nameof(ExecRequestPayload));
        return new ExecRequestPayload(
            BinaryPrimitives.ReadUInt32LittleEndian(buf),
            buf[4],
            buf[5],
            BinaryPrimitives.ReadUInt64LittleEndian(buf[8..]),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[16..]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[20..]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[24..]));
    }

    public static void WriteTokenEvent(Span<byte> buf, TokenEventPayload p)
    {
        EnsureSize(buf, HydraV2Abi.TokenEventSize, nameof(TokenEventPayload));
        BinaryPrimitives.WriteUInt64LittleEndian(buf, p.RequestId);
        BinaryPrimitives.WriteUInt32LittleEndian(buf[8..], p.TokenCount);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[16..], p.NPast);
        BinaryPrimitives.WriteSingleLittleEndian(buf[24..], p.Logprob);
    }

    public static TokenEventPayload ReadTokenEvent(ReadOnlySpan<byte> buf)
    {
        EnsureSize(buf, HydraV2Abi.TokenEventSize, nameof(TokenEventPayload));
        return new TokenEventPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(buf),
            BinaryPrimitives.ReadUInt32LittleEndian(buf[8..]),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[16..]),
            BinaryPrimitives.ReadSingleLittleEndian(buf[24..]));
    }

    public static void WriteAbort(Span<byte> buf, AbortPayload p)
    {
        EnsureSize(buf, HydraV2Abi.AbortSize, nameof(AbortPayload));
        BinaryPrimitives.WriteUInt64LittleEndian(buf, p.RequestId);
        buf[8] = p.Reason;
    }

    public static AbortPayload ReadAbort(ReadOnlySpan<byte> buf)
    {
        EnsureSize(buf, HydraV2Abi.AbortSize, nameof(AbortPayload));
        return new AbortPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(buf),
            buf[8]);
    }

    public static void WriteSlotEvict(Span<byte> buf, SlotEvictPayload p)
    {
        EnsureSize(buf, HydraV2Abi.SlotEvictSize, nameof(SlotEvictPayload));
        BinaryPrimitives.WriteUInt64LittleEndian(buf, p.SlotId);
        BinaryPrimitives.WriteUInt64LittleEndian(buf[8..], p.RequestId);
        buf[16] = p.Reason;
    }

    public static SlotEvictPayload ReadSlotEvict(ReadOnlySpan<byte> buf)
    {
        EnsureSize(buf, HydraV2Abi.SlotEvictSize, nameof(SlotEvictPayload));
        return new SlotEvictPayload(
            BinaryPrimitives.ReadUInt64LittleEndian(buf),
            BinaryPrimitives.ReadUInt64LittleEndian(buf[8..]),
            buf[16]);
    }

    /// <summary>Parse a request-id key (used by EXEC_REQUEST / TOKEN_EVENT /
    /// ABORT, whose keys are numeric request ids) into a u64. Throws on
    /// non-numeric or out-of-range keys.</summary>
    public static ulong ParseRequestId(string key)
    {
        if (string.IsNullOrEmpty(key) ||
            !ulong.TryParse(key, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var id))
            throw new InvalidDataException($"V2 payload key '{key}' is not a valid request id");
        return id;
    }

    /// <summary>Numeric V2 request IDs pass through; string IDs (such as Main's
    /// trace GUIDs) get a deterministic FNV-1a 64-bit hash so Core and Head agree
    /// on the u64 request id across EXEC_REQUEST and ABORT.</summary>
    public static ulong StableRequestId(string key)
    {
        if (!string.IsNullOrEmpty(key) &&
            ulong.TryParse(key, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed))
            return parsed;

        ulong hash = 14695981039346656037UL;
        foreach (byte b in Encoding.UTF8.GetBytes(key ?? string.Empty))
        {
            hash ^= b;
            hash *= 1099511628211UL;
        }
        return hash == 0 ? 1 : hash;
    }

    private static void EnsureSize(ReadOnlySpan<byte> buf, int expected, string name)
    {
        if (buf.Length != expected)
            throw new InvalidDataException(
                $"{name} payload length {buf.Length} != expected {expected}");
    }
}