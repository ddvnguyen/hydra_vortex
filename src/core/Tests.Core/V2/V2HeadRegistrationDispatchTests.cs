using Hydra.Core.Extensions;
using Hydra.Core.Models;
using Hydra.Core.V2;
using Hydra.Shared.V2;
using Microsoft.Extensions.DependencyInjection;
using StoreServer = Hydra.Core.StoreServer;
using StoreConfig = Hydra.Core.StoreConfig;
using StorageEngine = Hydra.Core.StorageEngine;
using ChunkStore = Hydra.Core.ChunkStore;

namespace Tests.Core.V2;

/// <summary>
/// HYDR-9 P1: StoreServer dispatches HeadRegister (0x50) / HeadHeartbeat (0x51)
/// into V2HeadRegistry, and Program.cs shares that registry with the coordinator
/// V2 DI. Hermetic like StoreServerTests: a real StoreServer on an ephemeral port
/// driven by a real RpcClient — no hardware, no rig.
/// </summary>
public sealed class V2HeadRegistrationDispatchTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreServer? _server;
    private readonly V2HeadRegistry _heads = new();

    public async Task InitializeAsync()
    {
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-v2-dispatch-{Guid.NewGuid():N}"));

        var engine = new StorageEngine(_storeDir);
        var chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, chunkStore, metadata: null, heads: _heads);
        _ = Task.Run(() => _server.RunAsync(CancellationToken.None));
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        if (_server is not null)
            await _server.DisposeAsync();

        if (_storeDir is not null && _storeDir.Exists)
            _storeDir.Delete(recursive: true);
    }

    private static byte[] RegisterPayload(ushort abi = HydraV2Abi.AbiVersion, ulong maxConcurrent = 4)
    {
        var buf = new byte[HydraV2Abi.HeadRegisterSize];
        HydraV2Codec.WriteHeadRegister(buf, new HeadRegisterPayload(
            abi, 0, 1, 12UL << 30, maxConcurrent,
            (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
        return buf;
    }

    private static byte[] HeartbeatPayload(ushort abi = HydraV2Abi.AbiVersion, uint free = 2)
    {
        var buf = new byte[HydraV2Abi.HeadHeartbeatSize];
        var active = free <= 4 ? 4u - free : 0u;
        HydraV2Codec.WriteHeadHeartbeat(buf, new HeadHeartbeatPayload(
            abi, active, free, 1_000, 0, 0));
        return buf;
    }

    [Fact]
    public async Task HeadRegister_Valid_PopulatesRegistry()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "test-head-01", RegisterPayload(maxConcurrent: 4),
            "", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.NotNull(resp.Meta);
        Assert.Contains("\"slot_budget\":4", resp.Meta);

        Assert.True(_heads.TryGet("test-head-01", out var head));
        Assert.Equal(4, head.FreeSlots);
        Assert.True(head.Healthy);
        Assert.Equal(
            Environment.GetEnvironmentVariable("HYDRA_V2_ENGINE") ?? "llama-shim",
            head.Engine);
        Assert.False(string.IsNullOrWhiteSpace(head.SocketPath));
    }

    [Fact]
    public async Task HeadHeartbeat_RegisteredHead_UpdatesFreeSlots()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var reg = await client.RequestAsync(
            OpCode.HeadRegister, "hb-head", RegisterPayload(maxConcurrent: 4),
            "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, reg.Status);

        var hb = await client.RequestAsync(
            OpCode.HeadHeartbeat, "hb-head", HeartbeatPayload(free: 1),
            "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, hb.Status);

        Assert.True(_heads.TryGet("hb-head", out var head));
        Assert.Equal(1, head.FreeSlots);
        Assert.True(head.Healthy);
    }

    [Fact]
    public async Task HeadHeartbeat_UnknownHead_ReturnsNotFound()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadHeartbeat, "ghost-head", HeartbeatPayload(),
            "", CancellationToken.None);

        Assert.Equal((byte)StatusCode.NotFound, resp.Status);
        Assert.False(_heads.TryGet("ghost-head", out _));
    }

    [Fact]
    public async Task HeadRegister_WrongPayloadLength_BadRequest_ConnectionSurvives()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // 31 bytes instead of the ABI-locked 32: HydraV2Codec.EnsureSize throws
        // InvalidDataException, which the handler must convert to BadRequest
        // WITHOUT letting it escape (RpcServer would drop the connection).
        var bad = await client.RequestAsync(
            OpCode.HeadRegister, "bad-head", new byte[HydraV2Abi.HeadRegisterSize - 1],
            "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.BadRequest, bad.Status);

        var ok = await client.RequestAsync(
            OpCode.HeadRegister, "good-head", RegisterPayload(),
            "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, ok.Status);
        Assert.True(_heads.TryGet("good-head", out _));
    }

    [Fact]
    public async Task HeadRegister_AbiMismatch_ReturnsBadRequest()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "abi-head", RegisterPayload(abi: 99),
            "", CancellationToken.None);

        Assert.Equal((byte)StatusCode.BadRequest, resp.Status);
        Assert.False(_heads.TryGet("abi-head", out _));
    }

    [Fact]
    public async Task HeadRegister_BlankKey_ReturnsBadRequest()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "", RegisterPayload(), "", CancellationToken.None);

        Assert.Equal((byte)StatusCode.BadRequest, resp.Status);
    }

    [Fact]
    public async Task HeadRegister_WithoutRegistry_ReturnsNotImplemented()
    {
        // A StoreServer built without the shared registry (the pre-fix default)
        // must refuse head registration instead of silently dropping it.
        var dir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-v2-noreg-{Guid.NewGuid():N}"));
        try
        {
            var cfg = new StoreConfig { Host = "127.0.0.1", Port = 0, StoreDir = dir.FullName };
            await using var server = new StoreServer(cfg, new StorageEngine(dir), new ChunkStore(dir));
            _ = Task.Run(() => server.RunAsync(CancellationToken.None));
            await Task.Delay(300);

            await using var client = new RpcClient("127.0.0.1", server.Port);
            await client.ConnectAsync(CancellationToken.None);

            var resp = await client.RequestAsync(
                OpCode.HeadRegister, "orphan-head", RegisterPayload(),
                "", CancellationToken.None);

            Assert.Equal((byte)StatusCode.NotImplemented, resp.Status);
        }
        finally
        {
            if (dir.Exists)
                dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RpcRegisteredHead_IsRoutableByAffinityRouter()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "route-head", RegisterPayload(maxConcurrent: 2),
            "", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, resp.Status);

        // The router must see the RPC-registered head through the shared
        // registry. Engine mirrors the handler's env-derived default so the
        // AffinityRouter engine match holds regardless of the ambient env.
        var engine = Environment.GetEnvironmentVariable("HYDRA_V2_ENGINE") ?? "llama-shim";
        var template = CompatTuple.Create(engine, "abi1", "Qwen3.5-9B-Q4_K_M.gguf", "Q4_K_M");
        var tokens = V2Fixtures.Tokens(BlockHashChain.TokensPerBlock);
        var hashes = BlockHashChain.Compute(tokens, template.HashSeed);
        var router = new AffinityRouter(new PrefixDirectory());

        var decision = router.Route(template, hashes, tokens.Length, _heads);

        Assert.Equal("route-head", decision.HeadId);
        Assert.Equal("cold_route", decision.Reason);
        Assert.True(decision.IsFallback);
    }

    [Fact]
    public void AddCoordinator_SharesTheHeadRegistryInstance()
    {
        // Program.cs passes ONE registry to StoreServer and AddCoordinator; the
        // V2 DI must resolve that same instance, not a fresh one.
        var shared = new V2HeadRegistry();
        var services = new ServiceCollection();
        services.AddCoordinator(new CoordinatorConfig { Workers = [], V2Enabled = true }, shared);

        using var provider = services.BuildServiceProvider();
        Assert.Same(shared, provider.GetRequiredService<V2HeadRegistry>());
    }
}
