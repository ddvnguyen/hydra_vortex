using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>
/// Drives <c>strata --serve</c> directly over its stdin/stdout pipes
/// (HYDR-8 / POC1-3). Zero HTTP, zero C++ patches to Strata: native stdio only.
///
/// Protocol (strata v0.1.29, verified in serve/server.py + src/program/generate.cpp):
///   startup  : "INFO k=v ..." lines, then "READY &lt;ctx&gt; [stop]"
///   request  : "GEN &lt;max_new&gt; [temperature=F top_p=F] &lt;id,id,...&gt;\n"
///              "STOP\n" (only advertised when READY contains "stop")
///              "QUIT\n"
///   response : "PP &lt;done&gt; &lt;total&gt; &lt;ms&gt; &lt;tps&gt;" (prefill progress)
///              "RESUME &lt;n&gt;" (prefix tokens reused — the prefix-reuse signal)
///              "T &lt;id&gt;" / "DONE ..." / "ERR ..."
///
/// The issue text's PROMPT/PMATCH commands do not exist in v0.1.29; prefix
/// reuse is engine-side and surfaces as RESUME, mapped to
/// <see cref="GenerationResult.ReusedPrefixTokens"/>.
///
/// Correctness notes (HYDR-8 review):
///   * stderr is drained on a background task — strata startup logs exceed the
///     64 KiB pipe buffer and would otherwise deadlock the child before READY;
///   * StartAsync awaits the INFO/READY handshake before reporting healthy;
///   * exactly one newline is written per command (WriteLineAsync owns it);
///   * --spec / --mtp / --prefill are ALWAYS emitted: generate.cpp:3076 exits
///     with code 2 when any of them is missing.
/// </summary>
public sealed class StrataPipeAdapter : IEngineAdapter
{
    private readonly StrataLaunchOptions _launch;
    private Process? _process;
    private StreamWriter? _stdin;
    private StreamReader? _stdout;
    private Task? _stderrDrain;
    private readonly SemaphoreSlim _genLock = new(1, 1);
    private readonly ConcurrentQueue<string> _stderrTail = new();
    private Func<string, IReadOnlyList<uint>>? _tokenize;
    private Func<IReadOnlyList<uint>, string>? _decode;
    private bool _healthy;

    public StrataPipeAdapter(
        StrataLaunchOptions launch,
        Func<string, IReadOnlyList<uint>>? tokenize = null,
        Func<IReadOnlyList<uint>, string>? decode = null)
    {
        _launch = launch ?? throw new ArgumentNullException(nameof(launch));
        _tokenize = tokenize;
        _decode = decode;
    }

    public string EngineName => "strata";
    public bool IsHealthy => _healthy && _process is { HasExited: false };
    public int MaxContext { get; private set; }
    public bool CanStop { get; private set; }
    public uint ReusedPrefixTokens { get; private set; }
    public IReadOnlyDictionary<string, string> Info { get; private set; } =
        new Dictionary<string, string>(StringComparer.Ordinal);
    /// <summary>Last stderr lines from the child (bounded); useful when READY never arrives.</summary>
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
        // Fail fast rather than spawning a process that exits with code 2.
        if (_launch.SpecTokens < 2)
            throw new ArgumentException("strata --serve requires --spec >= 2", nameof(_launch));
        if (string.IsNullOrWhiteSpace(_launch.MtpDir))
            throw new ArgumentException("strata --serve requires --mtp DIR", nameof(_launch));
        if (_launch.PrefillChunk <= 0)
            throw new ArgumentException("strata --serve requires --prefill > 0", nameof(_launch));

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

        _process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start strata");
        _stdin = _process.StandardInput;
        _stdout = _process.StandardOutput;
        _stdin.AutoFlush = true;

        // Drain stderr continuously. Never await this inline: it lives as long
        // as the child process does.
        _stderrDrain = DrainStderrAsync(_process.StandardError);

