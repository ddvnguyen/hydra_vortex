using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Hydra.Shared;

namespace Tests.Shared;

public sealed class RpcClientHardeningTests : IAsyncLifetime
{
    private TestRpcServer? _server;
    private Task? _serverTask;

    public async Task InitializeAsync()
    {
        _server = new TestRpcServer(0);
        _serverTask = Task.Run(() => _server.RunAsync(CancellationToken.None));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!_server.IsRunning || _server.Port == 0) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();
        if (_serverTask is not null)
            try { await _serverTask.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
    }

    [Fact]
    public async Task RequestAsync_StalledResponse_AbortsOnEffectiveTimeout_WithCancellationTokenNone()
    {
        Assert.NotNull(_server);
        _server!.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            if (payloadLen > 0)
                await RpcServer.ReadPayloadAsync(reader, payloadLen, ct);
            // Stall forever without writing response header
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        await using var client = new RpcClient("127.0.0.1", _server.Port, requestTimeout: TimeSpan.FromSeconds(30));

        var sw = Stopwatch.StartNew();
        var ex = await Assert.ThrowsAsync<TimeoutException>(() =>
            client.RequestAsync(
                OpCode.EnginePrefill, "stall", ReadOnlyMemory<byte>.Empty, "trace-stall",
                CancellationToken.None,
                requestTimeoutOverride: TimeSpan.FromMilliseconds(250),
                payloadIdleBudget: null));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3),
            $"Expected timeout ~250ms, took {sw.Elapsed}");
        Assert.Contains("EnginePrefill", ex.Message);
    }

    [Fact]
    public async Task RequestChunkedPayloadAsync_StalledResponse_AbortsOnEffectiveTimeout_WithCancellationTokenNone()
    {
        Assert.NotNull(_server);
        _server!.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            if (payloadLen > 0)
                await RpcServer.ReadPayloadAsync(reader, payloadLen, ct);
            // Stall before response header
            await Task.Delay(TimeSpan.FromSeconds(30), ct);
        };

        await using var client = new RpcClient("127.0.0.1", _server.Port, requestTimeout: TimeSpan.FromSeconds(30));

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<TimeoutException>(() =>
            client.RequestChunkedPayloadAsync(
                OpCode.GetChunked, "stall-chunked", ReadOnlyMemory<byte>.Empty, "trace-sc",
                CancellationToken.None,
                onPayloadLen: _ => { },
                onChunk: (_, _) => ValueTask.CompletedTask,
                requestTimeoutOverride: TimeSpan.FromMilliseconds(250),
                payloadIdleBudget: TimeSpan.FromMilliseconds(250)));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3),
            $"Expected chunked timeout ~250ms, took {sw.Elapsed}");
    }

    [Fact]
    public async Task WaitForTurnAsync_Timeout_DoesNotDropActiveLongRequestOrThrowNre()
    {
        Assert.NotNull(_server);
        var inHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _server!.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            var payload = payloadLen > 0 ? await RpcServer.ReadPayloadAsync(reader, payloadLen, ct) : [];
            if (key == "long-prefill")
            {
                inHandler.TrySetResult();
                await releaseHandler.Task.WaitAsync(ct);
            }
            await RpcServer.WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, (ulong)payload.Length, ct);
            await RpcServer.WritePayloadAsync(writer, payload, ct);
        };

        await using var client = new RpcClient("127.0.0.1", _server.Port, requestTimeout: TimeSpan.FromSeconds(5));
        await client.ConnectAsync(CancellationToken.None);

        // Start a long-running request with a generous timeout override (simulating 600s prefill)
        var longTask = client.RequestAsync(
            OpCode.EnginePrefill, "long-prefill", "prefill-ok"u8.ToArray(), "trace-long",
            CancellationToken.None,
            requestTimeoutOverride: TimeSpan.FromSeconds(10),
            payloadIdleBudget: null);

        await inHandler.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Fire a concurrent queued caller with a very short timeout override;
        // it must time out in WaitForTurnAsync WITHOUT dropping the active holder's socket.
        var waiterEx = await Assert.ThrowsAsync<TimeoutException>(() =>
            client.RequestAsync(
                OpCode.NodeHealth, "health", ReadOnlyMemory<byte>.Empty, "trace-health",
                CancellationToken.None,
                requestTimeoutOverride: TimeSpan.FromMilliseconds(150),
                payloadIdleBudget: null));
        Assert.Contains("NodeHealth", waiterEx.Message);

        // Now let the long prefill finish — it must complete cleanly with zero NRE/IOException!
        releaseHandler.TrySetResult();
        var resp = await longTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Equal("prefill-ok"u8.ToArray(), resp.Payload);
    }

    [Fact]
    public async Task DisposeAsync_DuringActiveAndQueuedRequests_NeverThrowsNreOrSyncReleaseOde()
    {
        Assert.NotNull(_server);
        var inHandler = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _server!.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            if (payloadLen > 0)
                await RpcServer.ReadPayloadAsync(reader, payloadLen, ct);
            inHandler.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        };

        var client = new RpcClient("127.0.0.1", _server.Port, requestTimeout: TimeSpan.FromSeconds(10));
        await client.ConnectAsync(CancellationToken.None);

        var activeTask = client.RequestAsync(OpCode.Put, "active", "a"u8.ToArray(), "t1", CancellationToken.None);
        await inHandler.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // Queue several concurrent waiters behind the active request
        var queuedTasks = Enumerable.Range(0, 5)
            .Select(i => client.RequestAsync(OpCode.Stat, $"q-{i}", ReadOnlyMemory<byte>.Empty, $"tq-{i}", CancellationToken.None))
            .ToArray();

        await Task.Delay(50);

        // Dispose concurrently while active request holds _sync and waiters are queued
        await client.DisposeAsync();

        var allTasks = queuedTasks.Prepend(activeTask).ToArray();
        foreach (var task in allTasks)
        {
            var ex = await Assert.ThrowsAnyAsync<Exception>(() => task.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.IsNotType<NullReferenceException>(ex);
            // Any ODE must be for RpcClient (expected on disposal), never SemaphoreSlim from finally { _sync.Release(); }
            if (ex is ObjectDisposedException ode)
                Assert.DoesNotContain("SemaphoreSlim", ode.ObjectName ?? string.Empty);
        }
    }

    [Fact]
    public async Task RequestStreamAsync_FragmentedOneByteTcpReads_ReassemblesFramesCleanly()
    {
        // Use a raw TcpListener to drip-feed 1 byte at a time with flush/delay
        // so TCP splits both the 4-byte token length and token payload across packets.
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var tcp = await listener.AcceptTcpClientAsync();
            tcp.NoDelay = true;
            using var stream = tcp.GetStream();

            // Drain 16B header + 3B key ("tok")
            var reqBuf = new byte[Protocol.REQUEST_HEADER_SIZE + 3];
            var read = 0;
            while (read < reqBuf.Length)
                read += await stream.ReadAsync(reqBuf.AsMemory(read, reqBuf.Length - read));

            // Write 12B OK response header (MetaLen=0, PayloadLen=0 => streaming token mode)
            var respHdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
            Protocol.WriteResponse(respHdr, (byte)StatusCode.Ok, 0, 0);
            await stream.WriteAsync(respHdr);
            await stream.FlushAsync();

            // Build two token frames: "hello" and "world!"
            var tokens = new[] { "hello"u8.ToArray(), "world!"u8.ToArray() };
            foreach (var tok in tokens)
            {
                var frame = new byte[4 + tok.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)tok.Length);
                tok.CopyTo(frame, 4);

                // Send 1 byte at a time to force short reads on both length prefix and body
                for (int i = 0; i < frame.Length; i++)
                {
                    await stream.WriteAsync(frame.AsMemory(i, 1));
                    await stream.FlushAsync();
                    await Task.Delay(2);
                }
            }
            // Close to signal end of stream
            tcp.Client.Shutdown(SocketShutdown.Send);
        });

        try
        {
            await using var client = new RpcClient("127.0.0.1", port, requestTimeout: TimeSpan.FromSeconds(10));
            var received = new List<string>();
            await foreach (var chunk in client.RequestStreamAsync(
                OpCode.EngineDecode, "tok", ReadOnlyMemory<byte>.Empty, "", CancellationToken.None))
            {
                received.Add(Encoding.UTF8.GetString(chunk));
            }

            Assert.Equal(["hello", "world!"], received);
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task RequestStreamAsync_OversizedTokenLen_ThrowsInvalidDataAndDropsConnection()
    {
        Assert.NotNull(_server);
        var server = _server!;
        server.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            await RpcServer.WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, 0, ct);
            var lenBuf = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, RpcClient.MaxStreamTokenLen + 1);
            await RpcServer.WritePayloadAsync(writer, lenBuf, ct);
        };

        await using var client = new RpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.RequestStreamAsync(
                OpCode.EngineDecode, "big-tok", ReadOnlyMemory<byte>.Empty, "t", CancellationToken.None))
            {
            }
        });
        Assert.Contains("out of range", ex.Message);

        // Next request must open a fresh connection
        server.OnHandle = null;
        var before = server.ConnectionCount;
        var resp = await client.RequestAsync(OpCode.Put, "ok", "1"u8.ToArray(), "t2", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        await WaitForFreshConnectionAsync(server, before);
    }

    [Fact]
    public async Task RequestStreamAsync_ErrorResponseWithPayload_DropsDesyncedConnection()
    {
        Assert.NotNull(_server);
        var server = _server!;
        server.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            var meta = "err";
            var extraPayload = "unread-error-body"u8.ToArray();
            await RpcServer.WriteResponseHeaderAsync(writer, (byte)StatusCode.Error,
                (uint)meta.Length, (ulong)extraPayload.Length, ct);
            await RpcServer.WriteMetaAsync(writer, meta, ct);
            await RpcServer.WritePayloadAsync(writer, extraPayload, ct);
        };

        await using var client = new RpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(CancellationToken.None);

        await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in client.RequestStreamAsync(
                OpCode.Get, "err-body", ReadOnlyMemory<byte>.Empty, "t", CancellationToken.None))
            {
            }
        });

        // Connection must have been dropped so unread error payload does not desync next request
        server.OnHandle = null;
        var before = server.ConnectionCount;
        var resp = await client.RequestAsync(OpCode.Put, "after", "ok"u8.ToArray(), "t2", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Equal("ok"u8.ToArray(), resp.Payload);
        await WaitForFreshConnectionAsync(server, before);
    }

    [Fact]
    public async Task RequestChunkedPayloadAsync_CallbackFailure_DropsDesyncedConnection()
    {
        Assert.NotNull(_server);
        var server = _server!;
        server.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            if (payloadLen > 0)
                await RpcServer.ReadPayloadAsync(reader, payloadLen, ct);
            var payload = new byte[128 * 1024];
            await RpcServer.WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, (ulong)payload.Length, ct);
            await RpcServer.WritePayloadAsync(writer, payload, ct);
        };

        await using var client = new RpcClient("127.0.0.1", server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // Non-IOException callback failure (InvalidOperationException)
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.RequestChunkedPayloadAsync(
                OpCode.GetChunked, "k", ReadOnlyMemory<byte>.Empty, "t", CancellationToken.None,
                onPayloadLen: _ => { },
                onChunk: (_, _) => throw new InvalidOperationException("consumer exploded")));

        server.OnHandle = null;
        var before = server.ConnectionCount;
        var resp = await client.RequestAsync(OpCode.Put, "after", "ok"u8.ToArray(), "t2", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Equal("ok"u8.ToArray(), resp.Payload);
        await WaitForFreshConnectionAsync(server, before);
    }

    [Fact]
    public async Task RequestStreamBodyAsync_RewindsSeekableStreamOnRetry()
    {
        Assert.NotNull(_server);
        var server = _server!;
        var attempt = 0;
        byte[]? receivedOnSecond = null;

        server.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            var current = Interlocked.Increment(ref attempt);
            var body = await RpcServer.ReadPayloadAsync(reader, payloadLen, ct);
            if (current == 1)
            {
                // Drop connection on first attempt before replying
                server.CloseAfterHandle = true;
                return;
            }
            server.CloseAfterHandle = false;
            receivedOnSecond = body;
            await RpcServer.WriteResponseHeaderAsync(writer, (byte)StatusCode.Ok, 0, (ulong)body.Length, ct);
            await RpcServer.WritePayloadAsync(writer, body, ct);
        };

        await using var client = new RpcClient("127.0.0.1", server.Port);
        var expected = Encoding.UTF8.GetBytes("seekable-stream-payload-1234567890");
        using var ms = new MemoryStream(expected);

        var resp = await client.RequestStreamBodyAsync(
            OpCode.Put, "rewind-key", ms, expected.Length, "trace-rewind", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Equal(2, attempt);
        Assert.Equal(expected, receivedOnSecond);
        Assert.Equal(expected, resp.Payload);
    }

    private static async Task WaitForFreshConnectionAsync(TestRpcServer server, int before)
    {
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (server.ConnectionCount <= before && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(server.ConnectionCount > before,
            $"expected a fresh connection (before={before}, after={server.ConnectionCount})");
    }
}
