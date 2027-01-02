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
    string? Endpoint = null,
    ulong BootId = 0);

/// <summary>
/// Live Heads. Main is the only dispatcher, so between heartbeats the free-slot
/// count is derived from what Main itself has in flight; otherwise a burst of
/// requests would all see the same stale number and pile onto one Head.
/// </summary>
public sealed class V2HeadRegistry
{
    /// <summary>A Head that misses this window (4 heartbeats) is not routable.</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(20);

    private sealed class State
    {
        public required V2HeadInfo Info;
        public int Capacity;
        public int InFlight;
        public long LastSeen;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, State> _heads = new(StringComparer.Ordinal);

    /// <summary>Raised when an already-known Head re-registers with a different
    /// non-zero BootId (indicating engine/KV state loss).</summary>
    public event Action<string>? HeadRebooted;

    public void Register(V2HeadInfo head)
    {
        if (string.IsNullOrWhiteSpace(head.Id)) throw new ArgumentException("head id is required", nameof(head));
        bool rebooted = false;
        lock (_gate)
        {
            var inFlight = 0;
            if (_heads.TryGetValue(head.Id, out var old))
            {
                inFlight = old.InFlight;
                rebooted = old.Info.BootId != 0 && head.BootId != 0 && old.Info.BootId != head.BootId;
            }
            _heads[head.Id] = new State
            {
                Info = head, InFlight = inFlight, Capacity = head.FreeSlots, LastSeen = Environment.TickCount64,
            };
        }
        if (rebooted)
            HeadRebooted?.Invoke(head.Id);
    }

    public bool Heartbeat(string id, int freeSlots, bool healthy)
    {
        lock (_gate)
        {
            if (!_heads.TryGetValue(id, out var s)) return false;
            s.Info = s.Info with { Healthy = healthy };
            s.Capacity = freeSlots + s.InFlight;
            s.LastSeen = Environment.TickCount64;
            return true;
        }
    }

    /// <summary>Stop routing to a Head until its next heartbeat.</summary>
    public void MarkUnavailable(string id)
    {
        lock (_gate)
            if (_heads.TryGetValue(id, out var s)) s.Info = s.Info with { Healthy = false };
    }

    /// <summary>Count a request against a Head until the returned lease is disposed.</summary>
    public IDisposable BeginDispatch(string id)
    {
        lock (_gate)
        {
            if (!_heads.TryGetValue(id, out var s))
                throw new InvalidOperationException($"V2 Head '{id}' is not registered");
            s.InFlight++;
        }
        return new Lease(this, id);
    }

    /// <summary>True when a live Head is full only because of work Main dispatched.</summary>
    public bool AnyBusy(string engine)
    {
        lock (_gate)
            return _heads.Values.Any(s => s.InFlight > 0 && Project(s) is { Healthy: true, FreeSlots: 0 } h
                && string.Equals(h.Engine, engine, StringComparison.OrdinalIgnoreCase));
    }

    public bool TryGet(string id, out V2HeadInfo head)
    {
        lock (_gate)
        {
            head = _heads.TryGetValue(id, out var s) ? Project(s) : null!;
            return head is not null;
        }
    }

    public IReadOnlyList<V2HeadInfo> Snapshot()
    {
        lock (_gate) return _heads.Values.Select(Project).ToArray();
    }

    public void Unregister(string id)
    {
        lock (_gate) _heads.Remove(id);
    }

    private static V2HeadInfo Project(State s) => s.Info with
    {
        FreeSlots = Math.Max(0, s.Capacity - s.InFlight),
        Healthy = s.Info.Healthy && Environment.TickCount64 - s.LastSeen < (long)StaleAfter.TotalMilliseconds,
    };

    private sealed class Lease(V2HeadRegistry owner, string id) : IDisposable
    {
        private int _done;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (owner._gate)
                if (owner._heads.TryGetValue(id, out var s) && s.InFlight > 0) s.InFlight--;
        }
    }
}
