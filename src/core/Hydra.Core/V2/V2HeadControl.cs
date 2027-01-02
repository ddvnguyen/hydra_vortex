using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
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
    string? Text,
    int CachedTokens = 0,
    int EvictedSlot = -1);

/// <summary>The Head or its engine could not be reached. The request never started,
/// so it is safe to dispatch it to another Head.</summary>
public sealed class V2HeadUnavailableException(string message, Exception? inner = null)
    : IOException(message, inner);

/// <summary>
/// Test seam for the Main ↔ Head control plane. Implementations must never
/// send KV payloads — only token IDs, hashes and compat metadata.
/// </summary>
public interface IV2HeadControl
{
    Task<V2ExecResult> ExecuteAsync(V2ExecRequest request, CancellationToken ct);
    Task EvictSlotAsync(V2HeadInfo head, int slotId, CancellationToken ct);
    Task AbortAsync(V2HeadInfo head, string requestId, byte reason, CancellationToken ct) => Task.CompletedTask;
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

    private RpcClient ClientFor(V2HeadInfo head) => _clients.GetOrAdd($"{head.Id}|{head.Endpoint}", _ =>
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

    /// <summary>
    /// Starts one execution and returns once the Head has accepted it. Tokens
    /// are then pulled from <see cref="V2ExecResult.Stream"/>, one UTF-8 piece
    /// per token. Every execution owns its connection: executions on one Head
    /// run concurrently, and dropping the connection cancels the request.
    /// EXEC is not idempotent, so only <see cref="V2HeadUnavailableException"/>
    /// (nothing ran) may be dispatched again.
    /// </summary>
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

        Socket socket;
        try { socket = await ConnectAsync(request.Head, ct); }
        catch (SocketException ex)
        {
            throw new V2HeadUnavailableException($"V2 Head {request.Head.Id} is not reachable: {ex.Message}", ex);
        }
        var stream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            var key = Encoding.UTF8.GetBytes(request.RequestId);
            var trace = Encoding.UTF8.GetBytes(request.TraceId);
            var buf = new byte[Protocol.REQUEST_HEADER_SIZE + key.Length + trace.Length + payload.Length];
            Protocol.WriteRequest(buf, Protocol.CreateRequestHeader(
                OpCode.ExecRequest, (ushort)key.Length, (ulong)payload.Length, (ushort)trace.Length));
            key.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE);
            trace.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE + key.Length);
            payload.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE + key.Length + trace.Length);
            await stream.WriteAsync(buf, ct);

            var hdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
            await stream.ReadExactlyAsync(hdr, ct);
            var response = Protocol.ReadResponse(hdr);
            var metaBuf = new byte[response.MetaLen];
            await stream.ReadExactlyAsync(metaBuf, ct);
            if (response.Status == (byte)StatusCode.Busy)
                throw new V2HeadUnavailableException(
                    $"V2 Head {request.Head.Id} has no engine: {Encoding.UTF8.GetString(metaBuf)}");
            if (response.Status != (byte)StatusCode.Ok)
                throw new IOException($"V2 EXEC_REQUEST {request.RequestId} rejected by {request.Head.Id}: " +
                    $"status={response.Status} meta={Encoding.UTF8.GetString(metaBuf)}");

            using var meta = JsonDocument.Parse(metaBuf);
            var evicted = meta.RootElement.TryGetProperty("evicted_slot", out var es) && es.ValueKind == JsonValueKind.Number
                ? es.GetInt32() : -1;
            return new V2ExecResult(
                meta.RootElement.GetProperty("slot_id").GetInt32(), 0,
                ReadTokensAsync(stream, request.Head, request.RequestId, ct), null,
                meta.RootElement.GetProperty("cached_tokens").GetInt32(),
                evicted);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TrySendAbortBestEffortAsync(request.Head, request.RequestId, reason: 1);
            await stream.DisposeAsync();
            throw;
        }
        catch
        {
            await stream.DisposeAsync();
            throw;
        }
    }

    /// <summary>[u32 len][28B TokenEvent + UTF-8 text]*, then [u32 0]. A connection
    /// that closes before the zero frame is a failed generation, not a short one.</summary>
    private async IAsyncEnumerable<byte[]> ReadTokensAsync(
        NetworkStream stream, V2HeadInfo head, string requestId, [EnumeratorCancellation] CancellationToken ct)
    {
        var completed = false;
        try
        {
            var len = new byte[4];
            while (true)
            {
                await stream.ReadExactlyAsync(len, ct);
                var n = BinaryPrimitives.ReadUInt32LittleEndian(len);
                if (n == 0)
                {
                    completed = true;
                    yield break;
                }
                if (n < HydraV2Abi.TokenEventSize || n > 1 << 20)
                    throw new InvalidDataException($"bad token frame length {n}");
                var frame = new byte[n];
                await stream.ReadExactlyAsync(frame, ct);
                yield return frame[HydraV2Abi.TokenEventSize..];
            }
        }
        finally
        {
            if (!completed)
                await TrySendAbortBestEffortAsync(head, requestId, reason: 1);
            await stream.DisposeAsync();
        }
    }

    private async Task TrySendAbortBestEffortAsync(V2HeadInfo head, string requestId, byte reason)
    {
        try
        {
            using var abortCts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await AbortAsync(head, requestId, reason, abortCts.Token);
        }
        catch
        {
            // Best-effort: closing the exec stream below still signals EOF to the Head.
        }
    }

    public async Task AbortAsync(V2HeadInfo head, string requestId, byte reason, CancellationToken ct)
    {
        using var socket = await ConnectAsync(head, ct);
        await using var stream = new NetworkStream(socket, ownsSocket: false);
        var key = Encoding.UTF8.GetBytes(requestId);
        var payload = new byte[HydraV2Abi.AbortSize];
        HydraV2Codec.WriteAbort(payload, new AbortPayload(HydraV2Codec.StableRequestId(requestId), reason));
        var buf = new byte[Protocol.REQUEST_HEADER_SIZE + key.Length + payload.Length];
        Protocol.WriteRequest(buf, Protocol.CreateRequestHeader(
            OpCode.Abort, (ushort)key.Length, (ulong)payload.Length, 0));
        key.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE);
        payload.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE + key.Length);
        await stream.WriteAsync(buf, ct);
        var hdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
        await stream.ReadExactlyAsync(hdr, ct);
    }

    private static async Task<Socket> ConnectAsync(V2HeadInfo head, CancellationToken ct)
    {
        EndPoint ep;
        if (head.SocketPath is { Length: > 0 })
        {
            ep = new UnixDomainSocketEndPoint(head.SocketPath);
        }
        else if (!string.IsNullOrWhiteSpace(head.Host) && head.RpcPort > 0)
        {
            ep = new DnsEndPoint(head.Host, head.RpcPort);
        }
        else if (!string.IsNullOrWhiteSpace(head.Endpoint))
        {
            var raw = head.Endpoint;
            if (raw.Contains('/') || !raw.Contains(':'))
            {
                ep = new UnixDomainSocketEndPoint(raw);
            }
            else
            {
                var idx = raw.LastIndexOf(':');
                ep = idx > 0 && int.TryParse(raw[(idx + 1)..], out var port)
                    ? new DnsEndPoint(raw[..idx], port)
                    : throw new InvalidOperationException($"Head {head.Id} has invalid endpoint '{raw}'");
            }
        }
        else
        {
            throw new InvalidOperationException($"Head {head.Id} has no endpoint");
        }
        var socket = ep is UnixDomainSocketEndPoint
            ? new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
            : new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try { await socket.ConnectAsync(ep, ct); return socket; }
        catch { socket.Dispose(); throw; }
    }

    public async Task EvictSlotAsync(V2HeadInfo head, int slotId, CancellationToken ct)
    {
        var payload = new byte[HydraV2Abi.SlotEvictSize];
        HydraV2Codec.WriteSlotEvict(payload, new SlotEvictPayload((ulong)slotId, 0, 1));
        await ClientFor(head).RequestAsync(OpCode.SlotEvict,
            slotId.ToString(System.Globalization.CultureInfo.InvariantCulture),
            payload, string.Empty, ct);
    }
}
