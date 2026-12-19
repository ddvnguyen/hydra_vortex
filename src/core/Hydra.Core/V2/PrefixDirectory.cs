namespace Hydra.Core.V2;

/// <summary>One cached block's metadata. No KV bytes, by construction.</summary>
public sealed record PrefixEntry(
    string HeadId, int SlotId, long TimestampMs, bool Evicted = false);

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
    private readonly int _maxEntriesPerBlock;

    public PrefixDirectory(int maxEntriesPerBlock = 4)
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

    public void Record(CompatTuple compat, ulong blockHash, string headId, int slotId, long timestampMs)
    {
        lock (_gate)
        {
            var key = (compat.Key, blockHash);
            if (!_index.TryGetValue(key, out var list))
                _index[key] = list = new List<PrefixEntry>(_maxEntriesPerBlock);

            list.RemoveAll(e => e.HeadId == headId && e.SlotId == slotId);
            list.Add(new PrefixEntry(headId, slotId, timestampMs));
            list.Sort((a, b) => b.TimestampMs.CompareTo(a.TimestampMs));
            if (list.Count > _maxEntriesPerBlock)
                list.RemoveRange(_maxEntriesPerBlock, list.Count - _maxEntriesPerBlock);
        }
    }

    public IReadOnlyList<PrefixEntry> Lookup(CompatTuple compat, ulong blockHash)
    {
        lock (_gate)
            return _index.TryGetValue((compat.Key, blockHash), out var list)
                ? list.ToArray()
                : Array.Empty<PrefixEntry>();
    }

    /// <summary>Mark every block of one Head slot as evicted (suffix must be recomputed).</summary>
    public int EvictSlot(string headId, int slotId)
    {
        var affected = 0;
        lock (_gate)
        {
            foreach (var list in _index.Values)
                for (var i = 0; i < list.Count; i++)
                    if (list[i].HeadId == headId && list[i].SlotId == slotId && !list[i].Evicted)
                    {
                        list[i] = list[i] with { Evicted = true };
                        affected++;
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
            foreach (var list in _index.Values)
                for (var i = 0; i < list.Count; i++)
                    if (list[i].HeadId == headId && !list[i].Evicted)
                    {
                        list[i] = list[i] with { Evicted = true };
                        affected++;
                    }
        }
        return affected;
    }

    public void Clear()
    {
        lock (_gate) _index.Clear();
    }
}