        await WaitForReadyAsync(ct);
        _healthy = true;
    }

    /// <summary>The exact argument vector sent to the engine (always includes
    /// the three flags strata --serve requires). Exposed for protocol tests.</summary>
    public IReadOnlyList<string> BuildArguments()
    {
        var args = new List<string>
        {
            "--serve",
            "--pack", _launch.PackPath,
            "--spec", _launch.SpecTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
            "--mtp", _launch.MtpDir,
            "--prefill", _launch.PrefillChunk.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrEmpty(_launch.NativeShard)) { args.Add("--native"); args.Add(_launch.NativeShard); }
        if (!string.IsNullOrEmpty(_launch.PleGguf)) { args.Add("--ple-gguf"); args.Add(_launch.PleGguf); }
        if (_launch.MaxContext > 0) { args.Add("--max-context"); args.Add(_launch.MaxContext.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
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
                        throw new InvalidOperationException($"strata emitted malformed READY line: {line}");
                    MaxContext = ctx;
                    CanStop = fields.Contains("stop", StringComparer.Ordinal);
                    return;
                }
                else if (line.StartsWith("ERR", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException($"strata error during startup: {line}");
                }
            }
            throw new InvalidOperationException(
                "strata exited before READY; stderr tail: " + string.Join(" | ", StderrTail.TakeLast(10)));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"strata did not emit READY within {_launch.ReadyTimeoutSeconds}s; " +
                "stderr tail: " + string.Join(" | ", StderrTail.TakeLast(10)));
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
        catch (IOException) { /* child exited */ }
        catch (ObjectDisposedException) { /* shutdown */ }
    }

    /// <summary>POC-facing one-shot generation, carrying prefix reuse and token ids.</summary>
    public async Task<GenerationResult> GenerateAsync(
        string prompt, GenerationOptions options, CancellationToken ct = default)
    {
        await _genLock.WaitAsync(ct);
        try { return await RunGenerationAsync(prompt, options, ct); }
        finally { _genLock.Release(); }
    }

    private async Task<GenerationResult> RunGenerationAsync(
        string prompt, GenerationOptions options, CancellationToken ct)
    {
        var stdout = _stdout ?? throw new InvalidOperationException("not started");
        var stdin = _stdin ?? throw new InvalidOperationException("not started");

        var tokenIds = _tokenize?.Invoke(prompt)
            ?? throw new InvalidOperationException("strata requires a tokenizer; call SetTokenizer first");
        var sb = new StringBuilder();
        sb.Append("GEN ").Append(options.MaxTokens);
        if (options.Temperature > 0) sb.Append(" temperature=").Append(options.Temperature.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        if (options.TopP < 1f) sb.Append(" top_p=").Append(options.TopP.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
        sb.Append(' ').Append(string.Join(',', tokenIds));
        // Exactly one newline: WriteLineAsync owns it (never append a newline yourself).
        await stdin.WriteLineAsync(sb.ToString().AsMemory(), ct);

        var sw = Stopwatch.StartNew();
        uint reused = 0;
        var generated = new List<uint>();
        string? line;
        while ((line = await stdout.ReadLineAsync(ct)) != null)
        {
            if (line.StartsWith("T ", StringComparison.Ordinal))
            {
                if (uint.TryParse(line.AsSpan(2).Trim(), out var id)) generated.Add(id);
            }
            else if (line.StartsWith("RESUME ", StringComparison.Ordinal))
            {
                if (uint.TryParse(line.AsSpan(7).Trim(), out var n)) reused = n;
            }
            else if (line.StartsWith("DONE", StringComparison.Ordinal)) break;
            else if (line.StartsWith("ERR", StringComparison.Ordinal))
                throw new InvalidOperationException($"strata error: {line}");
            // INFO / PP / blank lines are progress noise — ignore.
        }
        sw.Stop();
        ReusedPrefixTokens = reused;

        return new GenerationResult
        {
            Text = _decode?.Invoke(generated) ?? string.Join(' ', generated.Select(id => id.ToString())),
            TokenIds = generated,
            TokensGenerated = (uint)generated.Count,
            ElapsedMs = sw.ElapsedMilliseconds,
            ReusedPrefixTokens = reused,
        };
    }

    // ── V2 streaming adapter surface (HydraHeadWorker) ────────────────────────

    public async IAsyncEnumerable<TokenEventPayload> ExecuteAsync(
        ExecRequestPayload request,
        string prompt,
        [EnumeratorCancellation] CancellationToken ct)
    {
        await _genLock.WaitAsync(ct);
        try
        {
            var result = await RunGenerationAsync(prompt, new GenerationOptions
            {
                MaxTokens = request.MaxTokens,
                Temperature = request.Temperature,
                TopP = request.TopP,
                RequestId = request.PromptHash,
            }, ct);

            for (var i = 0; i < result.TokenIds.Count; i++)
                yield return new TokenEventPayload(request.PromptHash, (uint)(i + 1),
                    (ulong)(prompt.Length + i), 0f);
        }
        finally { _genLock.Release(); }
    }

    public async Task AbortAsync(ulong requestId, byte reason, CancellationToken ct)
    {
        var stdin = _stdin ?? throw new InvalidOperationException("not started");
        if (!CanStop) return; // engine did not advertise STOP support
        await stdin.WriteLineAsync("STOP".AsMemory(), ct);
    }

    /// <summary>Graceful shutdown: QUIT, reap the child, join the stderr drainer.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        try
        {
            if (_stdin != null) await _stdin.WriteLineAsync("QUIT".AsMemory(), ct);
            _process?.WaitForExit(5000);
            if (_stderrDrain != null) await _stderrDrain.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch { /* best effort */ }
        finally
        {
            _healthy = false;
            try { _stdin?.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
            try { _stdout?.Dispose(); } catch (IOException) { } catch (ObjectDisposedException) { }
            try { _process?.Dispose(); } catch (ObjectDisposedException) { }
            _stdin = null; _stdout = null; _process = null; _stderrDrain = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _genLock.Dispose();
    }
}

/// <summary>Launch configuration for a strata --serve process.</summary>
public sealed record StrataLaunchOptions
{
    public required string BinaryPath { get; init; }
    public required string PackPath { get; init; }
    /// <summary>MTP draft directory. Required by strata --serve (>= 2 spec tokens).</summary>
    public required string MtpDir { get; init; }
    public string? NativeShard { get; init; }
    public string? PleGguf { get; init; }
    /// <summary>--spec; strata --serve requires >= 2. Default 2.</summary>
    public int SpecTokens { get; init; } = 2;
    /// <summary>--prefill; strata --serve requires > 0. Default 512.</summary>
    public int PrefillChunk { get; init; } = 512;
    public int MaxContext { get; init; }
    /// <summary>Startup READY deadline; strata can take minutes to load experts.</summary>
    public int ReadyTimeoutSeconds { get; init; } = 300;
    public Dictionary<string, string> Environment { get; init; } = new();
}
