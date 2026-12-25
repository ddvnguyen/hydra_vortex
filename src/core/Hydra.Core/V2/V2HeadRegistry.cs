using System.Collections.Concurrent;

namespace Hydra.Core.V2;

/// <summary>
/// A Hydra.Head as seen by Hydra Main. Populated by HEAD_REGISTER (0x50) and
/// refreshed by HEAD_HEARTBEAT (0x51) over the POC1-1 binary framing.
/// </summary>
public sealed record V2HeadInfo(
    string Id,
    string Engine,
    string EngineVersion,
    int FreeSlots,
    bool Healthy,
    string? Host = null,
    int RpcPort = 0,
    string? SocketPath = null,
    string? Endpoint = null);

public sealed class V2HeadRegistry
{
    private readonly ConcurrentDictionary<string, V2HeadInfo> _heads = new(StringComparer.Ordinal);

    public void Register(V2HeadInfo head)
    {
        if (string.IsNullOrWhiteSpace(head.Id)) throw new ArgumentException("head id is required", nameof(head));
        _heads[head.Id] = head;
    }

    public void Heartbeat(string id, int freeSlots, bool healthy)
    {
        if (!_heads.TryGetValue(id, out var head)) return;
        _heads[id] = head with { FreeSlots = freeSlots, Healthy = healthy };
    }

    public bool TryGet(string id, out V2HeadInfo head) => _heads.TryGetValue(id, out head!);

    public IReadOnlyList<V2HeadInfo> Snapshot() => _heads.Values.ToArray();

    public void Unregister(string id) => _heads.TryRemove(id, out _);
}
