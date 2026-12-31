using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Hydra.Shared.V2;

namespace Hydra.Head;

public sealed class BasaltPipeAdapter : ITokenTraceAdapter
{
    private readonly BasaltLaunchOptions _launch;
    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private Task? _stderrDrain;
    private readonly SemaphoreSlim _pipeLock = new(1, 1);
    private readonly ConcurrentQueue<string> _stderrTail = new();
    private Func<string, IReadOnlyList<uint>>? _tokenize;
    private Func<IReadOnlyList<uint>, string>? _decode;
    private bool _healthy;
    private int _batchSlots = 4;
    private int _nextSlot;

    public BasaltPipeAdapter(
        BasaltLaunchOptions launch,
        Func<string, IReadOnlyList<uint>>? tokenize = null,
        Func<IReadOnlyList<uint>, string>? decode = null)
    {
        _launch = launch ?? throw new ArgumentNullException(nameof(launch));
        _tokenize = tokenize;
        _decode = decode;
        if (_launch.MaxRunning > 0) _batchSlots = _launch.MaxRunning;
    }

    public string EngineName => "basalt";
    public bool IsHealthy => _healthy && _process is { HasExited: false };
    public int MaxContext { get; private set; }
    public bool CanStop { get; private set; }
    public int BatchSlots => _batchSlots;
    public uint ReusedPrefixTokens { get; private set; }
    public IReadOnlyDictionary<string, string> Info { get; private set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    public IReadOnlyList<string> StderrTail => _stderrTail.ToArray();

    public void SetTokenizer(
        Func<string, IReadOnlyList<uint>> tokenize,
        Func<IReadOnlyList<uint>, string>? decode = null)
    {
        _tokenize = tokenize;
        _decode = decode;
    }

    public async Task StartAsync(CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _launch.BinaryPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var (k, v) in _launch.Environment) psi.Environment[k] = v;
        foreach (var arg in BuildArguments()) psi.ArgumentList.Add(arg);

        _process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start basalt");
        _stdin = _process.StandardInput;
        _stdout = _process.StandardOutput;
        _stdin.AutoFlush = true;

        _stderrDrain = DrainStderrAsync(_process.StandardError);
        await WaitForReadyAsync(ct);
        if (_launch.MaxRunning > 0) _batchSlots = _launch.MaxRunning;
        if (Info.TryGetValue("batch_slots", out var bs) && int.TryParse(bs, out var parsed) && parsed > 0)
            _batchSlots = parsed;
        _healthy = true;
    }

    public IReadOnlyList<string> BuildArguments()
    {
        var args = new List<string> { "--serve" };
        if (!string.IsNullOrWhiteSpace(_launch.ModelPath)) { args.Add("--model"); args.Add(_launch.ModelPath); }
        if (_launch.Gpu is not null) { args.Add("--gpu"); args.Add(_launch.Gpu); }
        if (_launch.MaxRunning > 0) { args.Add("--max-running"); args.Add(_launch.MaxRunning.ToString()); }
        if (_launch.MaxContext > 0) { args.Add("--max-context"); args.Add(_launch.MaxContext.ToString()); }
        if (!string.IsNullOrWhiteSpace(_launch.Kv)) { args.Add("--kv"); args.Add(_launch.Kv); }
        if (_launch.VramReserveMib > 0) { args.Add("--vram-reserve-mib"); args.Add(_launch.VramReserveMib.ToString()); }
        if (_launch.PrefillCpuShare > 0) { args.Add("--prefill-cpu-share"); args.Add(_launch.PrefillCpuShare.ToString()); }
        if (_launch.ConversationCacheMib > 0) { args.Add("--conversation-cache-mib"); args.Add(_launch.ConversationCacheMib.ToString()); }
        if (_launch.ConversationCacheSlots > 0) { args.Add("--conversation-cache-slots"); args.Add(_launch.ConversationCacheSlots.ToString()); }
        if (_launch.ConversationCacheDiskMib > 0) { args.Add("--conversation-cache-disk-mib"); args.Add(_launch.ConversationCacheDiskMib.ToString()); }
        if (!string.IsNullOrWhiteSpace(_launch.Grammar)) { args.Add("--grammar"); args.Add(_launch.Grammar); }
        if (!string.IsNullOrWhiteSpace(_launch.Vision)) { args.Add("--vision"); args.Add(_launch.Vision); }
        if (_launch.NoThp) { args.Add("python"); args.Add("nothp.py"); } // best effort wrapper placeholder
        return args;
    }

