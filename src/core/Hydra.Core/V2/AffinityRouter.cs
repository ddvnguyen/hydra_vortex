namespace Hydra.Core.V2;

/// <summary>
/// Result of Head selection. RecomputeFromToken is the token index at which
/// new KV begins (matched prefix length × block size) — the Head resumes
/// compute/record there. It is a token count, never KV bytes.
/// </summary>
public sealed record RoutingDecision(
    string HeadId,
    CompatTuple Compat,
    int MatchedBlocks,
    int RecomputeFromToken,
    string Reason,
    bool IsFallback);

/// <summary>
/// Longest-prefix Head affinity routing. A Head only owns KV for blocks whose
/// compat tuple AND block hash match; when the best Head's slot is evicted, the
/// suffix is recomputed on the least-loaded live Head instead of shipping KV
/// through Main (which would violate the 0-MB invariant).
/// </summary>
public sealed class AffinityRouter
{
    private readonly PrefixDirectory _directory;

    public AffinityRouter(PrefixDirectory directory) => _directory = directory;

    public RoutingDecision Route(
        CompatTuple template,
        IReadOnlyList<ulong> blockHashes,
        int promptTokens,
        V2HeadRegistry heads,
        int blockSize = BlockHashChain.TokensPerBlock)
    {
        var candidates = heads.Snapshot()
            .Where(h => h.Healthy && h.FreeSlots > 0
                        && string.Equals(h.Engine, template.Engine, StringComparison.OrdinalIgnoreCase)
                        && (string.IsNullOrWhiteSpace(h.WeightsId) && string.IsNullOrWhiteSpace(h.ModelAlias)
                            || string.Equals(h.WeightsId, template.WeightsId, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(h.ModelAlias, template.WeightsId, StringComparison.OrdinalIgnoreCase)))
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException(
                $"no healthy V2 Head with free slots for engine '{template.Engine}'");

        var matchCandidates = new PrefixMatchCandidate[candidates.Length];
        for (var i = 0; i < candidates.Length; i++)
        {
            var head = candidates[i];
            matchCandidates[i] = new PrefixMatchCandidate(
                head.Id, template.WithEngine(head.Engine, head.EngineVersion));
        }

        var match = _directory.MatchLongestPrefix(matchCandidates, blockHashes);
        if (match.MatchedBlocks > 0)
        {
            var recompute = Math.Min(promptTokens, match.MatchedBlocks * blockSize);
            return new RoutingDecision(match.BestHeadId!, match.BestCompat!,
                match.MatchedBlocks, recompute, "prefix_hit", false);
        }

        var fallback = candidates[0];
        var fallbackCompat = matchCandidates[0].Compat;
        for (var i = 1; i < candidates.Length; i++)
        {
            var candidate = candidates[i];
            if (candidate.FreeSlots > fallback.FreeSlots
                || (candidate.FreeSlots == fallback.FreeSlots
                    && string.CompareOrdinal(candidate.Id, fallback.Id) < 0))
            {
                fallback = candidate;
                fallbackCompat = matchCandidates[i].Compat;
            }
        }

        var evictedAt = match.EarliestEvictedBlock;
        var recomputeFrom = evictedAt >= 0
            ? Math.Min(promptTokens, evictedAt * blockSize)
            : 0;
        return new RoutingDecision(fallback.Id, fallbackCompat, 0, recomputeFrom,
            evictedAt >= 0 ? "suffix_recompute" : "cold_route", true);
    }
}
