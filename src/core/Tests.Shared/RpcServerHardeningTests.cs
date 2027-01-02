using System.Diagnostics;
using System.IO.Pipelines;
using System.Net.Sockets;
using System.Text;
using Hydra.Shared;

namespace Tests.Shared;

public sealed class RpcServerHardeningTests
{
    private sealed class ExposingRpcServer : RpcServer
    {
        public ExposingRpcServer() : base("127.0.0.1", 0) { }

        public static Task<string> ReadStringPublicAsync(PipeReader reader, int length, CancellationToken ct)
            => ReadStringAsync(reader, length, ct);

        protected override Task HandleAsync(
            OpCode op, string key, string traceId, long payloadLen,
            PipeReader reader, PipeWriter writer, TcpClient client, CancellationToken ct)
            => Task.CompletedTask;
    }

    [Fact]
    public async Task DisposeAsync_UnderConcurrentAcceptAndDisconnectChurn_CompletesCleanly()
    {
        var server = new TestRpcServer(0);
        var serverTask = Task.Run(() => server.RunAsync(CancellationToken.None));

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!server.IsRunning || server.Port == 0) && DateTime.UtcNow < deadline)
            await Task.Delay(10);
        Assert.True(server.IsRunning);

        using var churnCts = new CancellationTokenSource();
        var churnTasks = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while (!churnCts.IsCancellationRequested)
            {
                try
                {
                    using var tcp = new TcpClient();
                    await tcp.ConnectAsync("127.0.0.1", server.Port, churnCts.Token);
                    var stream = tcp.GetStream();
                    // Immediately disconnect or send a partial header to churn _connections
                    await stream.WriteAsync(new byte[] { 0x59, 0x48 }, churnCts.Token);
                }
                catch
                {
                    // Expected once server stops
                }
            }
        })).ToArray();

        await Task.Delay(150);

        // DisposeAsync must not throw InvalidOperationException (unlocked _connections enumeration)
        // or uncaught TaskCanceledException.
        await server.DisposeAsync();
        await churnCts.CancelAsync();
        await Task.WhenAll(churnTasks);
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.False(server.IsRunning);
    }

    [Fact]
    public async Task DisposeAsync_WithSlowHandler_HandlesDrainTimeoutCleanly()
    {
        // Note: DisposeAsync uses a 5-second drain timeout; verify it completes without
        // throwing TaskCanceledException when a handler ignores cancellation briefly.
        // We cancel via a custom server whose handler finishes promptly on stop, AND
        // verify double-DisposeAsync is idempotent.
        var server = new TestRpcServer(0);
        var handlerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnHandle = async (op, key, traceId, payloadLen, reader, writer, ct) =>
        {
            handlerEntered.TrySetResult();
            await Task.Delay(TimeSpan.FromSeconds(10), ct);
        };

        var serverTask = Task.Run(() => server.RunAsync(CancellationToken.None));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!server.IsRunning || server.Port == 0) && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        await using var client = new RpcClient("127.0.0.1", server.Port);
        var reqTask = client.RequestAsync(OpCode.Stat, "slow", ReadOnlyMemory<byte>.Empty, "t", CancellationToken.None);
        await handlerEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

        await server.DisposeAsync();
        await server.DisposeAsync(); // idempotent
        await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(server.IsRunning);

        await Assert.ThrowsAnyAsync<Exception>(() => reqTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RunAsync_AfterDispose_DoesNotBindOrSetIsRunning()
    {
        var server = new TestRpcServer(0);
        await server.DisposeAsync();

        await server.RunAsync(CancellationToken.None);

        Assert.False(server.IsRunning);
        Assert.Equal(0, server.Port);
    }

    [Fact]
    public async Task ReadPayloadAsync_TruncatedStream_ThrowsEndOfStreamImmediatelyWithoutCpuSpin()
    {
        var pipe = new Pipe();
        // Write only 5 bytes when 100 are expected, then complete the writer (EOF)
        await pipe.Writer.WriteAsync(new byte[] { 1, 2, 3, 4, 5 });
        await pipe.Writer.CompleteAsync();

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            RpcServer.ReadPayloadAsync(pipe.Reader, 100, CancellationToken.None));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1),
            $"ReadPayloadAsync took {sw.Elapsed}, expected immediate EndOfStreamException");
        await pipe.Reader.CompleteAsync();
    }

    [Fact]
    public async Task ReadStringAsync_TruncatedStream_ThrowsEndOfStreamImmediately()
    {
        var pipe = new Pipe();
        await pipe.Writer.WriteAsync("abc"u8.ToArray());
        await pipe.Writer.CompleteAsync();

        var sw = Stopwatch.StartNew();
        await Assert.ThrowsAsync<EndOfStreamException>(() =>
            ExposingRpcServer.ReadStringPublicAsync(pipe.Reader, 10, CancellationToken.None));
        sw.Stop();

        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(1),
            $"ReadStringAsync took {sw.Elapsed}, expected immediate EndOfStreamException");
        await pipe.Reader.CompleteAsync();
    }

    [Fact]
    public async Task Server_TruncatedHeaderStringAndPayload_ExitsHandlerImmediately()
    {
        var server = new TestRpcServer(0);
        var serverTask = Task.Run(() => server.RunAsync(CancellationToken.None));
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while ((!server.IsRunning || server.Port == 0) && DateTime.UtcNow < deadline)
            await Task.Delay(10);

        try
        {
            // 1. Truncated header (only 6 of 16 bytes)
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync("127.0.0.1", server.Port);
                var s = tcp.GetStream();
                await s.WriteAsync(new byte[6]);
                tcp.Client.Shutdown(SocketShutdown.Send);
                var buf = new byte[1];
                var read = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(0, read);
            }

            // 2. Truncated key string (header declares KeyLen=20, only 4 bytes sent)
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync("127.0.0.1", server.Port);
                var s = tcp.GetStream();
                var header = Protocol.CreateRequestHeader(OpCode.Put, keyLen: 20, payloadLen: 0, traceLen: 0);
                var hdrBuf = new byte[Protocol.REQUEST_HEADER_SIZE];
                Protocol.WriteRequest(hdrBuf, header);
                await s.WriteAsync(hdrBuf);
                await s.WriteAsync("part"u8.ToArray());
                tcp.Client.Shutdown(SocketShutdown.Send);
                var buf = new byte[1];
                var read = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(0, read);
            }

            // 3. Truncated payload (header declares PayloadLen=1000, only 10 bytes sent)
            using (var tcp = new TcpClient())
            {
                await tcp.ConnectAsync("127.0.0.1", server.Port);
                var s = tcp.GetStream();
                var keyBytes = "k"u8.ToArray();
                var header = Protocol.CreateRequestHeader(OpCode.Put, keyLen: (ushort)keyBytes.Length, payloadLen: 1000, traceLen: 0);
                var hdrBuf = new byte[Protocol.REQUEST_HEADER_SIZE];
                Protocol.WriteRequest(hdrBuf, header);
                await s.WriteAsync(hdrBuf);
                await s.WriteAsync(keyBytes);
                await s.WriteAsync(new byte[10]);
                tcp.Client.Shutdown(SocketShutdown.Send);
                var buf = new byte[1];
                var read = await s.ReadAsync(buf).AsTask().WaitAsync(TimeSpan.FromSeconds(2));
                Assert.Equal(0, read);
            }

            // Server must still be completely healthy and responsive afterward
            await using var healthyClient = new RpcClient("127.0.0.1", server.Port);
            var resp = await healthyClient.RequestAsync(OpCode.Put, "ok", "hi"u8.ToArray(), "t", CancellationToken.None);
            Assert.Equal((byte)StatusCode.Ok, resp.Status);
            Assert.Equal("hi"u8.ToArray(), resp.Payload);
        }
        finally
        {
            await server.DisposeAsync();
            await serverTask.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