    private async Task WaitForReadyAsync(CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(_launch.ReadyTimeoutSeconds));
        var stdout = _stdout ?? throw new InvalidOperationException("not started");
        try
        {
            string? line;
            while ((line = await stdout.ReadLineAsync(timeout.Token)) != null)
            {
                if (line.StartsWith("INFO ", StringComparison.Ordinal))
                {
                    var info = new Dictionary<string, string>(Info, StringComparer.Ordinal);
                    foreach (var kv in line.AsSpan(5).ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var eq = kv.IndexOf('=');
                        if (eq > 0) info[kv[..eq]] = kv[(eq + 1)..];
                    }
                    Info = info;
                }
                else if (line.StartsWith("READY", StringComparison.Ordinal))
                {
                    var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (fields.Length < 2 || !int.TryParse(fields[1], out var ctx) || ctx <= 0)
                        throw new InvalidOperationException($"basalt emitted malformed READY line: {line}");
                    MaxContext = ctx;
                    CanStop = fields.Contains("stop", StringComparer.Ordinal);
                    return;
                }
                else if (line.StartsWith("ERR", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"basalt error during startup: {line}");
                }
            }
            throw new InvalidOperationException("basalt exited before READY; stderr tail: " + string.Join(" | ", StderrTail.TakeLast(10)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"basalt did not emit READY within {_launch.ReadyTimeoutSeconds}s; stderr tail: " + string.Join(" | ", StderrTail.TakeLast(10)));
        }
    }

    private async Task DrainStderrAsync(StreamReader stderr)
    {
        try
        {
            string? line;
            while ((line = await stderr.ReadLineAsync()) != null)
            {
                if (_stderrTail.Count >= 200) _stderrTail.TryDequeue(out _);
                _stderrTail.Enqueue(line);
            }
        }
        catch (IOException) { }
        catch (ObjectDisposedException) { }
    }

    public Task<bool> ProbeAsync(CancellationToken ct) => Task.FromResult(IsHealthy);

    public async Task<int> GetSlotsAsync(CancellationToken ct) => _batchSlots;

    public async Task EvictSlotAsync(int slotId, CancellationToken ct) => await Task.CompletedTask;

    public async IAsyncEnumerable<TokenEventPayload> ExecuteAsync(
        ExecRequestPayload request, string prompt, [EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var et in ExecuteWithTraceAsync(request, System.Text.Encoding.UTF8.GetBytes(prompt), ct))
        {
            yield return et.Event;
        }
    }

