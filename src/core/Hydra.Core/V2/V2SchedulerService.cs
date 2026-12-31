using System.Buffers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hydra.Core.Services;
using Serilog;

namespace Hydra.Core.V2;

/// <summary>
/// Parallel V2 scheduler registered behind HYDRA_V2_ENABLED=true. It reuses
/// Hydra V1's IWorkerScheduler/controller edge but bypasses the V1 6.8k-LOC
/// scheduler, StoreServer and HTTP proxy: Main holds only token IDs, block
/// hashes and affinity metadata (0 MB of KV).
/// </summary>
public sealed class V2SchedulerService : IWorkerScheduler
{
    private readonly IV2Tokenizer _tokenizer;
    private readonly PrefixDirectory _directory;
    private readonly V2HeadRegistry _heads;
    private readonly AffinityRouter _router;
    private readonly IV2HeadControl _control;
    private readonly CompatTuple _template;
    private readonly ILogger _log;
    private readonly object _routeGate = new();
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(120);
    private static readonly byte[] SseDone = "data: [DONE]\n\n"u8.ToArray();

    public V2SchedulerService(
        IV2Tokenizer tokenizer,
        PrefixDirectory directory,
        V2HeadRegistry heads,
        AffinityRouter router,
        IV2HeadControl control,
        ILogger log,
        CompatTuple? template = null)
    {
        _tokenizer = tokenizer;
        _directory = directory;
        _heads = heads;
        _router = router;
        _control = control;
        _log = log;
        _template = template ?? CompatTuple.Create(
            Environment.GetEnvironmentVariable("HYDRA_V2_ENGINE") ?? "llama-shim",
            Environment.GetEnvironmentVariable("HYDRA_V2_ENGINE_VERSION") ?? "abi1",
            Environment.GetEnvironmentVariable("HYDRA_V2_WEIGHTS_ID") ?? "Qwen3.5-9B-Q4_K_M.gguf",
            Environment.GetEnvironmentVariable("HYDRA_V2_KV_QUANT") ?? "Q4_K_M");
    }

    public string? LastDispatchedNode { get; private set; }
    public string? LastDispatchedModel { get; private set; }
    public string? LastDispatchedTokenizer { get; private set; }
    public string? LastDispatchedModelName { get; private set; }
    public string? LastDispatchedModelQuant { get; private set; }
    public uint LastDispatchedModelCapabilities { get; private set; }
    public int WarmLeaseCount => _directory.EntryCount;

