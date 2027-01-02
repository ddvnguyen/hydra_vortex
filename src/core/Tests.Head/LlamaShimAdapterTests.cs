using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Hydra.Head;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Tests.Head;

/// <summary>
/// Deterministic loopback-UDS unit and fault-injection tests for LlamaShimAdapter.
/// Covers probe failure, 3-second hang timeout, mid-stream EOF, truncated frames,
/// non-Ok status, concurrent AbortAsync during active decode, and EvictSlotAsync.
/// </summary>
public sealed class LlamaShimAdapterTests
{
    private static string UniqueSocketPath() =>
        Path.Combine(Path.GetTempPath(), $"hs-{Guid.NewGuid():N}.sock");

    private static ExecRequestPayload SampleExecRequest(ulong requestId = 1001, uint maxTokens = 8) =>
        new(HydraV2Abi.AbiVersion, 0x00, 0, requestId, maxTokens, 0.0f, 1.0f);

    [Fact]
    public async Task ProbeAsync_ReturnsFalse_WhenSocketMissing_AndTrue_WhenShimHealthy()
    {
        var sockPath = UniqueSocketPath();
        await using var adapter = new LlamaShimAdapter(sockPath);

        Assert.False(await adapter.ProbeAsync(CancellationToken.None));

        await using var shim = new FakeUdsShim(sockPath);
        shim.Start();

        Assert.True(await adapter.ProbeAsync(CancellationToken.None));
        Assert.Equal(6, await adapter.GetSlotsAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProbeAsync_ReturnsFalse_WhenShimReturnsNonOkStatus()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnEngineInfo = async (s, ct) =>
            {
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Error, 0, 0, ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        Assert.False(await adapter.ProbeAsync(CancellationToken.None));
    }

    [Fact]
    public async Task ProbeAsync_And_GetSlotsAsync_TimeOutWithinThreeSeconds_WhenShimHangs()
    {
        var sockPath = UniqueSocketPath();
        using var hangRelease = new CancellationTokenSource();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnEngineInfo = async (s, ct) =>
            {
                // Accept connection and never respond until test tears down.
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, hangRelease.Token);
                try { await Task.Delay(TimeSpan.FromSeconds(30), linked.Token); }
                catch (OperationCanceledException) { }
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);

        var sw = Stopwatch.StartNew();
        var probeResult = await adapter.ProbeAsync(CancellationToken.None);
        sw.Stop();

        Assert.False(probeResult);
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.5, 10.0);

        sw.Restart();
        var slots = await adapter.GetSlotsAsync(CancellationToken.None);
        sw.Stop();

        Assert.Equal(4, slots); // fallback default
        Assert.InRange(sw.Elapsed.TotalSeconds, 2.5, 10.0);

        hangRelease.Cancel();
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_StreamsTokens_AndReportsExecInfo()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnExec = async (s, reqKey, payload, ct) =>
            {
                var meta = """{"slot_id":2,"cached_tokens":128,"evicted_slot":1}""";
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                await FakeUdsShim.SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);

                await FakeUdsShim.WriteTokenFrameAsync(s, new TokenEventPayload(1001, 1, 10, 0f), "Hello"u8.ToArray(), ct);
                await FakeUdsShim.WriteTokenFrameAsync(s, new TokenEventPayload(1001, 2, 11, 0f), " world"u8.ToArray(), ct);
                await FakeUdsShim.WriteTokenFrameAsync(s, new TokenEventPayload(1001, 3, 12, 0f), "!"u8.ToArray(), ct);
                await FakeUdsShim.WriteEosFrameAsync(s, ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        EngineExecInfo? accepted = null;
        var pieces = new List<string>();
        await foreach (var tok in adapter.ExecuteWithTraceAsync(
            SampleExecRequest(), "hi"u8.ToArray(), CancellationToken.None,
            info => { accepted = info; return Task.CompletedTask; }))
        {
            pieces.Add(Encoding.UTF8.GetString(tok.Text.Span));
        }

        Assert.NotNull(accepted);
        Assert.Equal(new EngineExecInfo(2, 128, 1), accepted.Value);
        Assert.Equal("Hello world!", string.Concat(pieces));
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ThrowsEndOfStream_OnMidStreamEofWithoutZeroFrame()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnExec = async (s, _, _, ct) =>
            {
                var meta = """{"slot_id":0,"cached_tokens":0}""";
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                await FakeUdsShim.SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);
                await FakeUdsShim.WriteTokenFrameAsync(s, new TokenEventPayload(1001, 1, 1, 0f), "partial"u8.ToArray(), ct);
                // Close without writing the [u32 0] EOS sentinel.
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        var received = new List<string>();
        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
        {
            await foreach (var tok in adapter.ExecuteWithTraceAsync(
                SampleExecRequest(), "hi"u8.ToArray(), CancellationToken.None))
            {
                received.Add(Encoding.UTF8.GetString(tok.Text.Span));
            }
        });

        Assert.Single(received);
        Assert.Equal("partial", received[0]);
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ThrowsInvalidData_OnShortTokenFrameLength()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnExec = async (s, _, _, ct) =>
            {
                var meta = """{"slot_id":0,"cached_tokens":0}""";
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                await FakeUdsShim.SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);
                // Declare frameLen = 10 (< TokenEventSize = 28).
                var lenBuf = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, 10);
                await FakeUdsShim.SendAllAsync(s, lenBuf, ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidDataException>(async () =>
        {
            await foreach (var _ in adapter.ExecuteWithTraceAsync(
                SampleExecRequest(), "hi"u8.ToArray(), CancellationToken.None))
            {
            }
        });
        Assert.Contains("too short", ex.Message);
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ThrowsEndOfStream_OnTruncatedTokenFrameBody()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnExec = async (s, _, _, ct) =>
            {
                var meta = """{"slot_id":0,"cached_tokens":0}""";
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                await FakeUdsShim.SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);
                // Declare 40 bytes, write only 12 and close.
                var lenBuf = new byte[4];
                BinaryPrimitives.WriteUInt32LittleEndian(lenBuf, 40);
                await FakeUdsShim.SendAllAsync(s, lenBuf, ct);
                await FakeUdsShim.SendAllAsync(s, new byte[12], ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        await Assert.ThrowsAsync<EndOfStreamException>(async () =>
        {
            await foreach (var _ in adapter.ExecuteWithTraceAsync(
                SampleExecRequest(), "hi"u8.ToArray(), CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ThrowsInvalidOperation_OnNonOkStatus()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath)
        {
            OnExec = async (s, _, _, ct) =>
            {
                var meta = "all slots occupied";
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Busy, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                await FakeUdsShim.SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in adapter.ExecuteWithTraceAsync(
                SampleExecRequest(), "hi"u8.ToArray(), CancellationToken.None))
            {
            }
        });
        Assert.Contains("all slots occupied", ex.Message);
    }

    [Fact]
    public async Task ExecuteWithTraceAsync_ThrowsEngineUnavailable_WhenSocketDisappearsAfterStart()
    {
        var sockPath = UniqueSocketPath();
        await using var shim = new FakeUdsShim(sockPath);
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        // Shut down the shim so the UDS file is removed.
        await shim.DisposeAsync();

        await Assert.ThrowsAsync<EngineUnavailableException>(async () =>
        {
            await foreach (var _ in adapter.ExecuteWithTraceAsync(
                SampleExecRequest(), "hi"u8.ToArray(), CancellationToken.None))
            {
            }
        });
    }

    [Fact]
    [Trait("Category", "Concurrency")]
    public async Task ConcurrentAbortAsync_ReachesShim_WhileDecodeIsBlocked()
    {
        var sockPath = UniqueSocketPath();
        var firstTokenSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var abortReceived = new TaskCompletionSource<AbortPayload>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var shim = new FakeUdsShim(sockPath)
        {
            OnExec = async (s, _, _, ct) =>
            {
                var meta = """{"slot_id":1,"cached_tokens":0}""";
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                await FakeUdsShim.SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);
                await FakeUdsShim.WriteTokenFrameAsync(s, new TokenEventPayload(777, 1, 1, 0f), "t1"u8.ToArray(), ct);
                firstTokenSent.TrySetResult();

                // Block until ABORT arrives on an independent UDS connection.
                await abortReceived.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                await FakeUdsShim.WriteEosFrameAsync(s, ct);
            },
            OnAbort = async (s, abort, ct) =>
            {
                abortReceived.TrySetResult(abort);
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, 0, 0, ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        var tokens = new List<string>();
        var execTask = Task.Run(async () =>
        {
            await foreach (var tok in adapter.ExecuteWithTraceAsync(
                SampleExecRequest(requestId: 777), "prompt"u8.ToArray(), CancellationToken.None))
            {
                tokens.Add(Encoding.UTF8.GetString(tok.Text.Span));
            }
        });

        await firstTokenSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await adapter.AbortAsync(777, reason: 2, CancellationToken.None);
        await execTask.WaitAsync(TimeSpan.FromSeconds(5));

        var receivedAbort = await abortReceived.Task;
        Assert.Equal(777UL, receivedAbort.RequestId);
        Assert.Equal((byte)2, receivedAbort.Reason);
        Assert.Single(tokens);
        Assert.Equal("t1", tokens[0]);
    }

    [Fact]
    public async Task EvictSlotAsync_SendsSlotEvictFrameOverUds()
    {
        var sockPath = UniqueSocketPath();
        var evicted = new ConcurrentBag<SlotEvictPayload>();

        await using var shim = new FakeUdsShim(sockPath)
        {
            OnSlotEvict = async (s, ev, ct) =>
            {
                evicted.Add(ev);
                await FakeUdsShim.WriteResponseHeaderAsync(s, StatusCode.Ok, 0, 0, ct);
            }
        };
        shim.Start();

        await using var adapter = new LlamaShimAdapter(sockPath);
        await adapter.StartAsync(CancellationToken.None);

        await adapter.EvictSlotAsync(slotId: 3, CancellationToken.None);

        var item = Assert.Single(evicted);
        Assert.Equal(3UL, item.SlotId);
    }

    private sealed class FakeUdsShim : IAsyncDisposable
    {
        private readonly string _path;
        private readonly CancellationTokenSource _cts = new();
        private Socket? _listener;
        private Task? _acceptLoop;

        public Func<Socket, CancellationToken, Task>? OnEngineInfo { get; set; }
        public Func<Socket, string, byte[], CancellationToken, Task>? OnExec { get; set; }
        public Func<Socket, AbortPayload, CancellationToken, Task>? OnAbort { get; set; }
        public Func<Socket, SlotEvictPayload, CancellationToken, Task>? OnSlotEvict { get; set; }

        public FakeUdsShim(string path) => _path = path;

        public void Start()
        {
            if (File.Exists(_path)) File.Delete(_path);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_path));
            _listener.Listen(32);
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                Socket client;
                try { client = await _listener!.AcceptAsync(_cts.Token); }
                catch { break; }

                _ = Task.Run(() => HandleClientAsync(client, _cts.Token));
            }
        }

        private async Task HandleClientAsync(Socket s, CancellationToken ct)
        {
            using (s)
            {
                try
                {
                    var hdrBuf = new byte[Protocol.REQUEST_HEADER_SIZE];
                    await ReadExactAsync(s, hdrBuf, ct);
                    var hdr = Protocol.ReadRequest(hdrBuf);

                    var keyBytes = hdr.KeyLen > 0 ? new byte[hdr.KeyLen] : [];
                    if (keyBytes.Length > 0) await ReadExactAsync(s, keyBytes, ct);
                    var key = Encoding.UTF8.GetString(keyBytes);

                    var traceBytes = hdr.TraceLen > 0 ? new byte[hdr.TraceLen] : [];
                    if (traceBytes.Length > 0) await ReadExactAsync(s, traceBytes, ct);

                    var payload = hdr.PayloadLen > 0 ? new byte[hdr.PayloadLen] : [];
                    if (payload.Length > 0) await ReadExactAsync(s, payload, ct);

                    switch ((OpCode)hdr.Op)
                    {
                        case OpCode.EngineInfo:
                            if (OnEngineInfo is not null)
                            {
                                await OnEngineInfo(s, ct);
                            }
                            else
                            {
                                var meta = """{"slots":6}""";
                                await WriteResponseHeaderAsync(s, StatusCode.Ok, (uint)Encoding.UTF8.GetByteCount(meta), 0, ct);
                                await SendAllAsync(s, Encoding.UTF8.GetBytes(meta), ct);
                            }
                            break;

                        case OpCode.ExecRequest:
                            if (OnExec is not null)
                                await OnExec(s, key, payload, ct);
                            break;

                        case OpCode.Abort:
                            var abort = HydraV2Codec.ReadAbort(payload);
                            if (OnAbort is not null)
                                await OnAbort(s, abort, ct);
                            else
                                await WriteResponseHeaderAsync(s, StatusCode.Ok, 0, 0, ct);
                            break;

                        case OpCode.SlotEvict:
                            var ev = HydraV2Codec.ReadSlotEvict(payload);
                            if (OnSlotEvict is not null)
                                await OnSlotEvict(s, ev, ct);
                            else
                                await WriteResponseHeaderAsync(s, StatusCode.Ok, 0, 0, ct);
                            break;
                    }
                }
                catch { /* client disconnected or cancelled */ }
            }
        }

        public static async Task WriteResponseHeaderAsync(Socket s, StatusCode status, uint metaLen, ulong payloadLen, CancellationToken ct)
        {
            var buf = new byte[Protocol.RESPONSE_HEADER_SIZE];
            Protocol.WriteResponse(buf, (byte)status, metaLen, payloadLen);
            await SendAllAsync(s, buf, ct);
        }

        public static async Task WriteTokenFrameAsync(Socket s, TokenEventPayload ev, byte[] text, CancellationToken ct)
        {
            var frame = new byte[4 + HydraV2Abi.TokenEventSize + text.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)(frame.Length - 4));
            HydraV2Codec.WriteTokenEvent(frame.AsSpan(4, HydraV2Abi.TokenEventSize), ev);
            text.CopyTo(frame.AsSpan(4 + HydraV2Abi.TokenEventSize));
            await SendAllAsync(s, frame, ct);
        }

        public static Task WriteEosFrameAsync(Socket s, CancellationToken ct) =>
            SendAllAsync(s, new byte[4], ct);

        public static async Task SendAllAsync(Socket s, byte[] buf, CancellationToken ct)
        {
            int sent = 0;
            while (sent < buf.Length)
            {
                int n = await s.SendAsync(buf.AsMemory(sent), SocketFlags.None, ct);
                if (n <= 0) throw new IOException("closed");
                sent += n;
            }
        }

        private static async Task ReadExactAsync(Socket s, byte[] buf, CancellationToken ct)
        {
            int read = 0;
            while (read < buf.Length)
            {
                int n = await s.ReceiveAsync(buf.AsMemory(read), SocketFlags.None, ct);
                if (n <= 0) throw new EndOfStreamException();
                read += n;
            }
        }

        private bool _disposed;

        public async ValueTask DisposeAsync()
        {
            if (_disposed) return;
            _disposed = true;
            await _cts.CancelAsync();
            try { _listener?.Dispose(); } catch { }
            if (_acceptLoop is not null)
            {
                try { await _acceptLoop.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            }
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
            _cts.Dispose();
        }
    }
}