    public async IAsyncEnumerable<EngineToken> ExecuteWithTraceAsync(
        ExecRequestPayload request, ReadOnlyMemory<byte> trace, CancellationToken ct,
        Func<EngineExecInfo, Task>? onAccepted = null)
    {
        await _pipeLock.WaitAsync(ct);
        try
        {
            // Determine prompt text / token ids.
            bool textPrompt = request.DecodeMode == 0;
            string promptText = string.Empty;
            IReadOnlyList<uint> tokenIds = Array.Empty<uint>();
            if (textPrompt)
            {
                promptText = System.Text.Encoding.UTF8.GetString(trace.Span);
            }
            else
            {
                // interpret trace as little-endian int32 token ids
                var ids = new List<uint>();
                var span = trace.Span;
                for (int i = 0; i + 4 <= span.Length; i += 4)
                    ids.Add(BitConverter.ToUInt32(span.Slice(i, 4)));
                tokenIds = ids;
            }

            // Held prompt.
            string handle = "0";
            int nTokens = 0;
            int cachedTokens = 0;
            int slotId = _nextSlot++ % Math.Max(1, _batchSlots);

            var stdin = _stdin ?? throw new InvalidOperationException("not started");
            var stdout = _stdout ?? throw new InvalidOperationException("not started");

            if (textPrompt)
            {
                var bytes = System.Text.Encoding.UTF8.GetBytes(promptText);
                await stdin.WriteAsync($"PROMPT {bytes.Length}\n".AsMemory(), ct);
                await stdin.WriteAsync(promptText.AsMemory(), ct);
                // ensure newline? Engine reads nbytes; no trailing newline needed, but add none.
                await stdin.FlushAsync(ct);
            }
            else
            {
                await stdin.WriteLineAsync($"PROMPTI {string.Join(',', tokenIds)}".AsMemory(), ct);
            }

            // Read PROMPT response.
            string? line;
            while ((line = await stdout.ReadLineAsync(ct)) != null)
            {
                if (line.StartsWith("PROMPT ", StringComparison.Ordinal))
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3 && parts[1] == "ERR")
                    {
                        throw new EngineUnavailableException($"basalt PROMPT ERR: {line}");
                    }
                    if (parts.Length >= 3)
                    {
                        handle = parts[1];
                        int.TryParse(parts[2], out nTokens);
                    }
                    break;
                }
                if (line.StartsWith("CONV", StringComparison.Ordinal)) continue;
                if (line.StartsWith("INFO", StringComparison.Ordinal)) continue;
            }

