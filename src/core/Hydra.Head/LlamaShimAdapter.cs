using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>
/// Engine adapter for llama-shim: speaks the Hydra V2 wire protocol (Magic 0x4859)
/// over a Unix Domain Socket. Sends EXEC_REQUEST (0x53) with either UTF-8 prompt
/// text or binary prompt token IDs in the trace field, reads the 12B response
/// header, then streams token frames [u32 frameLen][28B TokenEventPayload + UTF-8
/// text] until frameLen=0.
/// </summary>
public sealed class LlamaShimAdapter : ITokenTraceAdapter
{
    private readonly string _shimUdsPath;
    private Socket? _socket;
    private bool _healthy;

    public LlamaShimAdapter(string shimUdsPath)
    {
        _shimUdsPath = shimUdsPath;
    }

    public bool IsHealthy => _healthy;

    public async Task StartAsync(CancellationToken ct)
    {
        Console.WriteLine($"[LlamaShimAdapter] Connecting to {_shimUdsPath}");
        _socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);

        for (int attempt = 0; attempt < 30; attempt++)
        {
            try
            {
                _socket.Connect(new UnixDomainSocketEndPoint(_shimUdsPath));
                _healthy = true;
                Console.WriteLine("[LlamaShimAdapter] Connected to llama-shim");
                return;
            }
            catch (SocketException) when (attempt < 29)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }

        throw new InvalidOperationException($"Cannot connect to llama-shim at {_shimUdsPath}");
    }

    /// <summary>IEngineAdapter text surface (used by HYDR-8's harness).</summary>
    public async IAsyncEnumerable<TokenEventPayload> ExecuteAsync(
        ExecRequestPayload request, string prompt,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var token in ExecuteWithTraceAsync(request, Encoding.UTF8.GetBytes(prompt), ct))
            yield return token.Event;
    }

    /// <summary>Raw-trace surface: prompt text or little-endian int32 token IDs.</summary>
    public async IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
        ExecRequestPayload request, ReadOnlyMemory<byte> trace,
        [EnumeratorCancellation] CancellationToken ct)
    {
        if (!_healthy || _socket is null)
            throw new InvalidOperationException("Adapter not connected to shim");

        var payload = new byte[HydraV2Abi.ExecRequestSize];
        HydraV2Codec.WriteExecRequest(payload, request);
        var keyBytes = Encoding.UTF8.GetBytes(request.PromptHash.ToString());

        var header = Protocol.CreateRequestHeader(OpCode.ExecRequest, (ushort)keyBytes.Length,
            (ulong)payload.Length, (ushort)trace.Length);
        var sendBuf = new byte[16 + keyBytes.Length + payload.Length + trace.Length];
        Protocol.WriteRequest(sendBuf.AsSpan(0, Protocol.REQUEST_HEADER_SIZE), header);
        keyBytes.CopyTo(sendBuf, 16);
        payload.CopyTo(sendBuf, 16 + keyBytes.Length);
        trace.Span.CopyTo(sendBuf.AsSpan(16 + keyBytes.Length + payload.Length));

        ct.ThrowIfCancellationRequested();
        SendAll(_socket, sendBuf, ct);

        var respHdr = new byte[Protocol.RESPONSE_HEADER_SIZE];
        ReadExact(_socket, respHdr, ct);
        var resp = Protocol.ReadResponse(respHdr);
        if (resp.Status != (byte)StatusCode.Ok)
        {
            string meta = resp.MetaLen > 0 ? ReadString(_socket, (int)resp.MetaLen, ct) : "";
            throw new InvalidOperationException($"Shim returned status 0x{resp.Status:X2}: {meta}");
        }
        if (resp.MetaLen > 0) ReadExact(_socket, new byte[resp.MetaLen], ct);

        // Token frames: [u32 frameLen][28B TokenEventPayload + UTF-8 text], 0 = EOS.
        while (!ct.IsCancellationRequested)
        {
            var lenBuf = new byte[4];
            if (!TryReadExact(_socket, lenBuf, ct)) break;
            uint frameLen = BitConverter.ToUInt32(lenBuf);
            if (frameLen == 0) break;
            if (frameLen < HydraV2Abi.TokenEventSize) continue;

            var frame = new byte[frameLen];
            ReadExact(_socket, frame, ct);
            var tokenEvent = HydraV2Codec.ReadTokenEvent(frame);
            var text = frameLen > HydraV2Abi.TokenEventSize
                ? Encoding.UTF8.GetString(frame, HydraV2Abi.TokenEventSize, (int)(frameLen - HydraV2Abi.TokenEventSize))
                : string.Empty;
            yield return new EngineToken(tokenEvent, text);
        }
    }

    public async Task AbortAsync(ulong requestId, byte reason, CancellationToken ct)
    {
        if (!_healthy || _socket is null) return;

        var payload = new byte[HydraV2Abi.AbortSize];
        HydraV2Codec.WriteAbort(payload, new AbortPayload(requestId, reason));
        var header = Protocol.CreateRequestHeader(OpCode.Abort, 0, (ulong)payload.Length, 0);
        var buf = new byte[16 + payload.Length];
        Protocol.WriteRequest(buf.AsSpan(0, Protocol.REQUEST_HEADER_SIZE), header);
        payload.CopyTo(buf, 16);

        try
        {
            SendAll(_socket, buf, ct);
            var resp = new byte[Protocol.RESPONSE_HEADER_SIZE];
            ReadExact(_socket, resp, ct);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[LlamaShimAdapter] ABORT send failed: {ex.Message}");
        }
        await Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        _healthy = false;
        _socket?.Dispose();
        _socket = null;
        Console.WriteLine("[LlamaShimAdapter] Disposed");
        return ValueTask.CompletedTask;
    }

    private static void SendAll(Socket s, byte[] buf, CancellationToken ct)
    {
        int sent = 0;
        while (sent < buf.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = s.Send(buf.AsSpan(sent));
            if (n <= 0) throw new IOException("shim closed connection while sending");
            sent += n;
        }
    }

    private static void ReadExact(Socket s, byte[] buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            ct.ThrowIfCancellationRequested();
            int n = s.Receive(buf.AsSpan(total));
            if (n <= 0) throw new EndOfStreamException("shim closed connection");
            total += n;
        }
    }

    private static bool TryReadExact(Socket s, byte[] buf, CancellationToken ct)
    {
        try { ReadExact(s, buf, ct); return true; }
        catch (EndOfStreamException) { return false; }
        catch (SocketException) { return false; }
    }

    private static string ReadString(Socket s, int len, CancellationToken ct)
    {
        var buf = new byte[len];
        ReadExact(s, buf, ct);
        return Encoding.UTF8.GetString(buf);
    }
}
