using System.Diagnostics;
using Hydra.Head;
using Hydra.Shared.V2;
using Xunit;

namespace Tests.Shared;

/// <summary>
/// Hermetic stdio protocol tests for HYDR-8. A shell script plays "strata
/// --serve": it records argv and stdin commands, floods stderr past the 64 KiB
/// pipe buffer before READY, and emits INFO/READY/RESUME/PP/T/DONE. No GPU, no
/// HTTP listener, no real strata binary is involved.
/// </summary>
public sealed class StrataPipeProtocolTests
{
    private const string MockScript = """
        #!/usr/bin/env bash
        # Mock strata --serve (hermetic). Records argv and each stdin command.
        printf '%s\n' "$@" > "$HYDRA_MOCK_ARGS"

        # Regression guard for the stderr deadlock: 70 KiB with no newline would
        # fill the pipe buffer and block the child before it can emit READY.
        head -c 70000 /dev/zero | tr '\0' 'x' >&2
        printf '\n' >&2

        printf 'INFO engine=0.1.29 kv=4096\n'
        printf 'READY 4096 stop\n'

        while IFS= read -r line; do
          printf '%s\n' "$line" >> "$HYDRA_MOCK_CMDS"
          case "$line" in
            GEN*)  printf 'RESUME 7\nPP 5 10 2 250\nT 11\nT 12\nDONE 2 2\n' ;;
            STOP)  printf 'INFO stop acknowledged\n' ;;
            QUIT)  exit 0 ;;
          esac
        done
        """;

    [Fact]
    public async Task StartAsync_AwaitsReadyHandshake_AndDrainsStderr()
    {
        using var mock = new MockStrata();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

        await mock.Adapter.StartAsync(cts.Token);

        Assert.True(mock.Adapter.IsHealthy);
        Assert.Equal(4096, mock.Adapter.MaxContext);
        Assert.True(mock.Adapter.CanStop);
        Assert.Equal("0.1.29", mock.Adapter.Info["engine"]);
        Assert.NotEmpty(mock.Adapter.StderrTail); // the 70 KiB flood was consumed

        var args = File.ReadAllLines(mock.ArgsPath);
        Assert.Contains("--serve", args);
        Assert.Equal("2", ArgValue(args, "--spec"));
        Assert.Equal("512", ArgValue(args, "--prefill"));
        Assert.Equal(mock.MtpDir, ArgValue(args, "--mtp"));
        Assert.NotEmpty(ArgValue(args, "--pack"));
    }

    [Fact]
    public async Task GenerateAsync_ParsesResumeAndTokens_WithExactlyOneNewlinePerCommand()
    {
        using var mock = new MockStrata();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await mock.Adapter.StartAsync(cts.Token);

        var result = await mock.Adapter.GenerateAsync("hello",
            new GenerationOptions { MaxTokens = 4 }, cts.Token);

        Assert.Equal(new uint[] { 11, 12 }, result.TokenIds);
        Assert.Equal(2u, result.TokensGenerated);
        Assert.Equal(7u, result.ReusedPrefixTokens);
        Assert.Equal("11 12", result.Text);

        var commands = File.ReadAllLines(mock.CmdsPath);
        var genLines = commands.Where(c => c.StartsWith("GEN ", StringComparison.Ordinal)).ToArray();
        Assert.Single(genLines);                     // no double newline / extra blank command
        Assert.StartsWith("GEN 4 ", genLines[0]);
        Assert.Contains("1,2,3", genLines[0]);       // tokenizer output reached the wire
        Assert.DoesNotContain(commands, c => c.Length == 0);
    }

    [Fact]
    public async Task AbortAsync_And_StopAsync_SendStopAndQuit()
    {
        using var mock = new MockStrata();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await mock.Adapter.StartAsync(cts.Token);

        await mock.Adapter.AbortAsync(1, 0, cts.Token);
        await mock.Adapter.StopAsync(cts.Token);

        var commands = File.ReadAllLines(mock.CmdsPath);
        Assert.Contains("STOP", commands);
        Assert.Contains("QUIT", commands);
        Assert.False(mock.Adapter.IsHealthy);
    }

    [Fact]
    public async Task ExecuteAsync_StreamsTokenEvents_AndExposesPrefixReuse()
    {
        using var mock = new MockStrata();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await mock.Adapter.StartAsync(cts.Token);

        var request = new ExecRequestPayload(HydraV2Abi.AbiVersion, 0, 0, 42UL, 4, 0f, 1f);
        var events = new List<TokenEventPayload>();
        await foreach (var ev in mock.Adapter.ExecuteAsync(request, "hello", cts.Token))
            events.Add(ev);

        Assert.Equal(2, events.Count);
        Assert.All(events, e => Assert.Equal(42UL, e.RequestId));
        Assert.Equal(1u, events[0].TokenCount);
        Assert.Equal(2u, events[1].TokenCount);
        Assert.Equal(7u, mock.Adapter.ReusedPrefixTokens);
    }

    private static string ArgValue(string[] args, string flag)
    {
        var i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : string.Empty;
    }

    private sealed class MockStrata : IDisposable
    {
        private readonly string _dir;
        public StrataPipeAdapter Adapter { get; }
        public string ArgsPath { get; }
        public string CmdsPath { get; }
        public string MtpDir { get; }

        public MockStrata()
        {
            _dir = Path.Combine(Path.GetTempPath(), "hydra-strata-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_dir);
            var script = Path.Combine(_dir, "fake-strata.sh");
            ArgsPath = Path.Combine(_dir, "argv.txt");
            CmdsPath = Path.Combine(_dir, "commands.txt");
            MtpDir = Path.Combine(_dir, "mtp");
            File.WriteAllText(script, MockScript);
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);

            Adapter = new StrataPipeAdapter(new StrataLaunchOptions
            {
                BinaryPath = script,
                PackPath = Path.Combine(_dir, "pack.gguf"),
                MtpDir = MtpDir,
                ReadyTimeoutSeconds = 20,
                Environment = new Dictionary<string, string>
                {
                    ["HYDRA_MOCK_ARGS"] = ArgsPath,
                    ["HYDRA_MOCK_CMDS"] = CmdsPath,
                },
            }, _ => new uint[] { 1, 2, 3 }, ids => string.Join(' ', ids));
        }

        public void Dispose()
        {
            Adapter.DisposeAsync().AsTask().GetAwaiter().GetResult();
            try { Directory.Delete(_dir, recursive: true); } catch { /* best effort */ }
        }
    }
}
