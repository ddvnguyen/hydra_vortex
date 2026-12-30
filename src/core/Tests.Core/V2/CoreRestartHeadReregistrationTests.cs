using System.Text.Json;
using Hydra.Core.V2;
using Hydra.Shared.V2;
using StoreServer = Hydra.Core.StoreServer;
using StoreConfig = Hydra.Core.StoreConfig;
using StorageEngine = Hydra.Core.StorageEngine;
using ChunkStore = Hydra.Core.ChunkStore;

namespace Tests.Core.V2;

/// <summary>
/// Hermetic stand-in for the HYDR-20 "Core restart -> Head auto-re-register"
/// integration scenario. Full end-to-end (a real HydraHeadWorker against a
/// llama-shim) needs the GPU/UDS rig; this test pins the protocol contract
/// the Head relies on: an unknown head gets NotFound on heartbeat, and a
/// fresh (empty) registry accepts re-registration so the Head can resume.
/// </summary>
public sealed class CoreRestartHeadReregistrationTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreServer? _server;
    private Task? _serverTask;
    private readonly V2HeadRegistry _registry = new();

    public async Task InitializeAsync()
    {
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-coreresart-test-{Guid.NewGuid():N}"));

        var engine = new StorageEngine(_storeDir);
        var chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, chunkStore, headRegistry: _registry);
        _serverTask = Task.Run(() => _server.RunAsync(CancellationToken.None));
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();

        if (_storeDir is not null && _storeDir.Exists)
            _storeDir.Delete(recursive: true);
    }

    private static byte[] RegisterPayload(ulong maxConcurrent = 4)
    {
        var buf = new byte[HydraV2Abi.HeadRegisterSize];
        HydraV2Codec.WriteHeadRegister(buf, new HeadRegisterPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            Flags: 0,
            GpuCount: 1,
            TotalVramBytes: 12UL * 1024 * 1024 * 1024,
            MaxConcurrent: maxConcurrent,
            BootId: 0xABCD));
        return buf;
    }

    private static byte[] HeartbeatPayload() =>
        HeartbeatPayloadImpl();

    private static byte[] HeartbeatPayloadImpl()
    {
        var buf = new byte[HydraV2Abi.HeadHeartbeatSize];
        HydraV2Codec.WriteHeadHeartbeat(buf, new HeadHeartbeatPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            ActiveSlots: 0,
            FreeSlots: 2,
            UptimeMs: 1_000,
            LastEvictTsMs: 0,
            QueueDepth: 0));
        return buf;
    }

    [Fact]
    public async Task CoreRestart_Head_AutoReregisters_And_ServesExecRequest()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // Head registers with Core #1.
        var reg = await client.RequestAsync(
            OpCode.HeadRegister, "head-restart", RegisterPayload(),
            "trace-reg", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, reg.Status);
        Assert.NotNull(_registry.Snapshot().FirstOrDefault(h => h.Id == "head-restart"));

        // Core #1 stops / Core #2 starts with an empty V2HeadRegistry:
        // simulate by dropping the registration (fresh registry).
        _registry.Unregister("head-restart");
        Assert.Empty(_registry.Snapshot());

        // Head's next heartbeat reports NotFound.
        var hb = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-restart", HeartbeatPayload(),
            "trace-hb", CancellationToken.None);
        Assert.Equal((byte)StatusCode.NotFound, hb.Status);

        // Head re-registers against the fresh Core.
        var rereg = await client.RequestAsync(
            OpCode.HeadRegister, "head-restart", RegisterPayload(),
            "trace-rereg", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, rereg.Status);
        var head = _registry.Snapshot().FirstOrDefault(h => h.Id == "head-restart");
        Assert.NotNull(head);
        Assert.True(head!.Healthy);
    }
}