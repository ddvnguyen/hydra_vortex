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
            QUIT) exit 0 ;;
          esac
        done
        """;

    [Fact]
    public async Task StartAsync_AwaitsReadyHandshake()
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
        Assert.True(adapter.IsHealthy);
        Assert.Equal(4096, adapter.MaxContext);
        await adapter.StopAsync(cts.Token);
        try { Directory.Delete(dir, recursive: true); } catch { }
    }
}