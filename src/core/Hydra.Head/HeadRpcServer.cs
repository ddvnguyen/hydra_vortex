using System.Buffers.Binary;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>
/// RPC endpoint hosted by Hydra.Head for Hydra.Core's POC1-1 RpcV2HeadControl.
/// Accepts the same 0x4859 framing and V2 opcodes the coordinator emits:
///   EXEC_REQUEST (0x53) - JSON control envelope from Main (token IDs, hashes,
///     max_tokens, temperature/top_p). Bridged into the compact 28B binary
///     ExecRequestPayload + binary token-id trace that llama-shim expects.
///   SLOT_EVICT   (0x56) - 17B HydraV2SlotEvict payload, acknowledged locally.
///   ABORT        (0x55) - 9B HydraV2Abort payload, forwarded to the adapter.
/// No KV bytes traverse this path; only token metadata and token text.
/// </summary>
internal sealed class HeadRpcServer : RpcServer
{
    private readonly HydraHeadWorker _worker;

    public HeadRpcServer(HydraHeadWorker worker, string socketPath) : base(socketPath)
    {
        _worker = worker;
    }

    public HeadRpcServer(HydraHeadWorker worker, string host, int port) : base(host, port)
    {
        _worker = worker;
    }

    protected override async Task HandleAsync(
        OpCode op, string key, string traceId, long payloadLen,
        PipeReader reader, PipeWriter writer, TcpClient client, CancellationToken ct)
    {
        try
        {
            switch (op)
            {
                case OpCode.ExecRequest:
                    await HandleExecAsync(key, payloadLen, reader, writer, client, ct);
                    return;
                case OpCode.SlotEvict:
                {
                    var payload = await ReadPayloadAsync(reader, payloadLen, ct);
                    if (payload.Length != HydraV2Abi.SlotEvictSize)
                        throw new InvalidDataException($"SLOT_EVICT payload {payload.Length} != {HydraV2Abi.SlotEvictSize}");
                    var ev = HydraV2Codec.ReadSlotEvict(payload);
                    Console.WriteLine($"[HeadRpc] SLOT_EVICT slot={ev.SlotId} request={ev.RequestId} reason={ev.Reason}");
                    await _worker.EvictSlotViaAdapterAsync((int)ev.SlotId, ct);
                    await WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, 0, ct);
                    return;
                }
                case OpCode.Abort:
                {
                    var payload = await ReadPayloadAsync(reader, payloadLen, ct);
                    if (payload.Length != HydraV2Abi.AbortSize)
                        throw new InvalidDataException($"ABORT payload {payload.Length} != {HydraV2Abi.AbortSize}");
                    var abort = HydraV2Codec.ReadAbort(payload);
                    Console.WriteLine($"[HeadRpc] ABORT request={abort.RequestId} reason={abort.Reason}");
                    await _worker.AbortViaAdapterAsync(abort.RequestId, abort.Reason, ct);
                    await WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, 0, ct);
                    return;
                }
                default:
                    await WriteResponseHeaderAsync(writer, (byte)StatusCode.NotImplemented, 0, 0, ct);
                    return;
            }
        }
        catch (JsonException ex)
        {
            var meta = Encoding.UTF8.GetBytes($"invalid V2 exec envelope: {ex.Message}");
            await WriteResponseHeaderAsync(writer, (byte)StatusCode.BadRequest, (uint)meta.Length, 0, ct);
            await WriteMetaAsync(writer, Encoding.UTF8.GetString(meta), ct);
        }
        catch (InvalidDataException ex)
        {
            var meta = ex.Message;
            await WriteResponseHeaderAsync(writer, (byte)StatusCode.BadRequest, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
            await WriteMetaAsync(writer, meta, ct);
        }
    }

    private async Task HandleExecAsync(string key, long payloadLen, PipeReader reader, PipeWriter writer, TcpClient client, CancellationToken ct)
    {
        var payload = await ReadPayloadAsync(reader, payloadLen, ct);
        using var json = JsonDocument.Parse(payload);
        var root = json.RootElement;

        ulong requestId = HydraV2Codec.StableRequestId(key);
        int maxTokens = root.TryGetProperty("max_tokens", out var m) && m.ValueKind == JsonValueKind.Number
            ? m.GetInt32() : 32;
        float temperature = root.TryGetProperty("temperature", out var t) && t.ValueKind == JsonValueKind.Number
            ? t.GetSingle() : 0.0f;
        float topP = root.TryGetProperty("top_p", out var tp) && tp.ValueKind == JsonValueKind.Number
            ? tp.GetSingle() : 1.0f;

        // Main sends prompt token IDs (metadata only) per V2HeadControl. The shim
        // can consume them directly when DecodeMode bit 0 is set, so no C#
        // re-tokenization (and therefore no tokenizer drift) happens here.
        ReadOnlyMemory<byte> trace;
        byte decodeMode;
        if (root.TryGetProperty("tokens", out var tokensEl) && tokensEl.ValueKind == JsonValueKind.Array && tokensEl.GetArrayLength() > 0)
        {
            var ids = new List<int>(tokensEl.GetArrayLength());
            foreach (var el in tokensEl.EnumerateArray()) ids.Add(el.GetInt32());
            trace = TokenIdsToBytes(ids);
            decodeMode = 0x01; // kTokenIds
        }
        else if (root.TryGetProperty("prompt", out var promptEl) && promptEl.ValueKind == JsonValueKind.String)
        {
            trace = Encoding.UTF8.GetBytes(promptEl.GetString()!);
            decodeMode = 0x00; // UTF-8 prompt text
        }
        else
        {
            throw new InvalidDataException("V2 EXEC_REQUEST envelope needs 'tokens' or 'prompt'");
        }

        var exec = new ExecRequestPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            DecodeMode: decodeMode,
            Quant: 0,
            PromptHash: requestId,
            MaxTokens: (uint)Math.Clamp(maxTokens, 1, 8192),
            Temperature: temperature,
            TopP: topP);

        Console.WriteLine($"[HeadRpc] EXEC_REQUEST key={key} id={requestId} tokens_or_bytes={trace.Length} mode={decodeMode} max={exec.MaxTokens}");

        // Accepted: Ok header + JSON meta, then the shim's own framing relayed
        // as is: [u32 len][28B TokenEvent + text bytes]*, [u32 0].
        var accepted = false;
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchCts = CancellationTokenSource.CreateLinkedTokenSource(reqCts.Token);
        var abortSent = 0;

        async Task TriggerAbortOnceAsync()
        {
            if (Interlocked.Exchange(ref abortSent, 1) != 0) return;
            try
            {
                using var abortTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await _worker.AbortViaAdapterAsync(requestId, reason: 1, abortTimeout.Token);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[HeadRpc] ABORT forward failed for id={requestId}: {ex.Message}");
            }
        }

        var eofWatchTask = WatchClientDisconnectAsync(reader, requestId, reqCts, TriggerAbortOnceAsync, watchCts.Token);
        try
        {
            await foreach (var token in _worker.ExecuteViaAdapterAsync(requestId, exec, trace, async info =>
            {
                var meta = JsonSerializer.Serialize(new { slot_id = info.SlotId, cached_tokens = info.CachedTokens, evicted_slot = info.EvictedSlot });
                accepted = true;
                await WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, reqCts.Token);
                await WriteMetaAsync(writer, meta, reqCts.Token);
            }, reqCts.Token))
            {
                var frame = new byte[4 + HydraV2Abi.TokenEventSize + token.Text.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(frame.Length - 4));
                HydraV2Codec.WriteTokenEvent(frame.AsSpan(4, HydraV2Abi.TokenEventSize), token.Event);
                token.Text.Span.CopyTo(frame.AsSpan(4 + HydraV2Abi.TokenEventSize));
                await WritePayloadAsync(writer, frame, reqCts.Token);
            }
            await WritePayloadAsync(writer, new byte[4], reqCts.Token);
        }
        catch (OperationCanceledException) when (reqCts.IsCancellationRequested)
        {
            Console.WriteLine($"[HeadRpc] EXEC_REQUEST id={requestId} cancelled");
            await TriggerAbortOnceAsync();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            Console.WriteLine($"[HeadRpc] EXEC_REQUEST id={requestId} failed: {ex.Message}");
            if (accepted)
            {
                // Mid-stream: closing without the zero frame is the failure signal.
                if (ex is IOException or SocketException)
                    await TriggerAbortOnceAsync();
                client.Close();
                return;
            }
            // Busy = nothing ran here, Core may use another Head.
            var status = ex is EngineUnavailableException ? StatusCode.Busy : StatusCode.Error;
            try
            {
                await WriteResponseHeaderAsync(writer, (byte)status, (uint)Encoding.UTF8.GetByteCount(ex.Message), 0, ct);
                await WriteMetaAsync(writer, ex.Message, ct);
            }
            catch
            {
                client.Close();
            }
        }
        finally
        {
            watchCts.Cancel();
            try { await eofWatchTask; } catch { }
        }
    }

    private static async Task WatchClientDisconnectAsync(
        PipeReader reader,
        ulong requestId,
        CancellationTokenSource reqCts,
        Func<Task> onDisconnect,
        CancellationToken watchCt)
    {
        try
        {
            var result = await reader.ReadAsync(watchCt);
            if (result.IsCompleted)
            {
                Console.WriteLine($"[HeadRpc] Client EOF detected for EXEC_REQUEST id={requestId}; cancelling");
                reqCts.Cancel();
                await onDisconnect();
            }
            else if (!result.IsCanceled)
            {
                // Do not consume bytes belonging to a subsequent pipelined frame.
                reader.AdvanceTo(result.Buffer.Start, result.Buffer.End);
            }
        }
        catch (OperationCanceledException) when (watchCt.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
        {
            Console.WriteLine($"[HeadRpc] Client socket closed for EXEC_REQUEST id={requestId} ({ex.Message}); cancelling");
            reqCts.Cancel();
            await onDisconnect();
        }
    }

    private static byte[] TokenIdsToBytes(IReadOnlyList<int> ids)
    {
        var buf = new byte[ids.Count * 4];
        for (int i = 0; i < ids.Count; i++)
        {
            var v = (uint)ids[i];
            buf[4 * i] = (byte)v;
            buf[4 * i + 1] = (byte)(v >> 8);
            buf[4 * i + 2] = (byte)(v >> 16);
            buf[4 * i + 3] = (byte)(v >> 24);
        }
        return buf;
    }
}
