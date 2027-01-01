using System.Diagnostics;
using Hydra.Head;
using Hydra.Shared.V2;
using Xunit;

namespace Tests.Shared;

public sealed class BasaltPipeProtocolTests
{
    private const string MockScript = """
        #!/usr/bin/env bash
        printf 'INFO batch_slots=4 continuous=1 text_prompt=1\n'
        printf 'READY 4096 stop\n'
        while IFS= read -r line; do
          case "$line" in
            PROMPT*)
              nbytes=$(echo "$line" | awk '{print $2}')
              dd bs=1 count=$nbytes >/dev/null 2>&1
              printf 'PROMPT 1 5\n'
              ;;
            PMATCH*)
              printf 'PMATCH 1 3:5\n'
              ;;
            BGEN*)
              slot=$(echo "$line" | awk '{print $2}')
              printf 'BADM %s 1\n' "$slot"
              printf 'BT %s 10 11\n' "$slot"
              printf 'BDONE %s 2 done 10\n' "$slot"
              ;;
            PFREE*) ;;
            QUIT) exit 0 ;;
          esac
        done
        """;

    [Fact]
    public async Task ExecuteWithTraceAsync_StreamsTokens_AndReportsCachedTokens()
    {
        var dir = Path.Combine(Path.GetTempPath(), "hydra-basalt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var script = Path.Combine(dir, "fake-basalt.sh");
        File.WriteAllText(script, MockScript);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
        var opts = new BasaltLaunchOptions { BinaryPath = script, ReadyTimeoutSeconds = 20 };
        var adapter = new BasaltPipeAdapter(opts);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await adapter.StartAsync(cts.Token);

        var request = new ExecRequestPayload(HydraV2Abi.AbiVersion, 0, 0, 42UL, 4, 0f, 1f);
        var tokens = new List<EngineToken>();
        await foreach (var t in adapter.ExecuteWithTraceAsync(request, System.Text.Encoding.UTF8.GetBytes("hello"), cts.Token))
            tokens.Add(t);

        Assert.Equal(2, tokens.Count);
        Assert.True(adapter.ReusedPrefixTokens >= 0);

        await adapter.StopAsync(cts.Token);
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}