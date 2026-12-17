// Quick E2E test client for llama-shim (HYDR-6 POC1-2).
// Sends one ExecRequest over UDS, measures token RTT, prints decoded text.
// Build: dotnet run (in a temp project) or compile with csc.
// For POC we use a minimal inline approach via dotnet-script style.

using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

var udsPath = args.Length > 0 ? args[0] : "/tmp/hydra_shim_test.sock";
var prompt = args.Length > 1 ? args[1] : "The meaning of life is";
var maxTokens = 32;
var requestId = 1UL;

Console.WriteLine($"Connecting to {udsPath}...");
using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
client.Connect(new UnixDomainSocketEndPoint(udsPath));
Console.WriteLine("Connected.");

// Build ExecRequest: header(16) + key(requestId as decimal string) + payload(28B) + trace(prompt UTF-8)
var keyBytes = Encoding.UTF8.GetBytes(requestId.ToString());
var promptBytes = Encoding.UTF8.GetBytes(prompt);

// Payload: AbiVersion(4) + DecodeMode(1) + Quant(1) + pad(2) + PromptHash(8) + MaxTokens(4) + Temperature(4) + TopP(4) = 28
var payload = new byte[28];
// AbiVersion = 1 at offset 0
payload[0] = 1;
// MaxTokens at offset 16
BitConverter.TryWriteBytes(payload.AsSpan(16, 4), (uint)maxTokens);
// Temperature at offset 20 = 0.0 (greedy)
// TopP at offset 24 = 1.0

// Header: magic(2) + op(1) + flags(1) + keyLen(2) + payloadLen(8) + traceLen(2)
var header = new byte[16];
header[0] = 0x59; header[1] = 0x48; // magic 0x4859 LE
header[2] = 0x53; // op = ExecRequest
header[3] = 0;    // flags
BitConverter.TryWriteBytes(header.AsSpan(4, 2), (ushort)keyBytes.Length);
BitConverter.TryWriteBytes(header.AsSpan(6, 8), (ulong)payload.Length);
BitConverter.TryWriteBytes(header.AsSpan(14, 2), (ushort)promptBytes.Length);

// Send request
var request = new List<byte>();
request.AddRange(header);
request.AddRange(keyBytes);
request.AddRange(payload);
request.AddRange(promptBytes);
client.Send(request.ToArray());
Console.WriteLine($"Sent ExecRequest (id={requestId}, prompt=\"{prompt}\", maxTokens={maxTokens})");

// Read response header (12 bytes): status(1) + metaLen(3) + payloadLen(8)
var respHdr = new byte[12];
ReadExact(client, respHdr);
byte status = respHdr[0];
uint metaLen = (uint)(respHdr[1] | (respHdr[2] << 8) | (respHdr[3] << 16));
ulong payloadLen = BitConverter.ToUInt64(respHdr, 4);

Console.WriteLine($"Response header: status=0x{status:X2}, metaLen={metaLen}, payloadLen={payloadLen}");

if (status != 0) {
    Console.WriteLine($"ERROR: non-OK status");
    return 1;
}

if (metaLen > 0) {
    var meta = new byte[metaLen];
    ReadExact(client, meta);
    Console.WriteLine($"Meta: {Encoding.UTF8.GetString(meta)}");
}

// Stream tokens: [u32 len][payload bytes] frames until len=0
var stopwatch = Stopwatch.StartNew();
int tokenCount = 0;
var fullText = new StringBuilder();
var rttSamples = new List<long>();

while (true) {
    var lenBuf = new byte[4];
    int read = ReadExactOrNull(client, lenBuf);
    if (read == 0) break; // connection closed
    
    uint frameLen = BitConverter.ToUInt32(lenBuf);
    if (frameLen == 0) break; // end marker
    
    var frame = new byte[frameLen];
    ReadExact(client, frame);
    
    // First 28 bytes = TokenEventPayload
    // Rest = UTF-8 text
    if (frameLen > 28) {
        var text = Encoding.UTF8.GetString(frame, 28, (int)(frameLen - 28));
        fullText.Append(text);
        tokenCount++;
        
        // Measure inter-token time as RTT proxy
        rttSamples.Add(stopwatch.ElapsedMilliseconds);
        Console.WriteLine($"  Token {tokenCount}: \"{text}\" (t={stopwatch.ElapsedMilliseconds}ms)");
    }
}

stopwatch.Stop();
Console.WriteLine($"
=== E2E Result ===");
Console.WriteLine($"Tokens generated: {tokenCount}");
Console.WriteLine($"Total time: {stopwatch.ElapsedMilliseconds}ms");
Console.WriteLine($"Full text: \"{fullText}\"");

if (rttSamples.Count > 1) {
    var intervals = new List<long>();
    for (int i = 1; i < rttSamples.Count; i++) intervals.Add(rttSamples[i] - rttSamples[i-1]);
    var avgInterval = intervals.Average();
    var maxInterval = intervals.Max();
    Console.WriteLine($"Avg inter-token interval: {avgInterval:F2}ms");
    Console.WriteLine($"Max inter-token interval: {maxInterval}ms");
    Console.WriteLine($"UDS token RTT < 0.5ms target: {(avgInterval < 0.5 ? "PASS" : "NEEDS_OPTIMIZATION")}");
}

static int ReadExact(Socket s, byte[] buf) {
    int total = 0;
    while (total < buf.Length) {
        int n = s.Receive(buf.AsMemory(total));
        if (n <= 0) throw new EndOfStreamException();
        total += n;
    }
    return total;
}

static int ReadExactOrNull(Socket s, byte[] buf) {
    try { return ReadExact(s, buf); }
    catch { return 0; }
}