            // PMATCH
            await stdin.WriteLineAsync($"PMATCH {handle}".AsMemory(), ct);
            while ((line = await stdout.ReadLineAsync(ct)) != null)
            {
                if (line.StartsWith("PMATCH ", StringComparison.Ordinal))
                {
                    // format: PMATCH <handle> <match>:<held>[:turn] ...
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 3)
                    {
                        // choose best slot
                        int bestMatch = 0; int bestSlot = slotId;
                        for (int i = 2; i < parts.Length; i++)
                        {
                            var entry = parts[i];
                            var colon = entry.IndexOf(':');
                            var matchStr = colon >= 0 ? entry.Substring(0, colon) : entry;
                            if (int.TryParse(matchStr, out var m) && m > bestMatch)
                            {
                                bestMatch = m;
                                bestSlot = i - 2;
                            }
                        }
                        cachedTokens = bestMatch;
                        slotId = bestSlot % Math.Max(1, _batchSlots);
                    }
                    break;
                }
                if (line.StartsWith("CONV", StringComparison.Ordinal)) continue;
            }

            if (onAccepted is not null)
                await onAccepted(new EngineExecInfo(slotId, cachedTokens));

            // Batch or solo.
            bool solo = _batchSlots <= 1;
            int maxNew = (int)request.MaxTokens;
            if (solo)
            {
                // Use GENT for text prompt.
                if (textPrompt)
                {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(promptText);
                    await stdin.WriteAsync($"GENT {maxNew} {bytes.Length}\n{promptText}\n".AsMemory(), ct);
                }
                else
                {
                    await stdin.WriteLineAsync($"GEN {maxNew} {string.Join(',', tokenIds)}".AsMemory(), ct);
                }
                await stdin.FlushAsync(ct);

                // Read T / RESUME / DONE.
                int produced = 0;
                while ((line = await stdout.ReadLineAsync(ct)) != null)
                {
                    if (line.StartsWith("T ", StringComparison.Ordinal))
                    {
                        if (int.TryParse(line.AsSpan(2).Trim(), out var tid))
                        {
                            produced++;
                            var textBytes = _decode is not null ? System.Text.Encoding.UTF8.GetBytes(_decode(new[] { (uint)tid })) : Array.Empty<byte>();
                            // fallback decode via BasaltTokenizer not available here
                            yield return new EngineToken(
                                new TokenEventPayload(request.PromptHash, (uint)produced, (ulong)(promptText.Length + produced), 0f),
                                textBytes);
                        }
                    }
                    else if (line.StartsWith("RESUME ", StringComparison.Ordinal))
                    {
                        if (uint.TryParse(line.AsSpan(7).Trim(), out var n)) ReusedPrefixTokens = n;
                    }
                    else if (line.StartsWith("DONE", StringComparison.Ordinal)) break;
                    else if (line.StartsWith("ERR", StringComparison.Ordinal))
                        throw new InvalidOperationException($"basalt error: {line}");
                    else if (line.StartsWith("CONV", StringComparison.Ordinal)) continue;
                }
            }
            else
            {
                // BGEN
                var sb = new StringBuilder();
                sb.Append($"BGEN {slotId} {maxNew}");
                if (request.Temperature > 0) sb.Append($" temperature={request.Temperature.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
                if (request.TopP < 1f) sb.Append($" top_p={request.TopP.ToString("R", System.Globalization.CultureInfo.InvariantCulture)}");
                sb.Append($" #{handle}");
                await stdin.WriteLineAsync(sb.ToString().AsMemory(), ct);
                await stdin.FlushAsync(ct);

                // cancellation handling
                using var ctr = ct.Register(() =>
                {
                    try { _stdin?.WriteLineAsync($"BSTOP {slotId}".AsMemory()).Wait(1000); } catch { }
                });

                int produced = 0;
                bool done = false;
                while (!done && (line = await stdout.ReadLineAsync(ct)) != null)
                {
                    if (line.StartsWith($"BADM {slotId} ", StringComparison.Ordinal)) continue;
                    else if (line.StartsWith($"BT {slotId} ", StringComparison.Ordinal))
                    {
                        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length >= 3 && int.TryParse(parts[2], out var tid))
                        {
                            produced++;
                            byte[] textBytes = Array.Empty<byte>();
                            if (_decode is not null)
                            {
                                try { textBytes = System.Text.Encoding.UTF8.GetBytes(_decode(new[] { (uint)tid })); } catch { }
                            }
                            yield return new EngineToken(
                                new TokenEventPayload(request.PromptHash, (uint)produced, (ulong)(promptText.Length + produced), 0f),
                                textBytes);
                        }
                    }
                    else if (line.StartsWith($"BDONE {slotId} ", StringComparison.Ordinal))
                    {
                        done = true;
                    }
                    else if (line.StartsWith($"BSTOP", StringComparison.Ordinal)) continue;
                    else if (line.StartsWith("CONV", StringComparison.Ordinal)) continue;
                    else if (line.StartsWith("ERR", StringComparison.Ordinal))
                        throw new InvalidOperationException($"basalt error: {line}");
                }
            }

            // PFREE cleanup
            try { await stdin.WriteLineAsync($"PFREE {handle}".AsMemory(), ct); } catch { }
        }
        finally
        {
            _pipeLock.Release();
        }
    }

    public Task AbortAsync(ulong requestId, byte reason, CancellationToken ct)
    {
        // best-effort BSTOP on slot 0
        try { _stdin?.WriteLineAsync("BSTOP 0".AsMemory(), ct); } catch { }
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        try
        {
            if (_stdin is not null) await _stdin.WriteLineAsync("QUIT".AsMemory(), ct);
            _process?.WaitForExit(5000);
            if (_stderrDrain is not null) _stderrDrain.Wait(TimeSpan.FromSeconds(2));
        }
        catch { }
        finally
        {
            _healthy = false;
            _stdin?.Dispose();
            _stdout?.Dispose();
            _process?.Dispose();
            _stdin = null; _stdout = null; _process = null; _stderrDrain = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _pipeLock.Dispose();
    }
}

public sealed record BasaltLaunchOptions
{
    public required string BinaryPath { get; init; }
    public string? ModelPath { get; init; }
    public string? Gpu { get; init; }
    public int MaxRunning { get; init; } = 4;
    public int MaxContext { get; init; }
    public string? Kv { get; init; }
    public int VramReserveMib { get; init; }
    public int PrefillCpuShare { get; init; }
    public int ConversationCacheMib { get; init; }
    public int ConversationCacheSlots { get; init; }
    public int ConversationCacheDiskMib { get; init; }
    public string? Grammar { get; init; }
    public string? Vision { get; init; }
    public bool NoThp { get; init; }
    public int ReadyTimeoutSeconds { get; init; } = 60;
    public Dictionary<string, string> Environment { get; init; } = new();
}
