namespace Hydra.Core.V2;

/// <summary>One cached block's metadata. No KV bytes, by construction.</summary>
public sealed record PrefixEntry(
    string HeadId, int SlotId, long TimestampMs, bool Evicted = false);

/// <summary>Candidate Head and its concrete cache-compatibility tuple for batch prefix matching.</summary>
public readonly record struct PrefixMatchCandidate(string HeadId, CompatTuple Compat);

/// <summary>Result of a single-lock batch prefix match across candidate Heads.</summary>
public readonly record struct PrefixMatchResult(
    string? BestHeadId,
    CompatTuple? BestCompat,
    int MatchedBlocks,
    long LastTimestampMs,
    int EarliestEvictedBlock);

/// <summary>
/// In-memory, metadata-only prefix directory:
/// (compat_key, block_hash) -&gt; [head_id, slot_id, ts].
///
/// Main never holds KV payload — this directory is the entire V2 shared state.
/// Eviction marks entries as stale (tombstone) rather than deleting them so the
/// affinity router can report where suffix recompute must begin.
/// </summary>
public sealed class PrefixDirectory
{
    private readonly object _gate = new();
    private readonly Dictionary<(string Compat, ulong Hash), List<PrefixEntry>> _index = new();
    private readonly Dictionary<(string HeadId, int SlotId), HashSet<(string Compat, ulong Hash)>> _slotKeys = new();
    private readonly Dictionary<string, HashSet<int>> _headSlots = new(StringComparer.Ordinal);
    private readonly int _maxEntriesPerBlock;
    private int _evictedEntryCount;

    public PrefixDirectory(int maxEntriesPerBlock = 16)
    {
        if (maxEntriesPerBlock < 1) throw new ArgumentOutOfRangeException(nameof(maxEntriesPerBlock));
        _maxEntriesPerBlock = maxEntriesPerBlock;
    }

    /// <summary>Metadata-only invariant: Main stores zero bytes of KV.</summary>
    public long KvPayloadBytes => 0;

    public int EntryCount
    {
        get { lock (_gate) return _index.Values.Sum(list => list.Count); }
    }

    public int EvictedEntryCount
    {
        get { lock (_gate) return _evictedEntryCount; }
    }

    public void Record(CompatTuple compat, ulong blockHash, string headId, int slotId, long timestampMs)
    {
        lock (_gate)
        {
            RecordLocked(compat, blockHash, headId, slotId, timestampMs);
        }
    }

    /// <summary>
    /// A Head slot holds exactly one sequence, so a new prompt on it replaces
    /// everything recorded for that slot. Keeps the directory bounded by the
    /// number of live slots and stops it claiming blocks the Head overwrote.
    /// </summary>
    public void BindSlot(CompatTuple compat, IReadOnlyList<ulong> blockHashes, string headId, int slotId, long timestampMs)
    {
        lock (_gate)
        {
            if (_slotKeys.Remove((headId, slotId), out var oldKeys))
            {
                if (_headSlots.TryGetValue(headId, out var slots))
                {
                    slots.Remove(slotId);
                    if (slots.Count == 0)
                        _headSlots.Remove(headId);
                }

                foreach (var key in oldKeys)
                {
                    if (_index.TryGetValue(key, out var list))
                    {
                        RemoveEntriesForSlotLocked(list, headId, slotId);
                        if (list.Count == 0)
                            _index.Remove(key);
                    }
                }
            }

            for (var i = 0; i < blockHashes.Count; i++)
                RecordLocked(compat, blockHashes[i], headId, slotId, timestampMs);
        }
    }

    public IReadOnlyList<PrefixEntry> Lookup(CompatTuple compat, ulong blockHash)
    {
        lock (_gate)
            return _index.TryGetValue((compat.Key, blockHash), out var list)
                ? list.ToArray()
                : Array.Empty<PrefixEntry>();
    }

