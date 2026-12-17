// E2E test client for llama-shim (HYDR-6 POC1-2).
//
// Measures:
//   1. UDS wire RTT via ENGINE_INFO ping-pong (pure transport latency).
//      Target: < 0.5 ms.
//   2. E2E decode: EXEC_REQUEST -> stream token frames -> report inter-token
//      intervals (GPU compute-bound).
//
// Framing: Hydra V2 wire protocol (Magic 0x4859), matching engines/common/
// hydra_ipc.h and Hydra.Shared.V2.HydraV2Codec.

using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using Hydra.Shared.V2;

var udsPath = args.Length > 0 ? args[0] : "/tmp/hydra_shim_test.sock";
var prompt = args.Length > 1 ? args[1] : "The meaning of life is";
var maxTokens = args.Length > 2 ? int.Parse(args[2]) : 32;
var requestId = 1UL;

// --- Part 1: UDS wire RTT (ENGINE_INFO ping-pong) ---
Console.WriteLine($"Connecting to {udsPath}...");
using var rttSock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
rttSock.Connect(new UnixDomainSocketEndPoint(udsPath));

var infoReq = new byte[16];
infoReq[0] = 0x59; infoReq[1] = 0x48;
infoReq[2] = 0x41; // ENGINE_INFO

const int RTT_SAMPLES = 20;
var rttSw = new Stopwatch();
var rttSamples = new List<double>(RTT_SAMPLES);
for (int i = 0; i < RTT_SAMPLES; i++)
{
    rttSw.Restart();
    rttSock.Send(infoReq);
    var h = new byte[12];
    ReadExact(rttSock, h);
    uint ml = (uint)(h[1] | (h[2] << 8) | (h[3] << 16));
    if (ml > 0) { var m = new byte[ml]; ReadExact(rttSock, m); }
    rttSw.Stop();
    rttSamples.Add(rttSw.Elapsed.TotalMilliseconds);
}
var avgRtt = rttSamples.Average();
var maxRtt = rttSamples.Max();
Console.WriteLine($"UDS wire RTT (ENGINE_INFO ping-pong, {RTT_SAMPLES} samples):");
Console.WriteLine($"  avg: {avgRtt:F3} ms, max: {maxRtt:F3} ms");
Console.WriteLine($"  Target < 0.5 ms: {(avgRtt < 0.5 ? "PASS" : "FAIL")}");
Console.WriteLine();
rttSock.Close();

// --- Part 2: E2E decode ---
Console.WriteLine("Starting E2E decode test...");
using var sock = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
sock.Connect(new UnixDomainSocketEndPoint(udsPath));

var payload = new byte[HydraV2Abi.ExecRequestSize];
HydraV2Codec.WriteExecRequest(payload, new ExecRequestPayload(
    AbiVersion: HydraV2Abi.AbiVersion,
    DecodeMode: 0,
    Quant: 0,
    PromptHash: 0,
    MaxTokens: (uint)maxTokens,
    Temperature: 0.0f,
    TopP: 1.0f));

var promptBytes = Encoding.UTF8.GetBytes(prompt);
var keyBytes = Encoding.UTF8.GetBytes(requestId.ToString());

var hdr = new byte[16];
hdr[0] = 0x59; hdr[1] = 0x48;
hdr[2] = 0x53;
hdr[3] = 0;
BitConverter.TryWriteBytes(hdr.AsSpan(4, 2), (ushort)keyBytes.Length);
BitConverter.TryWriteBytes(hdr.AsSpan(6, 8), (ulong)payload.Length);
BitConverter.TryWriteBytes(hdr.AsSpan(14, 2), (ushort)promptBytes.Length);

var req = new List<byte>();
req.AddRange(hdr);
req.AddRange(keyBytes);
req.AddRange(payload);
req.AddRange(promptBytes);

var sw = Stopwatch.StartNew();
sock.Send(req.ToArray());

var rh = new byte[12];
ReadExact(sock, rh);
byte status = rh[0];
if (status != 0) { Console.WriteLine($"ERROR: status=0x{status:X2}"); return 1; }
uint metaLen = (uint)(rh[1] | (rh[2] << 8) | (rh[3] << 16));
if (metaLen > 0) { var m = new byte[metaLen]; ReadExact(sock, m); }

int tokenCount = 0;
var fullText = new StringBuilder();
long firstTokenMs = -1;
var intervals = new List<double>();
long prevMs = 0;

while (true)
{
    var lenBuf = new byte[4];
    int read = ReadExactOrNull(sock, lenBuf);
    if (read == 0) break;
    uint frameLen = BitConverter.ToUInt32(lenBuf);
    if (frameLen == 0) break;
    var frame = new byte[frameLen];
    ReadExact(sock, frame);
    long nowMs = sw.ElapsedMilliseconds;
    if (firstTokenMs < 0) { firstTokenMs = nowMs; prevMs = nowMs; }
    else { intervals.Add(nowMs - prevMs); prevMs = nowMs; }
    if (frameLen > 28)
        fullText.Append(Encoding.UTF8.GetString(frame, 28, (int)(frameLen - 28)));
    tokenCount++;
}
sw.Stop();

Console.WriteLine();
Console.WriteLine("=== E2E Decode Result ===");
Console.WriteLine($"Tokens generated: {tokenCount}");
Console.WriteLine($"Total decode time: {sw.ElapsedMilliseconds}ms");
Console.WriteLine($"First token latency (prefill + first decode): {firstTokenMs}ms");
Console.WriteLine($"Full text: \"{fullText}\"");
if (intervals.Count > 0)
{
    Console.WriteLine($"Avg inter-token interval: {intervals.Average():F2}ms (GPU compute-bound)");
    Console.WriteLine($"Max inter-token interval: {intervals.Max():F2}ms");
}

return 0;

static int ReadExact(Socket s, byte[] buf) {
    int total = 0;
    while (total < buf.Length) {
        int n = s.Receive(buf, total, buf.Length - total, SocketFlags.None);
        if (n <= 0) throw new EndOfStreamException();
        total += n;
    }
    return total;
}

static int ReadExactOrNull(Socket s, byte[] buf) {
    try { return ReadExact(s, buf); }
    catch { return 0; }
}