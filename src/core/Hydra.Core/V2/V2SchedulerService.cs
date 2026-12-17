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
        var decision = _router.Route(_template, hashes, tokens.Length, _heads, _template.BlockSize);
        if (!_heads.TryGet(decision.HeadId, out var head))
            throw new InvalidOperationException($"V2 Head '{decision.HeadId}' disappeared during routing");

        var result = await _control.ExecuteAsync(new V2ExecRequest(
            traceId, traceId, head, decision.Compat, tokens, hashes,
            decision.RecomputeFromToken, maxTokens,
            ReadFloat(request, "temperature", 0.7f), ReadFloat(request, "top_p", 0.9f)), ct);

        // Only metadata is recorded in Main; the KV stays resident on the Head.
        // A full prefix hit re-records nothing; fallback decisions resume at
        // the block boundary indicated by RecomputeFromToken.
        var fromBlock = decision.IsFallback
            ? decision.RecomputeFromToken / _template.BlockSize
            : decision.MatchedBlocks;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        for (var i = fromBlock; i < hashes.Length; i++)
            _directory.Record(decision.Compat, hashes[i], head.Id, result.SlotId, now);

        LastDispatchedNode = head.Id;
        LastDispatchedModel = decision.Compat.WeightsId;
        LastDispatchedModelName = decision.Compat.WeightsId;
        LastDispatchedModelQuant = decision.Compat.KvQuant;
        LastDispatchedTokenizer = "gguf-vocab-only";
        LastDispatchedModelCapabilities = 0;

        _log.Information(
            "v2_route Trace={Trace} Session={Session} Head={Head} Engine={Engine} Blocks={Blocks} " +
            "RecomputeFrom={Recompute} Reason={Reason} KvBytesThroughMain={KvBytes}",
            traceId, sessionId, head.Id, head.Engine, decision.MatchedBlocks,
            decision.RecomputeFromToken, decision.Reason, result.KvBytesThroughMain);

        if (IsStreaming(request))
            return result.Stream ?? EmptyStream();

        return new Dictionary<string, object>
        {
            ["head_id"] = head.Id,
            ["engine"] = head.Engine,
            ["prefix_blocks_hit"] = decision.MatchedBlocks,
            ["recompute_from_token"] = decision.RecomputeFromToken,
            ["route_reason"] = decision.Reason,
            ["kv_bytes_through_main"] = result.KvBytesThroughMain,
            ["text"] = result.Text ?? string.Empty,
        };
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
