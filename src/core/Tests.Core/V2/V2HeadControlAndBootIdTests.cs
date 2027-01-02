using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Hydra.Core.V2;
using Hydra.Shared;
using Hydra.Shared.V2;
using Serilog.Core;

namespace Tests.Core.V2;

public sealed class V2HeadControlAndBootIdTests
{
    [Fact]
    public async Task RpcV2HeadControl_CancellingExecStream_SendsOpCodeAbortBeforeClosingSocket()
    {
        var uds = Path.Combine(Path.GetTempPath(), $"v2-abort-test-{Guid.NewGuid():N}.sock");
        if (File.Exists(uds)) File.Delete(uds);

        var events = new ConcurrentQueue<string>();
        var abortReceived = new TaskCompletionSource<ulong>(TaskCreationOptions.RunContinuationsAsynchronously);
        var execAccepted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(uds));
        listener.Listen(8);

        using var serverCts = new CancellationTokenSource();
        var acceptTask = Task.Run(async () =>
        {
            while (!serverCts.IsCancellationRequested)
            {
                Socket s;
                try { s = await listener.AcceptAsync(serverCts.Token); }
                catch { break; }

                _ = Task.Run(async () =>
                {
                    using (s)
                    {
                        var hdr = new byte[Protocol.REQUEST_HEADER_SIZE];
                        var got = 0;
                        while (got < hdr.Length)
                        {
                            var n = await s.ReceiveAsync(hdr.AsMemory(got), SocketFlags.None, serverCts.Token);
                            if (n <= 0) return;
                            got += n;
                        }
                        var req = Protocol.ReadRequest(hdr);
                        var keyBuf = new byte[req.KeyLen];
                        var traceBuf = new byte[req.TraceLen];
                        var payloadBuf = new byte[req.PayloadLen];
                        await ReadExactAsync(s, keyBuf, serverCts.Token);
                        await ReadExactAsync(s, traceBuf, serverCts.Token);
                        await ReadExactAsync(s, payloadBuf, serverCts.Token);

                        if ((OpCode)req.Op == OpCode.ExecRequest)
                        {
                            var meta = Encoding.UTF8.GetBytes("""{"slot_id":0,"cached_tokens":0,"evicted_slot":-1}""");
                            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE + meta.Length];
                            Protocol.WriteResponse(resp.AsSpan(0, Protocol.RESPONSE_HEADER_SIZE), (byte)StatusCode.Ok, (uint)meta.Length, 0);
                            meta.CopyTo(resp, Protocol.RESPONSE_HEADER_SIZE);
                            await s.SendAsync(resp, SocketFlags.None, serverCts.Token);
                            execAccepted.TrySetResult();

                            // Wait for client socket EOF after abort.
                            var drain = new byte[16];
                            try
                            {
                                var n = await s.ReceiveAsync(drain, SocketFlags.None, serverCts.Token);
                                if (n == 0) events.Enqueue("exec_eof");
                            }
                            catch { events.Enqueue("exec_eof"); }
                        }
                        else if ((OpCode)req.Op == OpCode.Abort)
                        {
                            var abort = HydraV2Codec.ReadAbort(payloadBuf);
                            events.Enqueue("abort_received");
                            abortReceived.TrySetResult(abort.RequestId);
                            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE];
                            Protocol.WriteResponse(resp, (byte)StatusCode.Ok, 0, 0);
                            await s.SendAsync(resp, SocketFlags.None, serverCts.Token);
                        }
                    }
                });
            }
        });

        try
        {
            var control = new RpcV2HeadControl();
            var head = new V2HeadInfo("head-abort", "llama-shim", "1", 4, true, SocketPath: uds);
            var compat = CompatTuple.Create("llama-shim", "1", "m", "q4");
            var reqId = "trace-cancel-guid-123";
            using var execCts = new CancellationTokenSource();

            var result = await control.ExecuteAsync(
                new V2ExecRequest(reqId, reqId, head, compat, [1, 2, 3], [100UL], 0, 16, 0f, 1f),
                execCts.Token);
            await execAccepted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            // Cancel while waiting for the first token (prefilling).
            var consumeTask = Task.Run(async () =>
            {
                await foreach (var _ in result.Stream!.WithCancellation(execCts.Token))
                {
                }
            });

            await Task.Delay(50);
            execCts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => consumeTask);

            var abortedId = await abortReceived.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(HydraV2Codec.StableRequestId(reqId), abortedId);
            Assert.Equal("abort_received", events.First());
        }
        finally
        {
            serverCts.Cancel();
            listener.Dispose();
            try { await acceptTask; } catch { }
            try { if (File.Exists(uds)) File.Delete(uds); } catch { }
        }
    }

    [Fact]
    public void V2HeadRegistry_BootIdChange_EvictsPrefixDirectoryForHead()
    {
        var directory = new PrefixDirectory();
        var heads = new V2HeadRegistry();
        var router = new AffinityRouter(directory);
        var control = new FakeHeadControl();
        var template = CompatTuple.Create("llama-shim", "abi1", "model.gguf", "Q4_K_M");
        _ = new V2SchedulerService(new FakeTokenizer(), directory, heads, router, control, Logger.None, template);

        heads.Register(new V2HeadInfo("head-a", "llama-shim", "abi1", 4, true, BootId: 1001));
        directory.BindSlot(template, [11UL, 22UL], "head-a", 0, 1000);
        Assert.Equal(0, directory.EvictedEntryCount);

        // Same BootId re-register does not evict warm prefixes.
        heads.Register(new V2HeadInfo("head-a", "llama-shim", "abi1", 4, true, BootId: 1001));
        Assert.Equal(0, directory.EvictedEntryCount);

        // New BootId (shim restarted) invalidates all prior KV slot assumptions for head-a.
        heads.Register(new V2HeadInfo("head-a", "llama-shim", "abi1", 4, true, BootId: 2002));
        Assert.Equal(2, directory.EvictedEntryCount);
    }

    [Fact]
    public void StableRequestId_NumericAndString_AreDeterministicAndNonZero()
    {
        Assert.Equal(42UL, HydraV2Codec.StableRequestId("42"));
        var a = HydraV2Codec.StableRequestId("abc-trace-1");
        var b = HydraV2Codec.StableRequestId("abc-trace-1");
        var c = HydraV2Codec.StableRequestId("abc-trace-2");
        Assert.NotEqual(0UL, a);
        Assert.Equal(a, b);
        Assert.NotEqual(a, c);
    }

    private static async Task ReadExactAsync(Socket s, byte[] buf, CancellationToken ct)
    {
        var got = 0;
        while (got < buf.Length)
        {
            var n = await s.ReceiveAsync(buf.AsMemory(got), SocketFlags.None, ct);
            if (n <= 0) throw new EndOfStreamException();
            got += n;
        }
    }
}
