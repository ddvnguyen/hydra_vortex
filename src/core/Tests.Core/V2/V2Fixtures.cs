using Hydra.Core.V2;

namespace Tests.Core.V2;

internal sealed class FakeTokenizer : IV2Tokenizer
{
    private readonly int[] _tokens;
    public int CallCount { get; private set; }

    public FakeTokenizer(params int[] tokens) => _tokens = tokens;

    public int[] TokenizeChat(IReadOnlyList<Dictionary<string, object>> messages)
    {
        CallCount++;
        return _tokens.ToArray();
    }

    public string LibraryPath => "fake-vocab-only";
    public void Dispose() { }
}

internal sealed class FakeHeadControl : IV2HeadControl
{
    public int SlotId { get; set; } = 7;
    public int EvictedSlot { get; set; } = -1;
    public string Text { get; set; } = "ok";
    public IAsyncEnumerable<byte[]>? Stream { get; set; }
    public List<V2ExecRequest> Requests { get; } = new();
    public HashSet<string> DownHeads { get; } = new();

    public Task<V2ExecResult> ExecuteAsync(V2ExecRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        if (DownHeads.Contains(request.Head.Id))
            throw new V2HeadUnavailableException($"{request.Head.Id} is down");
        return Task.FromResult(new V2ExecResult(SlotId, 0, Stream, Text, 0, EvictedSlot));
    }

    public Task EvictSlotAsync(V2HeadInfo head, int slotId, CancellationToken ct) => Task.CompletedTask;
}

internal static class V2Fixtures
{
    public static CompatTuple Template(string engine = "strata", string weights = "Qwen3.5-9B-Q4_K_M.gguf") =>
        CompatTuple.Create(engine, "abi1", weights, "Q4_K_M");

    public static V2HeadInfo Head(string id, string engine = "strata", int free = 2, bool healthy = true) =>
        new(id, engine, "abi1", free, healthy, "127.0.0.1", 9501);

    public static int[] Tokens(int count) => Enumerable.Range(1000, count).ToArray();
}
