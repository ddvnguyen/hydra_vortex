using System.IO.Pipelines;
using Hydra.Shared;

namespace Tests.Shared;

public sealed class UdsTransportTests : IAsyncLifetime
{
    private string _socketPath = null!;
    private TestRpcServer? _server;
    private Task? _serverTask;

    public async Task InitializeAsync()
    {
        _socketPath = Path.Combine(Path.GetTempPath(), "hydra-uds-" + Guid.NewGuid() + ".sock");
        if (File.Exists(_socketPath)) File.Delete(_socketPath);
        _server = new TestRpcServer(_socketPath);
        _serverTask = Task.Run(() => _server.RunAsync(CancellationToken.None));
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null) await _server.DisposeAsync();
        if (_serverTask is not null) try { await _serverTask; } catch { }
        if (File.Exists(_socketPath)) File.Delete(_socketPath);
    }

    [Fact]
    public async Task UdsRoundTrip_NoHttp()
    {
        Assert.NotNull(_server);
        Assert.True(_server!.IsRunning);

        var client = new RpcClient(_socketPath);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(OpCode.Put, "uds-key", "hello-uds"u8.ToArray(), "trace-uds", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Equal("hello-uds"u8.ToArray(), resp.Payload);
    }
}
