using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hydra.Core.V2;
using Hydra.Shared;
using Hydra.Shared.V2;
using Serilog;

namespace Tests.Core.V2;

public sealed class V2SchedulerServiceTests
{
    private static readonly ILogger Log = Serilog.Log.ForContext("component", "v2-test");

    private static (V2SchedulerService Scheduler, PrefixDirectory Directory, V2HeadRegistry Heads, FakeHeadControl Control, CompatTuple Template)
        Build(int tokenCount = 300)
    {
        var tokens = V2Fixtures.Tokens(tokenCount);
        var dir = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        heads.Register(V2Fixtures.Head("head-3060"));
        var control = new FakeHeadControl();
        var template = V2Fixtures.Template();
        var scheduler = new V2SchedulerService(new FakeTokenizer(tokens), dir, heads,
            new AffinityRouter(dir), control, Log, template);
        return (scheduler, dir, heads, control, template);
    }

    private static List<Dictionary<string, object>> Messages(string content) =>
        [new Dictionary<string, object> { ["role"] = "user", ["content"] = content }];

    [Fact]
    public async Task MultiTurn_Routes_To_Local_Head_With_Zero_Kv_Through_Main()
    {
        var (scheduler, dir, _, control, _) = Build();
        var request = new Dictionary<string, object>();

        var first = Assert.IsType<Dictionary<string, object>>(
            await scheduler.SubmitAsync(request, Messages("turn 1"), "s-1", 300, 32, null, default));
        Assert.Equal("head-3060", first["head_id"]);
        Assert.Equal(0, first["prefix_blocks_hit"]);
        Assert.Equal(0L, first["kv_bytes_through_main"]);
        Assert.Equal(3, dir.EntryCount);

        var second = Assert.IsType<Dictionary<string, object>>(
            await scheduler.SubmitAsync(request, Messages("turn 2"), "s-1", 300, 32, null, default));
        Assert.Equal("head-3060", second["head_id"]);
        Assert.Equal(3, second["prefix_blocks_hit"]);
        Assert.Equal(300, second["recompute_from_token"]); // clamped to prompt length
        Assert.Equal("prefix_hit", second["route_reason"]);
        Assert.Equal(0L, second["kv_bytes_through_main"]);
        Assert.Equal("head-3060", scheduler.LastDispatchedNode);
        Assert.Equal(3, dir.EntryCount); // no new metadata for already-cached blocks

        Assert.Equal(2, control.Requests.Count);
        Assert.All(control.Requests, r =>
        {
            Assert.Equal(300, r.PromptTokens.Length);
            Assert.Equal(3, r.BlockHashes.Length);
            Assert.Contains(r.RecomputeFromToken, new[] { 0, 300 });
        });
        Assert.Equal(300, control.Requests[1].RecomputeFromToken);
    }

    [Fact]
    public async Task Streaming_Result_Is_An_Async_Enumerable_Of_Bytes()
    {
        var (scheduler, _, _, control, _) = Build();
        control.Stream = OneChunk();
        var request = new Dictionary<string, object> { ["stream"] = true };

        var result = await scheduler.SubmitAsync(request, Messages("hi"), "s-2", 300, 8, null, default);
        var stream = Assert.IsAssignableFrom<IAsyncEnumerable<byte[]>>(result);
        var chunks = new List<string>();
        await foreach (var chunk in stream)
            chunks.Add(Encoding.UTF8.GetString(chunk));
        Assert.All(chunks, c => Assert.StartsWith("data: ", c));
        Assert.Contains(chunks, c => c.Contains("\"content\":\"ok\""));
        Assert.Equal("data: [DONE]\n\n", chunks[^1]);
    }

    [Fact]
    public async Task Evicted_Prefix_Resumes_On_Another_Head_Without_Transferring_Kv()
    {
        var (scheduler, dir, heads, control, template) = Build(384);
        heads.Unregister("head-3060");
        heads.Register(V2Fixtures.Head("head-a", free: 1));
        heads.Register(V2Fixtures.Head("head-b", free: 3));
        var hashes = BlockHashChain.Compute(V2Fixtures.Tokens(384), template.HashSeed);
        dir.Record(template, hashes[0], "head-a", 0, 1);
        dir.Record(template, hashes[1], "head-a", 0, 2);
        dir.Record(template, hashes[2], "head-b", 0, 3);
        dir.EvictSlot("head-b", 0);
        heads.Heartbeat("head-a", 0, true);

        var result = Assert.IsType<Dictionary<string, object>>(
            await scheduler.SubmitAsync(new Dictionary<string, object>(), Messages("hi"),
                "s-3", 384, 8, null, default));

        Assert.Equal("head-b", result["head_id"]);
        Assert.Equal("suffix_recompute", result["route_reason"]);
        Assert.Equal(256, result["recompute_from_token"]);
        Assert.Equal(0L, result["kv_bytes_through_main"]);
        Assert.Equal(256, control.Requests[0].RecomputeFromToken);
    }

