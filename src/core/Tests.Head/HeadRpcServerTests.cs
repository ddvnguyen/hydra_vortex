using System.Buffers.Binary;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hydra.Head;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Tests.Head;

/// <summary>
/// Direct unit and fault-injection tests for internal HeadRpcServer:
///   - Pre-accept EngineUnavailableException returns StatusCode.Busy (safe to fail over)
///   - Pre-accept generic exception returns StatusCode.Error
///   - Mid-stream failure closes socket without zero EOS frame
///   - SLOT_EVICT and ABORT forward to adapter and reject malformed payloads
/// </summary>
public sealed class HeadRpcServerTests
{
    private static async Task<(HeadRpcServer Server, HydraHeadWorker Worker, Task RunTask)> StartServerAsync(
        ITokenTraceAdapter adapter)
    {
        var worker = new HydraHeadWorker(
            "127.0.0.1", 0, "/unused/shim.sock", "127.0.0.1:0",
            headId: "head-rpc-test", maxConcurrentSlots: 4, engineAdapter: adapter);
        var server = new HeadRpcServer(worker, "127.0.0.1", 0);
        var runTask = server.RunAsync(CancellationToken.None);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!server.IsRunning && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(server.IsRunning);
        return (server, worker, runTask);
    }

    private static byte[] BuildExecRequestFrame(string key, string jsonBody)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
        var payload = Encoding.UTF8.GetBytes(jsonBody);
        var buf = new byte[Protocol.REQUEST_HEADER_SIZE + keyBytes.Length + payload.Length];
        Protocol.WriteRequest(buf, Protocol.CreateRequestHeader(
            OpCode.ExecRequest, (ushort)keyBytes.Length, (ulong)payload.Length, 0));
        keyBytes.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE);
        payload.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE + keyBytes.Length);
        return buf;
    }

    [Fact]
    public async Task ExecRequest_PreAcceptEngineUnavailable_ReturnsBusyStatus()
    {
        var adapter = new ScriptedAdapter
        {
            StreamFactory = (_, _, _, _) => ThrowBeforeAcceptAsync(new EngineUnavailableException("shim unreachable"))
        };
        var (server, worker, _) = await StartServerAsync(adapter);
        await using var _s = server;
        await using var _w = worker;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.Port);
        await using var stream = tcp.GetStream();

        var req = BuildExecRequestFrame("req-busy", """{"tokens":[1,2,3],"max_tokens":4}""");
        await stream.WriteAsync(req);

        var hdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
        await stream.ReadExactlyAsync(hdr);
        var resp = Protocol.ReadResponse(hdr);
        var metaBuf = new byte[resp.MetaLen];
        await stream.ReadExactlyAsync(metaBuf);

        Assert.Equal((byte)StatusCode.Busy, resp.Status);
        Assert.Contains("shim unreachable", Encoding.UTF8.GetString(metaBuf));
    }

    [Fact]
    public async Task ExecRequest_PreAcceptGenericFailure_ReturnsErrorStatus()
    {
        var adapter = new ScriptedAdapter
        {
            StreamFactory = (_, _, _, _) => ThrowBeforeAcceptAsync(new InvalidOperationException("bad state"))
        };
        var (server, worker, _) = await StartServerAsync(adapter);
        await using var _s = server;
        await using var _w = worker;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.Port);
        await using var stream = tcp.GetStream();

        var req = BuildExecRequestFrame("req-err", """{"prompt":"hello","max_tokens":4}""");
        await stream.WriteAsync(req);

        var hdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
        await stream.ReadExactlyAsync(hdr);
        var resp = Protocol.ReadResponse(hdr);
        var metaBuf = new byte[resp.MetaLen];
        await stream.ReadExactlyAsync(metaBuf);

        Assert.Equal((byte)StatusCode.Error, resp.Status);
        Assert.Contains("bad state", Encoding.UTF8.GetString(metaBuf));
    }

    [Fact]
    public async Task ExecRequest_MidStreamFailure_ClosesSocketWithoutZeroFrame()
    {
        var adapter = new ScriptedAdapter
        {
            StreamFactory = (exec, _, onAccepted, ct) => YieldOneThenThrowAsync(exec, onAccepted, ct)
        };
        var (server, worker, _) = await StartServerAsync(adapter);
        await using var _s = server;
        await using var _w = worker;

        using var tcp = new TcpClient();
        await tcp.ConnectAsync("127.0.0.1", server.Port);
        await using var stream = tcp.GetStream();

        var req = BuildExecRequestFrame("req-mid", """{"tokens":[10,20],"max_tokens":4}""");
        await stream.WriteAsync(req);

        var hdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
        await stream.ReadExactlyAsync(hdr);
        var resp = Protocol.ReadResponse(hdr);
        Assert.Equal((byte)StatusCode.Ok, resp.Status);

        var metaBuf = new byte[resp.MetaLen];
        await stream.ReadExactlyAsync(metaBuf);
        using var meta = JsonDocument.Parse(metaBuf);
        Assert.Equal(3, meta.RootElement.GetProperty("slot_id").GetInt32());

        // First token frame arrives cleanly.
        var lenBuf = new byte[4];
        await stream.ReadExactlyAsync(lenBuf);
        var frameLen = BinaryPrimitives.ReadUInt32LittleEndian(lenBuf);
        Assert.True(frameLen > HydraV2Abi.TokenEventSize);
        var frame = new byte[frameLen];
        await stream.ReadExactlyAsync(frame);
        Assert.Equal("tok1", Encoding.UTF8.GetString(frame.AsSpan(HydraV2Abi.TokenEventSize)));

        // Next read hits EOF (socket closed without [u32 0] EOS sentinel).
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
            await stream.ReadExactlyAsync(lenBuf));
    }

    [Fact]
    public async Task SlotEvict_And_Abort_ForwardToAdapter_AndRejectBadPayloadLength()
    {
        var adapter = new HydraHeadWorkerTests.FakeTokenTraceAdapter();
        var (server, worker, _) = await StartServerAsync(adapter);
        await using var _s = server;
        await using var _w = worker;

        await using var client = new RpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var evictBuf = new byte[HydraV2Abi.SlotEvictSize];
        HydraV2Codec.WriteSlotEvict(evictBuf, new SlotEvictPayload(5, 0, 1));
        var evResp = await client.RequestAsync(OpCode.SlotEvict, "5", evictBuf, "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, evResp.Status);
        Assert.Contains(5, adapter.EvictedSlots);

        var abortBuf = new byte[HydraV2Abi.AbortSize];
        HydraV2Codec.WriteAbort(abortBuf, new AbortPayload(999, 3));
        var abResp = await client.RequestAsync(OpCode.Abort, "999", abortBuf, "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, abResp.Status);
        Assert.Contains((999UL, (byte)3), adapter.Aborts);

        // Malformed payload lengths return BadRequest.
        var badEvict = await client.RequestAsync(OpCode.SlotEvict, "5", new byte[3], "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.BadRequest, badEvict.Status);

        var badAbort = await client.RequestAsync(OpCode.Abort, "999", new byte[2], "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.BadRequest, badAbort.Status);
    }

    private static async IAsyncEnumerable<EngineToken> ThrowBeforeAcceptAsync(Exception ex)
    {
        await Task.Yield();
        throw ex;
#pragma warning disable CS0162
        yield break;
#pragma warning restore CS0162
    }

    private static async IAsyncEnumerable<EngineToken> YieldOneThenThrowAsync(
        ExecRequestPayload exec, Func<EngineExecInfo, Task>? onAccepted,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (onAccepted is not null)
            await onAccepted(new EngineExecInfo(SlotId: 3, CachedTokens: 16));
        yield return new EngineToken(new TokenEventPayload(exec.PromptHash, 1, 1, 0f), "tok1"u8.ToArray());
        await Task.Yield();
        throw new IOException("mid-stream shim crash");
    }

    private sealed class ScriptedAdapter : ITokenTraceAdapter
    {
        public bool IsHealthy => true;
        public Func<ExecRequestPayload, ReadOnlyMemory<byte>, Func<EngineExecInfo, Task>?, CancellationToken, IAsyncEnumerable<EngineToken>>? StreamFactory { get; set; }

        public Task StartAsync(CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ProbeAsync(CancellationToken ct) => Task.FromResult(true);
        public Task AbortAsync(ulong requestId, byte reason, CancellationToken ct) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public IAsyncEnumerable<TokenEventPayload> ExecuteAsync(ExecRequestPayload request, string prompt, CancellationToken ct)
            => throw new NotSupportedException();

        public IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
            ExecRequestPayload request, ReadOnlyMemory<byte> trace, CancellationToken ct,
            Func<EngineExecInfo, Task>? onAccepted = null) =>
            StreamFactory!(request, trace, onAccepted, ct);
    }
}