    public async Task<object> SubmitAsync(
        Dictionary<string, object> request,
        List<Dictionary<string, object>> messages,
        string sessionId, int estimatedTokens, int maxTokens, string? prefixHash,
        CancellationToken ct, int systemPromptTokens = 0)
    {
        var traceId = Guid.NewGuid().ToString("N");

        // Zero-drift tokenization: exact GGUF vocab + GGUF-embedded chat template.
        var tokens = _tokenizer.TokenizeChat(messages);
        var hashes = BlockHashChain.Compute(tokens, _template.HashSeed, _template.BlockSize);
        RoutingDecision decision;
        V2HeadInfo head;
        IDisposable lease;
        V2ExecResult result;
        while (true)
        {
            (decision, head, lease) = await AcquireHeadAsync(hashes, tokens.Length, ct);
            try
            {
                result = await _control.ExecuteAsync(new V2ExecRequest(
                    traceId, traceId, head, decision.Compat, tokens, hashes,
                    decision.RecomputeFromToken, maxTokens,
                    ReadFloat(request, "temperature", 0.7f), ReadFloat(request, "top_p", 0.9f)), ct);
                break;
            }
            catch (V2HeadUnavailableException ex)
            {
                // Nothing ran. Routing throws once no healthy Head is left.
                _heads.MarkUnavailable(head.Id);
                lease.Dispose();
                _log.Warning("v2_head_unavailable Trace={Trace} Head={Head} Error={Error}",
                    traceId, head.Id, ex.Message);
            }
            catch
            {
                lease.Dispose();
                throw;
            }
        }

        // Only metadata is recorded in Main; the KV stays resident on the Head.
        _directory.BindSlot(decision.Compat, hashes, head.Id, result.SlotId,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        LastDispatchedNode = head.Id;
        LastDispatchedModel = decision.Compat.WeightsId;
        LastDispatchedModelName = decision.Compat.WeightsId;
        LastDispatchedModelQuant = decision.Compat.KvQuant;
        LastDispatchedTokenizer = "gguf-vocab-only";
        LastDispatchedModelCapabilities = 0;

        _log.Information(
            "v2_route Trace={Trace} Session={Session} Head={Head} Engine={Engine} Blocks={Blocks} " +
            "RecomputeFrom={Recompute} Reason={Reason} Slot={Slot} PromptTokens={PromptTokens} " +
            "CachedTokens={CachedTokens} KvBytesThroughMain={KvBytes}",
            traceId, sessionId, head.Id, head.Engine, decision.MatchedBlocks,
            decision.RecomputeFromToken, decision.Reason, result.SlotId, tokens.Length,
            result.CachedTokens, result.KvBytesThroughMain);

        var reply = new Reply($"chatcmpl-{traceId}", DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            decision, head, result, tokens.Length, maxTokens);
        if (IsStreaming(request))
            return StreamReplyAsync(reply, lease, ct);

        using (lease)
        {
            var text = new MemoryStream();
            var produced = 0;
            if (result.Stream is not null)
                await foreach (var piece in result.Stream.WithCancellation(ct))
                {
                    text.Write(piece);
                    produced++;
                }
            var content = result.Text ?? Encoding.UTF8.GetString(text.ToArray());
            var body = Envelope(reply, "chat.completion", new
            {
                index = 0,
                message = new { role = "assistant", content },
                finish_reason = produced >= maxTokens ? "length" : "stop",
            });
            body["usage"] = Usage(reply, produced);
            body["text"] = content;
            return body;
        }
    }

    private sealed record Reply(string Id, long Created, RoutingDecision Decision, V2HeadInfo Head,
        V2ExecResult Result, int PromptTokens, int MaxTokens);

    /// <summary>OpenAI response object plus the V2 routing evidence fields.</summary>
    private static Dictionary<string, object> Envelope(Reply r, string kind, object choice) => new()
    {
        ["id"] = r.Id,
        ["object"] = kind,
        ["created"] = r.Created,
        ["model"] = r.Decision.Compat.WeightsId,
        ["choices"] = new[] { choice },
        ["head_id"] = r.Head.Id,
        ["engine"] = r.Head.Engine,
        ["slot_id"] = r.Result.SlotId,
        ["prefix_blocks_hit"] = r.Decision.MatchedBlocks,
        ["recompute_from_token"] = r.Decision.RecomputeFromToken,
        ["route_reason"] = r.Decision.Reason,
        ["kv_bytes_through_main"] = r.Result.KvBytesThroughMain,
    };

    private static object Usage(Reply r, int produced) => new
    {
        prompt_tokens = r.PromptTokens,
        completion_tokens = produced,
        total_tokens = r.PromptTokens + produced,
        prompt_tokens_details = new { cached_tokens = r.Result.CachedTokens },
    };

    private static async IAsyncEnumerable<byte[]> StreamReplyAsync(
        Reply r, IDisposable lease, [EnumeratorCancellation] CancellationToken ct)
    {
        using var _ = lease;
        var chunkBuf = new ArrayBufferWriter<byte>(512);
        var templateBuf = new ArrayBufferWriter<byte>(512);
        using var jsonWriter = new Utf8JsonWriter(chunkBuf);

        yield return WriteRoleChunk(chunkBuf, jsonWriter, r);

        var (valueStart, valueEnd) = WriteTokenTemplate(templateBuf, jsonWriter, r);

        // Tokens can split a UTF-8 character; the decoder holds partial bytes back.
        var decoder = Encoding.UTF8.GetDecoder();
        var produced = 0;
        var chars = ArrayPool<char>.Shared.Rent(64);
        try
        {
            await foreach (var piece in (r.Result.Stream ?? EmptyStream()).WithCancellation(ct))
            {
                produced++;
                var maxChars = Encoding.UTF8.GetMaxCharCount(piece.Length);
                if (maxChars > chars.Length)
                {
                    var next = ArrayPool<char>.Shared.Rent(maxChars);
                    ArrayPool<char>.Shared.Return(chars);
                    chars = next;
                }
                var n = decoder.GetChars(piece, chars, flush: false);
                if (n == 0) continue;
                yield return WriteTokenChunk(chunkBuf, jsonWriter, templateBuf, valueStart, valueEnd, chars, n);
            }
        }
        finally
        {
            ArrayPool<char>.Shared.Return(chars);
        }

        yield return WriteFinalChunk(chunkBuf, jsonWriter, r, produced);
        yield return SseDone;
    }

    private static byte[] WriteRoleChunk(ArrayBufferWriter<byte> buf, Utf8JsonWriter writer, Reply r)
    {
        buf.ResetWrittenCount();
        buf.Write("data: "u8);
        writer.Reset(buf);
        writer.WriteStartObject();
        WriteStaticHeaderFields(writer, r);
        writer.WriteStartArray("choices");
        writer.WriteStartObject();
        writer.WriteNumber("index", 0);
        writer.WriteStartObject("delta");
        writer.WriteString("role", "assistant");
        writer.WriteString("content", "");
        writer.WriteEndObject();
        writer.WriteNull("finish_reason");
        writer.WriteEndObject();
        writer.WriteEndArray();
        WriteRoutingFields(writer, r);
        writer.WriteEndObject();
        writer.Flush();
        buf.Write("\n\n"u8);
        return buf.WrittenSpan.ToArray();
    }

    private static (int ValueStart, int ValueEnd) WriteTokenTemplate(
        ArrayBufferWriter<byte> templateBuf, Utf8JsonWriter writer, Reply r)
    {
        templateBuf.ResetWrittenCount();
        templateBuf.Write("data: "u8);
        writer.Reset(templateBuf);
        writer.WriteStartObject();
        WriteStaticHeaderFields(writer, r);
        writer.WriteStartArray("choices");
        writer.WriteStartObject();
        writer.WriteNumber("index", 0);
        writer.WriteStartObject("delta");
        writer.WritePropertyName("content");
        writer.Flush();
        var valueStart = templateBuf.WrittenCount;
        writer.WriteStringValue("");
        writer.Flush();
        var valueEnd = templateBuf.WrittenCount;
        writer.WriteEndObject();
        writer.WriteNull("finish_reason");
        writer.WriteEndObject();
        writer.WriteEndArray();
        WriteRoutingFields(writer, r);
        writer.WriteEndObject();
        writer.Flush();
        templateBuf.Write("\n\n"u8);
        return (valueStart, valueEnd);
    }

    private static byte[] WriteTokenChunk(
        ArrayBufferWriter<byte> chunkBuf,
        Utf8JsonWriter writer,
        ArrayBufferWriter<byte> templateBuf,
        int valueStart,
        int valueEnd,
        char[] chars,
        int charCount)
    {
        var template = templateBuf.WrittenSpan;
        chunkBuf.ResetWrittenCount();
        chunkBuf.Write(template[..valueStart]);
        writer.Reset(chunkBuf);
        writer.WriteStringValue(chars.AsSpan(0, charCount));
        writer.Flush();
        chunkBuf.Write(template[valueEnd..]);
        return chunkBuf.WrittenSpan.ToArray();
    }

    private static byte[] WriteFinalChunk(ArrayBufferWriter<byte> buf, Utf8JsonWriter writer, Reply r, int produced)
    {
        buf.ResetWrittenCount();
        buf.Write("data: "u8);
        writer.Reset(buf);
        writer.WriteStartObject();
        WriteStaticHeaderFields(writer, r);
        writer.WriteStartArray("choices");
        writer.WriteStartObject();
        writer.WriteNumber("index", 0);
        writer.WriteStartObject("delta");
        writer.WriteEndObject();
        writer.WriteString("finish_reason", produced >= r.MaxTokens ? "length" : "stop");
        writer.WriteEndObject();
        writer.WriteEndArray();
        WriteRoutingFields(writer, r);
        writer.WriteStartObject("usage");
        writer.WriteNumber("prompt_tokens", r.PromptTokens);
        writer.WriteNumber("completion_tokens", produced);
        writer.WriteNumber("total_tokens", r.PromptTokens + produced);
        writer.WriteStartObject("prompt_tokens_details");
        writer.WriteNumber("cached_tokens", r.Result.CachedTokens);
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.WriteEndObject();
        writer.Flush();
        buf.Write("\n\n"u8);
        return buf.WrittenSpan.ToArray();
    }

    private static void WriteStaticHeaderFields(Utf8JsonWriter writer, Reply r)
    {
        writer.WriteString("id", r.Id);
        writer.WriteString("object", "chat.completion.chunk");
        writer.WriteNumber("created", r.Created);
        writer.WriteString("model", r.Decision.Compat.WeightsId);
    }

    private static void WriteRoutingFields(Utf8JsonWriter writer, Reply r)
    {
        writer.WriteString("head_id", r.Head.Id);
        writer.WriteString("engine", r.Head.Engine);
        writer.WriteNumber("slot_id", r.Result.SlotId);
        writer.WriteNumber("prefix_blocks_hit", r.Decision.MatchedBlocks);
        writer.WriteNumber("recompute_from_token", r.Decision.RecomputeFromToken);
        writer.WriteString("route_reason", r.Decision.Reason);
        writer.WriteNumber("kv_bytes_through_main", r.Result.KvBytesThroughMain);
    }

    /// <summary>
    /// Route and reserve atomically so concurrent requests see each other's load.
    /// When every matching Head is full of our own work, wait for a slot.
    /// </summary>
    private async Task<(RoutingDecision, V2HeadInfo, IDisposable)> AcquireHeadAsync(
        ulong[] hashes, int promptTokens, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)QueueTimeout.TotalMilliseconds;
        while (true)
        {
            lock (_routeGate)
            {
                if (!_heads.AnyBusy(_template.Engine)
                    || _heads.Snapshot().Any(h => h.Healthy && h.FreeSlots > 0
                        && string.Equals(h.Engine, _template.Engine, StringComparison.OrdinalIgnoreCase)))
                {
                    var decision = _router.Route(_template, hashes, promptTokens, _heads, _template.BlockSize);
                    if (!_heads.TryGet(decision.HeadId, out var head))
                        throw new InvalidOperationException($"V2 Head '{decision.HeadId}' disappeared during routing");
                    return (decision, head, _heads.BeginDispatch(head.Id));
                }
            }
            if (Environment.TickCount64 > deadline)
                throw new TimeoutException($"no V2 Head slot became free within {QueueTimeout.TotalSeconds:F0}s");
            await Task.Delay(20, ct);
        }
    }

