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
                        && string.Equals(h.Engine, template.Engine, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        if (candidates.Length == 0)
            throw new InvalidOperationException(
                $"no healthy V2 Head with free slots for engine '{template.Engine}'");

        (string Id, int Matched, long LastTs, CompatTuple Compat)? best = null;
        foreach (var head in candidates)
        {
            var compat = template.WithEngine(head.Engine, head.EngineVersion);
            var matched = 0;
            long lastTs = 0;
            foreach (var hash in blockHashes)
            {
                var entry = _directory.Lookup(compat, hash)
                    .FirstOrDefault(e => e.HeadId == head.Id && !e.Evicted);
                if (entry is null) break;
                matched++;
                lastTs = entry.TimestampMs;
            }

            if (best is null || matched > best.Value.Matched
                || (matched == best.Value.Matched && lastTs > best.Value.LastTs)
                || (matched == best.Value.Matched && lastTs == best.Value.LastTs
                    && string.CompareOrdinal(head.Id, best.Value.Id) < 0))
                best = (head.Id, matched, lastTs, compat);
        }

        if (best!.Value.Matched > 0)
        {
            var recompute = Math.Min(promptTokens, best.Value.Matched * blockSize);
            return new RoutingDecision(best.Value.Id, best.Value.Compat,
                best.Value.Matched, recompute, "prefix_hit", false);
        }

        // No live prefix: detect a tombstoned prefix so we can recompute only
        // the suffix instead of the whole prompt.
        var evictedAt = -1;
        foreach (var head in candidates)
        {
            var headCompat = template.WithEngine(head.Engine, head.EngineVersion);
            for (var i = 0; i < blockHashes.Count; i++)
            {
                if (!_directory.Lookup(headCompat, blockHashes[i])
                        .Any(e => e.HeadId == head.Id && e.Evicted)) continue;
                if (evictedAt < 0 || i < evictedAt) evictedAt = i;
                break;
            }
        }

        var fallback = candidates
            .OrderByDescending(h => h.FreeSlots)
            .ThenBy(h => h.Id, StringComparer.Ordinal)
            .First();
        var fallbackCompat = template.WithEngine(fallback.Engine, fallback.EngineVersion);
        var recomputeFrom = evictedAt >= 0
            ? Math.Min(promptTokens, evictedAt * blockSize)
            : 0;
        return new RoutingDecision(fallback.Id, fallbackCompat, 0, recomputeFrom,
            evictedAt >= 0 ? "suffix_recompute" : "cold_route", true);
    }
}