    /// <summary>
    /// Evaluates longest live prefix match across all candidate Heads under a single
    /// lock acquisition without per-block array copies. When no live prefix matches
    /// and evicted tombstones exist, also locates the earliest tombstoned block index.
    /// </summary>
    public PrefixMatchResult MatchLongestPrefix(
        ReadOnlySpan<PrefixMatchCandidate> candidates,
        IReadOnlyList<ulong> blockHashes)
    {
        if (candidates.Length == 0 || blockHashes.Count == 0)
            return new PrefixMatchResult(null, null, 0, 0, -1);

        Span<bool> processed = candidates.Length <= 64
            ? stackalloc bool[candidates.Length]
            : new bool[candidates.Length];
        Span<int> active = candidates.Length <= 64
            ? stackalloc int[candidates.Length]
            : new int[candidates.Length];
        Span<long> lastTs = candidates.Length <= 64
            ? stackalloc long[candidates.Length]
            : new long[candidates.Length];

        string? bestHeadId = null;
        CompatTuple? bestCompat = null;
        var bestMatched = 0;
        long bestLastTs = 0;
        var evictedAt = -1;

        lock (_gate)
        {
            var blockCount = blockHashes.Count;
            for (var start = 0; start < candidates.Length; start++)
            {
                if (processed[start]) continue;
                var compatKey = candidates[start].Compat.Key;

                var activeCount = 0;
                for (var j = start; j < candidates.Length; j++)
                {
                    if (!processed[j] && string.Equals(candidates[j].Compat.Key, compatKey, StringComparison.Ordinal))
                    {
                        processed[j] = true;
                        active[activeCount] = j;
                        lastTs[activeCount] = 0;
                        activeCount++;
                    }
                }

                var matchedBlocks = 0;
                for (; matchedBlocks < blockCount && activeCount > 0; matchedBlocks++)
                {
                    if (!_index.TryGetValue((compatKey, blockHashes[matchedBlocks]), out var list))
                        break;

                    var nextActiveCount = 0;
                    for (var a = 0; a < activeCount; a++)
                    {
                        var candIdx = active[a];
                        var headId = candidates[candIdx].HeadId;
                        var found = false;
                        long entryTs = 0;

                        for (var k = 0; k < list.Count; k++)
                        {
                            var entry = list[k];
                            if (entry.HeadId == headId && !entry.Evicted)
                            {
                                found = true;
                                entryTs = entry.TimestampMs;
                                break;
                            }
                        }

                        if (found)
                        {
                            active[nextActiveCount] = candIdx;
                            lastTs[nextActiveCount] = entryTs;
                            nextActiveCount++;
                        }
                        else if (matchedBlocks > 0)
                        {
                            ConsiderBest(candidates[candIdx].HeadId, candidates[candIdx].Compat,
                                matchedBlocks, lastTs[a],
                                ref bestHeadId, ref bestCompat, ref bestMatched, ref bestLastTs);
                        }
                    }

                    activeCount = nextActiveCount;
                }

                if (matchedBlocks > 0)
                {
                    for (var a = 0; a < activeCount; a++)
                    {
                        var candIdx = active[a];
                        ConsiderBest(candidates[candIdx].HeadId, candidates[candIdx].Compat,
                            matchedBlocks, lastTs[a],
                            ref bestHeadId, ref bestCompat, ref bestMatched, ref bestLastTs);
                    }
                }
            }

            if (bestMatched == 0 && _evictedEntryCount > 0)
            {
                processed.Clear();
                for (var start = 0; start < candidates.Length; start++)
                {
                    if (processed[start]) continue;
                    var compatKey = candidates[start].Compat.Key;

                    var groupCount = 0;
                    for (var j = start; j < candidates.Length; j++)
                    {
                        if (!processed[j] && string.Equals(candidates[j].Compat.Key, compatKey, StringComparison.Ordinal))
                        {
                            processed[j] = true;
                            active[groupCount++] = j;
                        }
                    }

                    var limit = evictedAt >= 0 ? evictedAt : blockCount;
                    for (var i = 0; i < limit; i++)
                    {
                        if (!_index.TryGetValue((compatKey, blockHashes[i]), out var list))
                            continue;

                        var foundEvicted = false;
                        for (var k = 0; k < list.Count; k++)
                        {
                            var entry = list[k];
                            if (!entry.Evicted) continue;
                            for (var g = 0; g < groupCount; g++)
                            {
                                if (entry.HeadId == candidates[active[g]].HeadId)
                                {
                                    foundEvicted = true;
                                    break;
                                }
                            }
                            if (foundEvicted) break;
                        }

                        if (foundEvicted)
                        {
                            evictedAt = i;
                            break;
                        }
                    }

                    if (evictedAt == 0) break;
                }
            }
        }

        return new PrefixMatchResult(bestHeadId, bestCompat, bestMatched, bestLastTs, evictedAt);
    }

