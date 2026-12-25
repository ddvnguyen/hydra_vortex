using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Hydra.Core.V2;

/// <summary>Minimal execution contract between Main and a Hydra.Head.</summary>
public sealed record V2ExecRequest(
    string RequestId,
    string TraceId,
    V2HeadInfo Head,
    CompatTuple Compat,
    int[] PromptTokens,
    ulong[] BlockHashes,
    int RecomputeFromToken,
    int MaxTokens,
    float Temperature,
    float TopP);

public sealed record V2ExecResult(
    int SlotId,
    long KvBytesThroughMain,
    IAsyncEnumerable<byte[]>? Stream,
    string? Text);

/// <summary>
/// Test seam for the Main ↔ Head control plane. Implementations must never
/// send KV payloads — only token IDs, hashes and compat metadata.
/// </summary>
public interface IV2HeadControl
{
    Task<V2ExecResult> ExecuteAsync(V2ExecRequest request, CancellationToken ct);
    Task EvictSlotAsync(V2HeadInfo head, int slotId, CancellationToken ct);
}

/// <summary>
/// POC1-1 wire implementation. Uses the reserved V2 opcodes 0x53/0x56 with the
/// existing 0x4859 framing; connects over TCP or UDS depending on how the Head
/// registered. The EXEC payload is a small JSON envelope of token IDs/hashes;
/// no KV bytes traverse this path.
/// </summary>
public sealed class RpcV2HeadControl : IV2HeadControl
{
    private readonly ConcurrentDictionary<string, RpcClient> _clients = new(StringComparer.Ordinal);

    private RpcClient ClientFor(V2HeadInfo head) => _clients.GetOrAdd(head.Id, _ =>
    {
        // Prefer an explicit dial-back endpoint (UDS path or host:port) when the
        // registry recorded one; fall back to SocketPath/RpcPort, then to the
        // peer address captured at registration time.
        var ep = head.Endpoint;
        if (!string.IsNullOrWhiteSpace(ep))
        {
            if (ep.Contains('/') || !ep.Contains(':'))
                return new RpcClient(ep);
            var idx = ep.LastIndexOf(':');
            if (idx > 0 && int.TryParse(ep.Substring(idx + 1), out var port))
                return new RpcClient(ep.Substring(0, idx), port);
        }
        if (head.SocketPath is { Length: > 0 })
            return new RpcClient(head.SocketPath);
        return new RpcClient(head.Host ?? throw new InvalidOperationException($"Head {head.Id} has no endpoint"),
            head.RpcPort);
    });

    public async Task<V2ExecResult> ExecuteAsync(V2ExecRequest request, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new
        {
            compat = request.Compat.Key,
            tokens = request.PromptTokens,
            block_hashes = request.BlockHashes,
            recompute_from_token = request.RecomputeFromToken,
            max_tokens = request.MaxTokens,
            temperature = request.Temperature,
            top_p = request.TopP,
            kv_bytes_through_main = 0,
        });

        var response = await ClientFor(request.Head).RequestAsync(
            OpCode.ExecRequest, request.RequestId, payload, request.TraceId, ct);
        if (response.Status != (byte)StatusCode.Ok)
            throw new IOException($"V2 EXEC_REQUEST {request.RequestId} rejected: status={response.Status} meta={response.Meta}");

        using var json = response.Payload.Length == 0
            ? JsonDocument.Parse("{}")
            : JsonDocument.Parse(response.Payload);
        var root = json.RootElement;
        var slotId = root.TryGetProperty("slot_id", out var slot) ? slot.GetInt32() : 0;
        var text = root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        return new V2ExecResult(slotId, 0,
            text is null ? null : SingleChunk(Encoding.UTF8.GetBytes(text), ct), text);
    }

    public async Task EvictSlotAsync(V2HeadInfo head, int slotId, CancellationToken ct)
    {
        var payload = new byte[HydraV2Abi.SlotEvictSize];
        HydraV2Codec.WriteSlotEvict(payload, new SlotEvictPayload((ulong)slotId, 0, 1));
        await ClientFor(head).RequestAsync(OpCode.SlotEvict,
            slotId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            payload, string.Empty, ct);
    }

    private static async IAsyncEnumerable<byte[]> SingleChunk(byte[] chunk,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return chunk;
    }
}