    [Fact]
    public async Task Head_Without_An_Engine_Is_Skipped_Until_Its_Next_Heartbeat()
    {
        var (scheduler, _, heads, control, _) = Build();
        heads.Register(V2Fixtures.Head("head-dead", free: 9)); // most free slots, so routed first
        control.DownHeads.Add("head-dead");
        async Task<object> Send() => Assert.IsType<Dictionary<string, object>>(await scheduler.SubmitAsync(
            new Dictionary<string, object>(), Messages("hi"), "s", 300, 8, null, default))["head_id"];

        Assert.Equal("head-3060", await Send());
        Assert.Equal("head-3060", await Send());
        Assert.Single(control.Requests, r => r.Head.Id == "head-dead");

        control.DownHeads.Add("head-3060");
        await Assert.ThrowsAsync<InvalidOperationException>(Send);

        control.DownHeads.Clear();
        heads.Heartbeat("head-dead", 9, true);
        Assert.Equal("head-dead", await Send());
        Assert.All(heads.Snapshot(), h => Assert.Equal(h.Id == "head-dead" ? 9 : 2, h.FreeSlots));
    }

    [Fact]
    public async Task V2_Migration_And_Quant_Swap_Are_Explicitly_Phase_Two()
    {
        var (scheduler, _, _, _, _) = Build();
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            scheduler.MigrateSessionAsync("s", "other", default));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            scheduler.TrySwapQuantAsync("head", "Q4_K_M", ".*", "t", default));
    }

    private static async IAsyncEnumerable<byte[]> OneChunk(
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.Yield();
        ct.ThrowIfCancellationRequested();
        yield return Encoding.UTF8.GetBytes("ok");
    }

    [Fact]
    public async Task Streaming_Sse_Json_Matches_Legacy_Contract_For_Initial_SplitUtf8_Empty_Escaped_And_Usage_Chunks()
    {
        var (scheduler, _, _, control, template) = Build(tokenCount: 300);
        // 4-byte UTF-8 emoji "🚀" = F0 9F 9A 80 split across two token frames, plus empty piece, plus JSON-escaped chars.
        byte[] emoji = Encoding.UTF8.GetBytes("🚀");
        Assert.Equal(4, emoji.Length);
        byte[][] pieces =
        [
            Encoding.UTF8.GetBytes("hello \"world\"\n<tag>&"),
            Array.Empty<byte>(),
            emoji[..2],
            emoji[2..],
        ];
        control.Stream = new SyncByteStream(pieces);

        var request = new Dictionary<string, object> { ["stream"] = true };
        var result = await scheduler.SubmitAsync(request, Messages("hi"), "s-parity", 300, 10, null, default);
        var stream = Assert.IsAssignableFrom<IAsyncEnumerable<byte[]>>(result);

        var chunks = new List<string>();
        await foreach (var chunk in stream)
            chunks.Add(Encoding.UTF8.GetString(chunk));

        // Expect: initial role chunk + 2 emitted content chunks (empty & first half of emoji produce 0 chars) + final usage chunk + [DONE]
        Assert.Equal(5, chunks.Count);
        Assert.Equal("data: [DONE]\n\n", chunks[^1]);

        static JsonElement ParseChunk(string sse)
        {
            Assert.StartsWith("data: ", sse, StringComparison.Ordinal);
            Assert.EndsWith("\n\n", sse, StringComparison.Ordinal);
            return JsonSerializer.Deserialize<JsonElement>(sse[6..^2]);
        }

        var roleChunk = ParseChunk(chunks[0]);
        var id = roleChunk.GetProperty("id").GetString()!;
        var created = roleChunk.GetProperty("created").GetInt64();
        var routeReason = roleChunk.GetProperty("route_reason").GetString()!;

        string ExpectedLegacySse(object choice, object? usage = null)
        {
            var dict = new Dictionary<string, object>
            {
                ["id"] = id,
                ["object"] = "chat.completion.chunk",
                ["created"] = created,
                ["model"] = template.WeightsId,
                ["choices"] = new[] { choice },
                ["head_id"] = "head-3060",
                ["engine"] = "strata",
                ["slot_id"] = control.SlotId,
                ["prefix_blocks_hit"] = 0,
                ["recompute_from_token"] = 0,
                ["route_reason"] = routeReason,
                ["kv_bytes_through_main"] = 0L,
            };
            if (usage is not null)
                dict["usage"] = usage;
            return $"data: {JsonSerializer.Serialize(dict)}\n\n";
        }

        Assert.Equal(
            ExpectedLegacySse(new { index = 0, delta = new { role = "assistant", content = "" }, finish_reason = (string?)null }),
            chunks[0]);
        Assert.Equal(
            ExpectedLegacySse(new { index = 0, delta = new { content = "hello \"world\"\n<tag>&" }, finish_reason = (string?)null }),
            chunks[1]);
        Assert.Equal(
            ExpectedLegacySse(new { index = 0, delta = new { content = "🚀" }, finish_reason = (string?)null }),
            chunks[2]);
        // All 4 input token pieces (including empty byte[] and partial UTF-8 bytes) increment produced/completion_tokens.
        Assert.Equal(
            ExpectedLegacySse(
                new { index = 0, delta = new { }, finish_reason = "stop" },
                new
                {
                    prompt_tokens = 300,
                    completion_tokens = 4,
                    total_tokens = 304,
                    prompt_tokens_details = new { cached_tokens = 0 },
                }),
            chunks[3]);
    }

    [Fact]
    public async Task ReadTokensAsync_RoundTrips_Compact_And_Legacy_Frames_Including_Empty_Tokens()
    {
        byte[][] expected =
        [
            Encoding.UTF8.GetBytes("Hello"),
            Array.Empty<byte>(),
            Encoding.UTF8.GetBytes(" world 🚀"),
        ];

        // Compact framing: [u32 (textLen + 1)][UTF-8 bytes]*, [u32 0]
        var compactWire = BuildCompactWire(expected);
        var compactActual = new List<byte[]>();
        await foreach (var piece in RpcV2HeadControl.ReadTokensAsync(new MemoryStream(compactWire), compactFrames: true, default))
            compactActual.Add(piece);

        Assert.Equal(expected.Length, compactActual.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], compactActual[i]);
        Assert.Same(Array.Empty<byte>(), compactActual[1]);

        // Legacy framing: [u32 (28 + textLen)][28B TokenEventPayload][UTF-8 bytes]*, [u32 0]
        var legacyWire = BuildLegacyWire(expected);
        var legacyActual = new List<byte[]>();
        await foreach (var piece in RpcV2HeadControl.ReadTokensAsync(new MemoryStream(legacyWire), compactFrames: false, default))
            legacyActual.Add(piece);

        Assert.Equal(expected.Length, legacyActual.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], legacyActual[i]);
        Assert.Same(Array.Empty<byte>(), legacyActual[1]);

        // Compact framing saves exactly 28 bytes per token compared to legacy framing.
        Assert.Equal(legacyWire.Length - expected.Length * HydraV2Abi.TokenEventSize, compactWire.Length);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RpcV2HeadControl_ExecuteAsync_Negotiates_Compact_And_Legacy_Token_Frames(bool advertiseCompact)
    {
        byte[][] expected =
        [
            Encoding.UTF8.GetBytes("tok1"),
            Array.Empty<byte>(),
            Encoding.UTF8.GetBytes("tok2"),
        ];

        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            using var stream = client.GetStream();

            var reqHdr = new byte[Protocol.REQUEST_HEADER_SIZE];
            await stream.ReadExactlyAsync(reqHdr);
            var req = Protocol.ReadRequest(reqHdr);
            var rest = new byte[req.KeyLen + req.TraceLen + (int)req.PayloadLen];
            await stream.ReadExactlyAsync(rest);

            string metaJson = advertiseCompact
                ? JsonSerializer.Serialize(new { slot_id = 3, cached_tokens = 12, token_frame = "raw_utf8" })
                : JsonSerializer.Serialize(new { slot_id = 3, cached_tokens = 12 });
            var metaBytes = Encoding.UTF8.GetBytes(metaJson);

            var respHdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
            Protocol.WriteResponse(respHdr, (byte)StatusCode.Ok, (uint)metaBytes.Length, 0);
            await stream.WriteAsync(respHdr);
            await stream.WriteAsync(metaBytes);
            await stream.WriteAsync(advertiseCompact ? BuildCompactWire(expected) : BuildLegacyWire(expected));
            await stream.FlushAsync();
        });

        var control = new RpcV2HeadControl();
        var head = new V2HeadInfo("head-loopback", "llama-shim", "abi1", 1, true, "127.0.0.1", port);
        var execReq = new V2ExecRequest("req-1", "trace-1", head, V2Fixtures.Template("llama-shim"),
            [1, 2, 3], [42UL], 0, 16, 0.0f, 1.0f);

        var result = await control.ExecuteAsync(execReq, default);
        Assert.Equal(3, result.SlotId);
        Assert.Equal(12, result.CachedTokens);

        var actual = new List<byte[]>();
        await foreach (var piece in result.Stream!)
            actual.Add(piece);

        await serverTask;
        Assert.Equal(expected.Length, actual.Count);
        for (int i = 0; i < expected.Length; i++)
            Assert.Equal(expected[i], actual[i]);
    }

    [Fact]
    public async Task Streaming_1000_Tokens_Reduces_PerToken_Allocations_And_WireBytes()
    {
        const int tokenCount = 1_000;
        var pieces = Enumerable.Repeat(Encoding.UTF8.GetBytes("hello"), tokenCount).ToArray();

        // Wire bytes comparison over 1,000 tokens
        var compactWire = BuildCompactWire(pieces);
        var legacyWire = BuildLegacyWire(pieces);
        Assert.Equal(tokenCount * (4 + 5) + 4, compactWire.Length);
        Assert.Equal(tokenCount * (4 + HydraV2Abi.TokenEventSize + 5) + 4, legacyWire.Length);
        Assert.Equal(tokenCount * HydraV2Abi.TokenEventSize, legacyWire.Length - compactWire.Length);

        // Warm up JIT / static caches on a small run first
        var (scheduler, _, _, control, _) = Build(tokenCount: 300);
        control.Stream = new SyncByteStream([Encoding.UTF8.GetBytes("warmup")]);
        var warmupResult = await scheduler.SubmitAsync(
            new Dictionary<string, object> { ["stream"] = true }, Messages("hi"), "s-warm", 300, 10, null, default);
        await foreach (var _ in (IAsyncEnumerable<byte[]>)warmupResult) { }

        // Measure 1,000-token stream allocations on the current thread (SyncByteStream never yields to thread pool)
        control.Stream = new SyncByteStream(pieces);
        var result = await scheduler.SubmitAsync(
            new Dictionary<string, object> { ["stream"] = true }, Messages("hi"), "s-bench", 300, tokenCount + 10, null, default);
        var stream = (IAsyncEnumerable<byte[]>)result;

        long totalOutputBytes = 0;
        int chunkCount = 0;
        long before = GC.GetAllocatedBytesForCurrentThread();
        await foreach (var chunk in stream)
        {
            totalOutputBytes += chunk.Length;
            chunkCount++;
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // 1 role + 1000 token + 1 usage + 1 [DONE]
        Assert.Equal(tokenCount + 3, chunkCount);

        // Each yielded SSE chunk must allocate its output byte[] (~310 bytes).
        // With pooled char[] + reusable Utf8JsonWriter + pre-encoded prefix/suffix,
        // non-output overhead per token should stay tiny (well under 128 B/token vs >1,500 B/token before).
        double overheadPerToken = (double)(allocated - totalOutputBytes) / tokenCount;
        Assert.True(overheadPerToken < 128.0,
            $"Expected per-token non-output allocation overhead < 128 B, got {overheadPerToken:F1} B/token " +
            $"(allocated={allocated}, outputBytes={totalOutputBytes})");
    }

    private static byte[] BuildCompactWire(byte[][] tokens)
    {
        using var ms = new MemoryStream();
        var len = new byte[4];
        foreach (var tok in tokens)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)(tok.Length + 1));
            ms.Write(len);
            ms.Write(tok);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(len, 0u);
        ms.Write(len);
        return ms.ToArray();
    }

    private static byte[] BuildLegacyWire(byte[][] tokens)
    {
        using var ms = new MemoryStream();
        var len = new byte[4];
        var hdr = new byte[HydraV2Abi.TokenEventSize];
        for (int i = 0; i < tokens.Length; i++)
        {
            var tok = tokens[i];
            BinaryPrimitives.WriteUInt32LittleEndian(len, (uint)(HydraV2Abi.TokenEventSize + tok.Length));
            HydraV2Codec.WriteTokenEvent(hdr, new TokenEventPayload(1, (uint)(i + 1), (ulong)(i + 1), -0.5f));
            ms.Write(len);
            ms.Write(hdr);
            ms.Write(tok);
        }
        BinaryPrimitives.WriteUInt32LittleEndian(len, 0u);
        ms.Write(len);
        return ms.ToArray();
    }

    private sealed class SyncByteStream(byte[][] items) : IAsyncEnumerable<byte[]>
    {
        public IAsyncEnumerator<byte[]> GetAsyncEnumerator(CancellationToken cancellationToken = default) =>
            new Enumerator(items, cancellationToken);

        private sealed class Enumerator(byte[][] items, CancellationToken ct) : IAsyncEnumerator<byte[]>
        {
            private int _index = -1;
            public byte[] Current => items[_index];
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public ValueTask<bool> MoveNextAsync()
            {
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult(++_index < items.Length);
            }
        }
    }
}