    public Task<object> MigrateSessionAsync(string sessionId, string targetNodeName, CancellationToken ct) =>
        throw new NotSupportedException("POC-1 keeps KV Head-resident; cross-Head HKV-1 migration is Phase 2.");

    public Task EvictWarmSessionAsync(string sessionId, string nodeName, CancellationToken ct)
    {
        var affected = _directory.EvictHead(nodeName);
        _log.Information("v2_evict Session={Session} Head={Head} Blocks={Blocks}", sessionId, nodeName, affected);
        return Task.CompletedTask;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        // Heartsbeats arrive through Register/Heartbeat on the POC1-1 RPC control
        // plane; no V1 queue/evaluator loop runs in V2.
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { }
    }

    public Task NotifyStreamComplete(string sessionId) => Task.CompletedTask;

    public Task<bool> TrySwapQuantAsync(string workerName, string quantKey, string tensorPattern,
        string traceId, CancellationToken ct) =>
        throw new NotSupportedException("V2 compat tuples are strict; quant swap is a V1-only operation.");

    private static bool IsStreaming(Dictionary<string, object> request) =>
        request.TryGetValue("stream", out var raw) && raw switch
        {
            bool b => b,
            System.Text.Json.JsonElement e => e.ValueKind == JsonValueKind.True,
            _ => false,
        };

    private static float ReadFloat(Dictionary<string, object> request, string key, float fallback)
    {
        if (!request.TryGetValue(key, out var raw)) return fallback;
        return raw switch
        {
            float f => f,
            double d => (float)d,
            int i => i,
            JsonElement e when e.ValueKind == JsonValueKind.Number => (float)e.GetDouble(),
            _ => fallback,
        };
    }

    private static async IAsyncEnumerable<byte[]> EmptyStream()
    {
        await Task.CompletedTask;
        yield break;
    }
}