    /// <summary>Mark every block of one Head slot as evicted (suffix must be recomputed).</summary>
    public int EvictSlot(string headId, int slotId)
    {
        var affected = 0;
        lock (_gate)
        {
            if (_slotKeys.TryGetValue((headId, slotId), out var keys))
            {
                foreach (var key in keys)
                {
                    if (!_index.TryGetValue(key, out var list)) continue;
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i].HeadId == headId && list[i].SlotId == slotId && !list[i].Evicted)
                        {
                            list[i] = list[i] with { Evicted = true };
                            affected++;
                            _evictedEntryCount++;
                        }
                    }
                }
            }
        }
        return affected;
    }

    /// <summary>Mark every block of a Head as evicted (e.g. Head heartbeat reports a reboot).</summary>
    public int EvictHead(string headId)
    {
        var affected = 0;
        lock (_gate)
        {
            if (_headSlots.TryGetValue(headId, out var slots))
            {
                foreach (var slotId in slots)
                {
                    if (!_slotKeys.TryGetValue((headId, slotId), out var keys)) continue;
                    foreach (var key in keys)
                    {
                        if (!_index.TryGetValue(key, out var list)) continue;
                        for (var i = 0; i < list.Count; i++)
                        {
                            if (list[i].HeadId == headId && list[i].SlotId == slotId && !list[i].Evicted)
                            {
                                list[i] = list[i] with { Evicted = true };
                                affected++;
                                _evictedEntryCount++;
                            }
                        }
                    }
                }
            }
        }
        return affected;
    }

    public void Clear()
    {
        lock (_gate)
        {
            _index.Clear();
            _slotKeys.Clear();
            _headSlots.Clear();
            _evictedEntryCount = 0;
        }
    }

    private void RecordLocked(CompatTuple compat, ulong blockHash, string headId, int slotId, long timestampMs)
    {
        var key = (compat.Key, blockHash);
        if (!_index.TryGetValue(key, out var list))
            _index[key] = list = new List<PrefixEntry>(_maxEntriesPerBlock);

        RemoveEntriesForSlotLocked(list, headId, slotId);
        list.Add(new PrefixEntry(headId, slotId, timestampMs));
        list.Sort((a, b) => b.TimestampMs.CompareTo(a.TimestampMs));

        var insertedRetained = true;
        if (list.Count > _maxEntriesPerBlock)
        {
            for (var i = _maxEntriesPerBlock; i < list.Count; i++)
            {
                var trimmed = list[i];
                if (trimmed.Evicted)
                    _evictedEntryCount--;
                if (trimmed.HeadId == headId && trimmed.SlotId == slotId)
                    insertedRetained = false;
                RemoveSlotKeyLocked(trimmed.HeadId, trimmed.SlotId, key);
            }
            list.RemoveRange(_maxEntriesPerBlock, list.Count - _maxEntriesPerBlock);
        }

        if (insertedRetained)
            AddSlotKeyLocked(headId, slotId, key);
    }

    private void RemoveEntriesForSlotLocked(List<PrefixEntry> list, string headId, int slotId)
    {
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var entry = list[i];
            if (entry.HeadId == headId && entry.SlotId == slotId)
            {
                if (entry.Evicted)
                    _evictedEntryCount--;
                list.RemoveAt(i);
            }
        }
    }

    private void AddSlotKeyLocked(string headId, int slotId, (string Compat, ulong Hash) key)
    {
        var slot = (headId, slotId);
        if (!_slotKeys.TryGetValue(slot, out var keys))
        {
            keys = new HashSet<(string Compat, ulong Hash)>();
            _slotKeys[slot] = keys;
            if (!_headSlots.TryGetValue(headId, out var slots))
            {
                slots = new HashSet<int>();
                _headSlots[headId] = slots;
            }
            slots.Add(slotId);
        }
        keys.Add(key);
    }

    private void RemoveSlotKeyLocked(string headId, int slotId, (string Compat, ulong Hash) key)
    {
        var slot = (headId, slotId);
        if (_slotKeys.TryGetValue(slot, out var keys))
        {
            keys.Remove(key);
            if (keys.Count == 0)
            {
                _slotKeys.Remove(slot);
                if (_headSlots.TryGetValue(headId, out var slots))
                {
                    slots.Remove(slotId);
                    if (slots.Count == 0)
                        _headSlots.Remove(headId);
                }
            }
        }
    }

    private static void ConsiderBest(
        string headId, CompatTuple compat, int matched, long lastTs,
        ref string? bestHeadId, ref CompatTuple? bestCompat, ref int bestMatched, ref long bestLastTs)
    {
        if (bestHeadId is null
            || matched > bestMatched
            || (matched == bestMatched && lastTs > bestLastTs)
            || (matched == bestMatched && lastTs == bestLastTs
                && string.CompareOrdinal(headId, bestHeadId) < 0))
        {
            bestHeadId = headId;
            bestCompat = compat;
            bestMatched = matched;
            bestLastTs = lastTs;
        }
    }
}
