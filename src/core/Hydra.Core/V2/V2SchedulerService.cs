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
    private readonly CompatTuple _defaultTemplate;
    private readonly ILogger _log;
    private readonly object _routeGate = new();
    private static readonly TimeSpan QueueTimeout = TimeSpan.FromSeconds(120);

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
        _defaultTemplate = template ?? CompatTuple.Create(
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

        // Per-model routing: resolve the requested OpenAI model alias against
        // the registered Heads' advertised model_alias/weights_id and select
        // the matching engine pool.
        var requestedModel = TryReadModel(request);
        var compat = ResolveCompat(requestedModel);

        // Text-prompt strategy for basalt (and other text_prompt engines): render
        // the chat to UTF-8 prompt text and hash its bytes; GGUF models keep using
        // VocabLlamaTokenizer token IDs.
        string? promptText = null;
        int[] tokens;
        if (string.Equals(compat.Engine, "basalt", StringComparison.OrdinalIgnoreCase))
        {
            var sb = new StringBuilder();
            foreach (var m in messages)
            {
                var role = m.TryGetValue("role", out var r) ? r?.ToString() ?? "user" : "user";
                var content = m.TryGetValue("content", out var c) ? c?.ToString() ?? string.Empty : string.Empty;
                sb.Append(role).Append(": ").Append(content).Append('\n');
            }
            promptText = sb.ToString();
            var bytes = Encoding.UTF8.GetBytes(promptText);
            tokens = bytes.Select(b => (int)b).ToArray();
        }
        else
        {
            tokens = _tokenizer.TokenizeChat(messages);
        }
        var hashes = BlockHashChain.Compute(tokens, compat.HashSeed, compat.BlockSize);
        var promptTokens = string.IsNullOrEmpty(promptText) ? tokens : Array.Empty<int>();
        RoutingDecision decision;
        V2HeadInfo head;
        IDisposable lease;
        V2ExecResult result;
        while (true)
        {
            (decision, head, lease) = await AcquireHeadAsync(compat, hashes, tokens.Length, ct);
            try
            {
                result = await _control.ExecuteAsync(new V2ExecRequest(
                    traceId, traceId, head, decision.Compat, promptTokens, hashes,
                    decision.RecomputeFromToken, maxTokens,
                    ReadFloat(request, "temperature", 0.7f), ReadFloat(request, "top_p", 0.9f), promptText), ct);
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
        if (result.EvictedSlot >= 0)
            _directory.EvictSlot(head.Id, result.EvictedSlot);
        _directory.BindSlot(decision.Compat, hashes, head.Id, result.SlotId,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        LastDispatchedNode = head.Id;
        LastDispatchedModel = decision.Compat.WeightsId;
        LastDispatchedModelName = decision.Compat.WeightsId;
        LastDispatchedModelQuant = decision.Compat.KvQuant;
        LastDispatchedTokenizer = string.Equals(decision.Compat.Engine, "basalt", StringComparison.OrdinalIgnoreCase)
            ? "basalt-text-prompt" : "gguf-vocab-only";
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
        yield return Sse(Envelope(r, "chat.completion.chunk",
            new { index = 0, delta = new { role = "assistant", content = "" }, finish_reason = (string?)null }));

        // Tokens can split a UTF-8 character; the decoder holds partial bytes back.
        var decoder = Encoding.UTF8.GetDecoder();
        var produced = 0;
        await foreach (var piece in (r.Result.Stream ?? EmptyStream()).WithCancellation(ct))
        {
            produced++;
            var chars = new char[Encoding.UTF8.GetMaxCharCount(piece.Length)];
            var n = decoder.GetChars(piece, chars, flush: false);
            if (n == 0) continue;
            yield return Sse(Envelope(r, "chat.completion.chunk",
                new { index = 0, delta = new { content = new string(chars, 0, n) }, finish_reason = (string?)null }));
        }

        var last = Envelope(r, "chat.completion.chunk",
            new { index = 0, delta = new { }, finish_reason = produced >= r.MaxTokens ? "length" : "stop" });
        last["usage"] = Usage(r, produced);
        yield return Sse(last);
        yield return Encoding.UTF8.GetBytes("data: [DONE]\n\n");
    }

    private static byte[] Sse(object chunk) =>
        Encoding.UTF8.GetBytes($"data: {JsonSerializer.Serialize(chunk)}\n\n");

    /// <summary>
    /// Route and reserve atomically so concurrent requests see each other's load.
    /// When every matching Head is full of our own work, wait for a slot.
    /// </summary>
    private async Task<(RoutingDecision, V2HeadInfo, IDisposable)> AcquireHeadAsync(
        CompatTuple compat, ulong[] hashes, int promptTokens, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + (long)QueueTimeout.TotalMilliseconds;
        while (true)
        {
            lock (_routeGate)
            {
                if (!_heads.AnyBusy(compat.Engine)
                    || _heads.Snapshot().Any(h => h.Healthy && h.FreeSlots > 0
                        && string.Equals(h.Engine, compat.Engine, StringComparison.OrdinalIgnoreCase)
                        && ModelMatches(h, compat)))
                {
                    var decision = _router.Route(compat, hashes, promptTokens, _heads, compat.BlockSize);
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

    private static string? TryReadModel(Dictionary<string, object> request)
    {
        foreach (var key in new[] { "model", "model_alias", "modelAlias" })
        {
            if (request.TryGetValue(key, out var v) && v is string s && !string.IsNullOrWhiteSpace(s))
                return s.Trim();
        }
        return null;
    }

    private CompatTuple ResolveCompat(string? requestedModel)
    {
        if (string.IsNullOrWhiteSpace(requestedModel))
            return _defaultTemplate;

        // Find a registered Head advertising the requested alias/weights.
        // Prefer healthy heads with free slots; never silently fall back to the
        // default template for an explicitly requested (but unknown) model.
        var candidates = _heads.Snapshot().Where(h =>
            (string.Equals(h.ModelAlias, requestedModel, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(h.WeightsId, requestedModel, StringComparison.OrdinalIgnoreCase))).ToList();
        var match = candidates.FirstOrDefault(h => h.Healthy && h.FreeSlots > 0)
            ?? candidates.FirstOrDefault();
        if (match is null)
            throw new InvalidOperationException($"no registered head advertises model '{requestedModel}'");

        var engine = string.IsNullOrWhiteSpace(match.Engine) ? _defaultTemplate.Engine : match.Engine;
        var version = string.IsNullOrWhiteSpace(match.EngineVersion) ? _defaultTemplate.Version : match.EngineVersion;
        var weights = !string.IsNullOrWhiteSpace(match.WeightsId) ? match.WeightsId!
            : (!string.IsNullOrWhiteSpace(match.ModelAlias) ? match.ModelAlias! : requestedModel!);
        var kvQuant = string.IsNullOrWhiteSpace(match.KvQuant) ? _defaultTemplate.KvQuant : match.KvQuant!;
        return CompatTuple.Create(engine, version, weights, kvQuant, _defaultTemplate.BlockSize);
    }

    private static bool ModelMatches(V2HeadInfo head, CompatTuple compat)
    {
        if (string.IsNullOrWhiteSpace(head.WeightsId) && string.IsNullOrWhiteSpace(head.ModelAlias))
            return true; // legacy heads: accept any template
        if (!string.IsNullOrWhiteSpace(head.WeightsId) &&
            string.Equals(head.WeightsId, compat.WeightsId, StringComparison.OrdinalIgnoreCase))
            return true;
        if (!string.IsNullOrWhiteSpace(head.ModelAlias) &&
            string.Equals(head.ModelAlias, compat.WeightsId, StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    public Task<object> MigrateSessionAsync(string sessionId, string targetNodeName, CancellationToken ct) =>
        throw new NotSupportedException("POC-1 keeps KV Head-resident; cross-Head HKV-1 migration is Phase 2.");

    public Task EvictWarmSessionAsync(string sessionId, string nodeName, CancellationToken ct)
    {
        var affected = _directory.EvictHead(nodeName);
        _log.Information("v2_evict Session={Session} Head={Head} Blocks={Blocks}", sessionId, nodeName, affected);
        return Task.CompletedTask;
    }

    public int EvictSlot(string headId, int slotId)
    {
        var affected = _directory.EvictSlot(headId, slotId);
        _log.Information("v2_evict_slot Head={Head} Slot={Slot} Blocks={Blocks}", headId, slotId, affected);
        return affected;
    }

    public async Task<int> EvictSlotAsync(string headId, int slotId, CancellationToken ct = default)
    {
        if (_heads.TryGet(headId, out var head))
        {
            try { await _control.EvictSlotAsync(head, slotId, ct); }
            catch (Exception ex) { _log.Warning("v2_evict_slot_control_failed Head={Head} Slot={Slot} Error={Error}", headId, slotId, ex.Message); }
        }
        return EvictSlot(headId, slotId);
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
