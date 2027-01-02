using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>
/// Engine adapter for llama-shim: speaks the Hydra V2 wire protocol (Magic 0x4859)
/// over a Unix Domain Socket. Sends EXEC_REQUEST (0x53) with either UTF-8 prompt
/// text or binary prompt token IDs in the trace field, reads the 12B response
/// header, then streams token frames [u32 frameLen][28B TokenEventPayload + UTF-8
/// text] until frameLen=0.
///
/// Concurrency model: each ExecuteWithTraceAsync call opens its OWN short-lived UDS
/// connection (the shim spawns one handle_client thread per accepted connection and
/// serializes decode work through an engine mutex). AbortAsync likewise opens a
/// separate connection so the 0x55 ABORT reaches an independent handle_client thread
/// while run_request is active, instead of racing on a shared socket.
///
/// All socket I/O is ASYNCHRONOUS (ReceiveAsync/SendAsync/ConnectAsync). This is
/// load-bearing: a long decode must NOT hold a thread-pool thread while waiting on
/// the shim, or a concurrent ABORT connection's handler is starved and cannot run
/// until the decode finishes — which would make ABORT useless exactly when it is
/// needed (mid-decode). Async I/O yields the thread during the wait so the head's
/// RPC server can service the ABORT connection on its own thread.
/// </summary>
public sealed record LlamaShimAdapterOptions
{
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public TimeSpan PrefillTimeout { get; init; } = TimeSpan.FromSeconds(120);
    public TimeSpan InterTokenTimeout { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan AbortTimeout { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan EvictTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan StallThreshold { get; init; } = TimeSpan.FromSeconds(30);
    public int StartupProbeAttempts { get; init; } = 30;
    public TimeSpan StartupProbeInterval { get; init; } = TimeSpan.FromSeconds(1);
}

public sealed class LlamaShimAdapter : ITokenTraceAdapter
{
    private readonly string _shimUdsPath;
    private readonly LlamaShimAdapterOptions _options;
    private volatile bool _healthy;
    private long _lastInstanceId;
    private readonly object _stallGate = new();
    private long _observedProgressNs;
    private long _observedProgressSinceTicks;

    /// <summary>Measurement hook, off by default: "request token monotonic_ns" per
    /// received frame. Pairs with HYDRA_SHIM_TOKEN_TS (same clock on Linux).</summary>
    private static readonly StreamWriter? TokenTimestamps =
        Environment.GetEnvironmentVariable("HYDRA_HEAD_TOKEN_TS") is { Length: > 0 } path
            ? new StreamWriter(path) { AutoFlush = true } : null;

    public LlamaShimAdapter(string shimUdsPath, LlamaShimAdapterOptions? options = null)
    {
        _shimUdsPath = shimUdsPath;
        _options = options ?? new LlamaShimAdapterOptions();
    }

    public bool IsHealthy => _healthy;
    public ulong LastInstanceId => (ulong)Interlocked.Read(ref _lastInstanceId);

    /// <summary>Raised when a probe or execution failure marks the shim unhealthy.</summary>
    public event Action<string>? UnhealthyDetected;

    internal void MarkHealthy()
    {
        lock (_stallGate)
        {
            _observedProgressNs = 0;
            _observedProgressSinceTicks = 0;
        }
        _healthy = true;
    }

    internal void MarkUnhealthy(string reason, bool notify = true)
    {
        var wasHealthy = _healthy;
        _healthy = false;
        if (notify && wasHealthy)
            UnhealthyDetected?.Invoke(reason);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        await WaitForReadyAsync(ct, isProcessAlive: null);
    }

    internal async Task<bool> WaitForReadyAsync(CancellationToken ct, Func<bool>? isProcessAlive)
    {
        Console.WriteLine($"[LlamaShimAdapter] Probing {_shimUdsPath}");

        for (int attempt = 0; attempt < _options.StartupProbeAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            if (isProcessAlive is not null && !isProcessAlive())
            {
                _healthy = false;
                return false;
            }
            if (await ProbeAsync(ct))
            {
                MarkHealthy();
                Console.WriteLine("[LlamaShimAdapter] llama-shim reachable");
                return true;
            }
            if (attempt < _options.StartupProbeAttempts - 1)
                await Task.Delay(_options.StartupProbeInterval, ct);
        }

        if (isProcessAlive is not null)
            return false;
        throw new InvalidOperationException($"Cannot connect to llama-shim at {_shimUdsPath}");
    }

    /// <summary>ENGINE_INFO round trip. The shim answers it outside the engine lock,
    /// so a long decode does not make a live engine look dead.</summary>
    public async Task<int> GetSlotsAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.ProbeTimeout);
            using var probe = await ConnectSocketAsync(timeout.Token);
            var buf = new byte[Protocol.REQUEST_HEADER_SIZE];
            Protocol.WriteRequest(buf, Protocol.CreateRequestHeader(OpCode.EngineInfo, 0, 0, 0));
            await SendAllAsync(probe, buf, timeout.Token);
            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE];
            await ReadExactAsync(probe, resp, timeout.Token);
            var r = Protocol.ReadResponse(resp);
            if (r.Status != (byte)StatusCode.Ok || r.MetaLen == 0) return 4;
            var meta = await ReadStringAsync(probe, (int)r.MetaLen, timeout.Token);
            using var doc = JsonDocument.Parse(meta);
            if (doc.RootElement.TryGetProperty("slots", out var s) && s.ValueKind == JsonValueKind.Number)
                return Math.Max(1, s.GetInt32());
        }
        catch { }
        return 4;
    }

    public async Task<bool> ProbeAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ProbeTimeout);
        try
        {
            using var probe = await ConnectSocketAsync(timeout.Token);
            var buf = new byte[Protocol.REQUEST_HEADER_SIZE];
            Protocol.WriteRequest(buf, Protocol.CreateRequestHeader(OpCode.EngineInfo, 0, 0, 0));
            await SendAllAsync(probe, buf, timeout.Token);
            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE];
            await ReadExactAsync(probe, resp, timeout.Token);
            var r = Protocol.ReadResponse(resp);
            if (r.Status != (byte)StatusCode.Ok || r.MetaLen == 0)
            {
                MarkUnhealthy($"ENGINE_INFO returned status=0x{r.Status:X2} metaLen={r.MetaLen}");
                return false;
            }

            var meta = await ReadStringAsync(probe, (int)r.MetaLen, timeout.Token);
            using var doc = JsonDocument.Parse(meta);
            var root = doc.RootElement;

            if (!root.TryGetProperty("model_loaded", out var loadedEl) ||
                loadedEl.ValueKind != JsonValueKind.True)
            {
                MarkUnhealthy("ENGINE_INFO reports model_loaded=false");
                return false;
            }

            if (root.TryGetProperty("instance_id", out var instEl) &&
                instEl.ValueKind == JsonValueKind.Number &&
                instEl.TryGetUInt64(out var instId) && instId != 0)
            {
                Interlocked.Exchange(ref _lastInstanceId, (long)instId);
            }

            var inFlight = root.TryGetProperty("in_flight", out var ifEl) &&
                           ifEl.ValueKind == JsonValueKind.Number &&
                           ifEl.TryGetInt32(out var ifVal)
                ? ifVal : 0;

            if (inFlight > 0)
            {
                var lastProgressNs = root.TryGetProperty("last_progress_ns", out var lpEl) &&
                                     lpEl.ValueKind == JsonValueKind.Number &&
                                     lpEl.TryGetInt64(out var lpVal)
                    ? lpVal : 0L;

                var stallThresholdNs = (long)(_options.StallThreshold.TotalMilliseconds * 1_000_000.0);
                if (root.TryGetProperty("now_ns", out var nowEl) &&
                    nowEl.ValueKind == JsonValueKind.Number &&
                    nowEl.TryGetInt64(out var nowNs) &&
                    lastProgressNs > 0 &&
                    nowNs > lastProgressNs &&
                    (nowNs - lastProgressNs) >= stallThresholdNs)
                {
                    var stallMs = (nowNs - lastProgressNs) / 1_000_000;
                    MarkUnhealthy($"llama-shim decode stalled for {stallMs}ms (threshold={_options.StallThreshold.TotalMilliseconds:F0}ms)");
                    return false;
                }

                // Also track progress across probes using local monotonic time in case now_ns is absent.
                var nowTicks = Stopwatch.GetTimestamp();
                lock (_stallGate)
                {
                    if (_observedProgressSinceTicks == 0 || lastProgressNs != _observedProgressNs)
                    {
                        _observedProgressNs = lastProgressNs;
                        _observedProgressSinceTicks = nowTicks;
                    }
                    else
                    {
                        var elapsed = Stopwatch.GetElapsedTime(_observedProgressSinceTicks, nowTicks);
                        if (elapsed >= _options.StallThreshold)
                        {
                            MarkUnhealthy($"llama-shim decode progress unchanged for {elapsed.TotalMilliseconds:F0}ms");
                            return false;
                        }
                    }
                }
            }
            else
            {
                lock (_stallGate)
                {
                    _observedProgressNs = 0;
                    _observedProgressSinceTicks = 0;
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is SocketException or IOException or JsonException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            MarkUnhealthy($"ENGINE_INFO probe failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>IEngineAdapter text surface (used by HYDR-8's harness).</summary>
    public async IAsyncEnumerable<TokenEventPayload> ExecuteAsync(
        ExecRequestPayload request, string prompt,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var token in ExecuteWithTraceAsync(request, Encoding.UTF8.GetBytes(prompt), ct))
            yield return token.Event;
    }

    /// <summary>Raw-trace surface: prompt text or little-endian int32 token IDs.
    /// Each call uses a dedicated UDS connection.</summary>
    public async IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
        ExecRequestPayload request, ReadOnlyMemory<byte> trace,
        [EnumeratorCancellation] CancellationToken ct,
        Func<EngineExecInfo, Task>? onAccepted = null)
    {
        if (!_healthy)
            throw new EngineUnavailableException("Adapter not connected to shim");

        using var socket = await ConnectForExecAsync(ct);
        var tokenIndex = 0;

        var payload = new byte[HydraV2Abi.ExecRequestSize];
        HydraV2Codec.WriteExecRequest(payload, request);
        var keyBytes = Encoding.UTF8.GetBytes(request.PromptHash.ToString());

        // The prompt follows the 28B struct in the payload: the header's u16
        // trace length would cap it at 16K tokens and silently wrap beyond.
        var header = Protocol.CreateRequestHeader(OpCode.ExecRequest, (ushort)keyBytes.Length,
            (ulong)(payload.Length + trace.Length), 0);
        var sendBuf = new byte[16 + keyBytes.Length + payload.Length + trace.Length];
        Protocol.WriteRequest(sendBuf.AsSpan(0, Protocol.REQUEST_HEADER_SIZE), header);
        keyBytes.CopyTo(sendBuf, 16);
        payload.CopyTo(sendBuf, 16 + keyBytes.Length);
        trace.Span.CopyTo(sendBuf.AsSpan(16 + keyBytes.Length + payload.Length));

        ct.ThrowIfCancellationRequested();

        // Pre-acceptance phase: any transport failure or timeout means nothing ran
        // yet, so map to EngineUnavailableException (StatusCode.Busy) for Core failover.
        EngineExecInfo acceptedInfo;
        try
        {
            using var acceptTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            acceptTimeout.CancelAfter(_options.PrefillTimeout);
            await SendAllAsync(socket, sendBuf, acceptTimeout.Token);

            var respHdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
            await ReadExactAsync(socket, respHdr, acceptTimeout.Token);
            var resp = Protocol.ReadResponse(respHdr);
            if (resp.Status != (byte)StatusCode.Ok)
            {
                string errMeta = resp.MetaLen > 0 ? await ReadStringAsync(socket, (int)resp.MetaLen, acceptTimeout.Token) : "";
                throw new InvalidOperationException($"Shim returned status 0x{resp.Status:X2}: {errMeta}");
            }

            var metaJson = await ReadStringAsync(socket, (int)resp.MetaLen, acceptTimeout.Token);
            using var meta = JsonDocument.Parse(metaJson);
            var evictedSlot = meta.RootElement.TryGetProperty("evicted_slot", out var es) && es.ValueKind == JsonValueKind.Number
                ? es.GetInt32() : -1;
            acceptedInfo = new EngineExecInfo(
                meta.RootElement.GetProperty("slot_id").GetInt32(),
                meta.RootElement.GetProperty("cached_tokens").GetInt32(),
                evictedSlot);
        }
        catch (Exception ex) when (ex is SocketException or IOException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            MarkUnhealthy($"llama-shim failed before acceptance: {ex.Message}");
            throw new EngineUnavailableException($"llama-shim unavailable before acceptance: {ex.Message}", ex);
        }

        if (onAccepted is not null)
            await onAccepted(acceptedInfo);

        // Token frames: [u32 frameLen][28B TokenEventPayload + text bytes], 0 = EOS.
        // First token waits up to PrefillTimeout; subsequent tokens wait up to InterTokenTimeout.
        var lenBuf = new byte[4];
        while (true)
        {
            var frameTimeout = tokenIndex == 0 ? _options.PrefillTimeout : _options.InterTokenTimeout;
            uint frameLen;
            byte[] frame;
            try
            {
                using var readTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                readTimeout.CancelAfter(frameTimeout);
                await ReadExactAsync(socket, lenBuf, readTimeout.Token);
                frameLen = BitConverter.ToUInt32(lenBuf);
                if (frameLen == 0) break;
                if (frameLen < HydraV2Abi.TokenEventSize)
                    throw new InvalidDataException($"shim token frame too short: {frameLen}");

                frame = new byte[frameLen];
                await ReadExactAsync(socket, frame, readTimeout.Token);
            }
            catch (Exception ex) when (ex is SocketException or IOException
                || (ex is OperationCanceledException && !ct.IsCancellationRequested))
            {
                MarkUnhealthy($"llama-shim stream failed (token={tokenIndex}): {ex.Message}");
                if (ex is OperationCanceledException)
                    throw new TimeoutException($"llama-shim timed out after {frameTimeout.TotalSeconds:F1}s waiting for token {tokenIndex + 1}", ex);
                throw;
            }

            var receivedAt = Stopwatch.GetTimestamp();
            var tokenEvent = HydraV2Codec.ReadTokenEvent(frame.AsSpan(0, HydraV2Abi.TokenEventSize));
            if (TokenTimestamps is not null)
                lock (TokenTimestamps) TokenTimestamps.WriteLine($"{request.PromptHash} {tokenIndex + 1} {receivedAt}");
            tokenIndex++;
            yield return new EngineToken(tokenEvent, frame.AsMemory(HydraV2Abi.TokenEventSize));
        }
    }

    /// <summary>Abort an in-flight request. Sent on a SEPARATE short-lived UDS
    /// connection so it reaches an independent handle_client thread on the shim
    /// while run_request is actively streaming on the exec connection.</summary>
    public async Task AbortAsync(ulong requestId, byte reason, CancellationToken ct)
    {
        if (!_healthy) return;

        var payload = new byte[HydraV2Abi.AbortSize];
        HydraV2Codec.WriteAbort(payload, new AbortPayload(requestId, reason));
        var header = Protocol.CreateRequestHeader(OpCode.Abort, 0, (ulong)payload.Length, 0);
        var buf = new byte[16 + payload.Length];
        Protocol.WriteRequest(buf.AsSpan(0, Protocol.REQUEST_HEADER_SIZE), header);
        payload.CopyTo(buf, 16);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.AbortTimeout);
            using var socket = await ConnectSocketAsync(timeout.Token);
            await SendAllAsync(socket, buf, timeout.Token);
            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE];
            await ReadExactAsync(socket, resp, timeout.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LlamaShimAdapter] ABORT send failed: {ex.Message}");
        }
    }

    public async Task EvictSlotAsync(int slotId, CancellationToken ct)
    {
        if (!_healthy) return;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(_options.EvictTimeout);
            using var socket = await ConnectSocketAsync(timeout.Token);
            var payload = new byte[HydraV2Abi.SlotEvictSize];
            HydraV2Codec.WriteSlotEvict(payload, new SlotEvictPayload((ulong)slotId, 0, 1));
            var header = Protocol.CreateRequestHeader(OpCode.SlotEvict, 0, (ulong)payload.Length, 0);
            var buf = new byte[Protocol.REQUEST_HEADER_SIZE + payload.Length];
            Protocol.WriteRequest(buf.AsSpan(0, Protocol.REQUEST_HEADER_SIZE), header);
            payload.CopyTo(buf, Protocol.REQUEST_HEADER_SIZE);
            await SendAllAsync(socket, buf, timeout.Token);
            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE];
            await ReadExactAsync(socket, resp, timeout.Token);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LlamaShimAdapter] SLOT_EVICT send failed: {ex.Message}");
        }
    }

    public ValueTask DisposeAsync()
    {
        _healthy = false;
        Console.WriteLine("[LlamaShimAdapter] Disposed");
        return ValueTask.CompletedTask;
    }

    private async Task<Socket> ConnectForExecAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.ConnectTimeout);
        try { return await ConnectSocketAsync(timeout.Token); }
        catch (Exception ex) when (ex is SocketException or IOException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            MarkUnhealthy($"llama-shim connect failed: {ex.Message}");
            throw new EngineUnavailableException($"llama-shim is not reachable: {ex.Message}", ex);
        }
    }

    private async ValueTask<Socket> ConnectSocketAsync(CancellationToken ct)
    {
        var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try { await s.ConnectAsync(new UnixDomainSocketEndPoint(_shimUdsPath), ct); return s; }
        catch { s.Dispose(); throw; }
    }

    private static async Task SendAllAsync(Socket s, byte[] buf, CancellationToken ct)
    {
        int sent = 0;
        while (sent < buf.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = await s.SendAsync(buf.AsMemory(sent), SocketFlags.None, ct);
            if (n <= 0) throw new IOException("shim closed connection while sending");
            sent += n;
        }
    }

    private static async Task ReadExactAsync(Socket s, byte[] buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = await s.ReceiveAsync(buf.AsMemory(total), SocketFlags.None, ct);
            if (n <= 0) throw new EndOfStreamException("shim closed connection");
            total += n;
        }
    }

    private static async Task<string> ReadStringAsync(Socket s, int len, CancellationToken ct)
    {
        var buf = new byte[len];
        await ReadExactAsync(s, buf, ct);
        return Encoding.UTF8.GetString(buf);
    }
}
