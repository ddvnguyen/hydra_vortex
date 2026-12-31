using System.Text.Json;
using Hydra.Core.V2;
using Hydra.Shared.V2;
using StoreServer = Hydra.Core.StoreServer;
using StoreConfig = Hydra.Core.StoreConfig;
using StorageEngine = Hydra.Core.StorageEngine;
using ChunkStore = Hydra.Core.ChunkStore;

namespace Tests.Core.V2;

/// <summary>
/// HYDR-13: HEAD_REGISTER (0x50) / HEAD_HEARTBEAT (0x51) dispatch in
/// StoreServer. Covers the happy path (head lands in V2HeadRegistry with the
/// slot-budget meta), every BadRequest branch, the no-registry V1 deployment
/// (status-only Ok), and frame-sync recovery: a rejected frame must never
/// desync the connection, so a well-formed follow-up on the same client
/// still succeeds.
/// </summary>
public sealed class HeadRegistrationTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreServer? _server;
    private Task? _serverTask;
    private readonly V2HeadRegistry _registry = new();

    public async Task InitializeAsync()
    {
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-headreg-test-{Guid.NewGuid():N}"));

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

    // ── payload builders ────────────────────────────────────────────────────

    private static byte[] RegisterPayload(
        ushort abiVersion = HydraV2Abi.AbiVersion,
        ulong maxConcurrent = 4)
    {
        var buf = new byte[HydraV2Abi.HeadRegisterSize];
        HydraV2Codec.WriteHeadRegister(buf, new HeadRegisterPayload(
            AbiVersion: abiVersion,
            Flags: 0,
            GpuCount: 2,
            TotalVramBytes: 32UL * 1024 * 1024 * 1024,
            MaxConcurrent: maxConcurrent,
            BootId: 0xABCD));
        return buf;
    }

    private static byte[] HeartbeatPayload(
        ushort abiVersion = HydraV2Abi.AbiVersion,
        uint freeSlots = 2)
    {
        var buf = new byte[HydraV2Abi.HeadHeartbeatSize];
        HydraV2Codec.WriteHeadHeartbeat(buf, new HeadHeartbeatPayload(
            AbiVersion: abiVersion,
            ActiveSlots: 2,
            FreeSlots: freeSlots,
            UptimeMs: 1_000,
            LastEvictTsMs: 0,
            QueueDepth: 0));
        return buf;
    }

    private V2HeadInfo? FindHead(string id) =>
        _registry.Snapshot().FirstOrDefault(h => h.Id == id);

    // ── HEAD_REGISTER (0x50) ────────────────────────────────────────────────

    [Fact]
    public async Task Register_ValidPayload_RegistersHead_AndReturnsSlotBudgetMeta()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "head-alpha", RegisterPayload(maxConcurrent: 4),
            "trace-reg-1", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.NotNull(resp.Meta);
        using (var doc = JsonDocument.Parse(resp.Meta))
        {
            Assert.Equal(4L, doc.RootElement.GetProperty("slot_budget").GetInt64());
            Assert.Equal((int)HydraV2Abi.AbiVersion, doc.RootElement.GetProperty("abi_version").GetInt32());
        }

        var head = FindHead("head-alpha");
        Assert.NotNull(head);
        Assert.True(head!.Healthy);
        Assert.Equal(4, head.FreeSlots);
        Assert.Equal("llama-shim", head.Engine);

        // Re-registering the same id overwrites: the newest budget wins.
        var resp2 = await client.RequestAsync(
            OpCode.HeadRegister, "head-alpha", RegisterPayload(maxConcurrent: 8),
            "trace-reg-2", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, resp2.Status);
        using (var doc = JsonDocument.Parse(resp2.Meta!))
        {
            Assert.Equal(8L, doc.RootElement.GetProperty("slot_budget").GetInt64());
        }

        var head2 = FindHead("head-alpha");
        Assert.NotNull(head2);
        Assert.Equal(8, head2!.FreeSlots);
        Assert.Single(_registry.Snapshot());
    }

    [Fact]
    public async Task Register_EmptyKey_ReturnsBadRequest_AndKeepsConnectionSynced()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "", RegisterPayload(),
            "trace-reg-empty", CancellationToken.None);

        Assert.Equal((byte)StatusCode.BadRequest, resp.Status);
        Assert.Empty(_registry.Snapshot());

        // The rejected frame must not desync the connection.
        var ok = await client.RequestAsync(
            OpCode.HeadRegister, "head-ok", RegisterPayload(),
            "trace-reg-ok", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, ok.Status);
        Assert.Single(_registry.Snapshot());
    }

    [Fact]
    public async Task Register_MalformedPayload_ReturnsBadRequest()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // Wrong size: the codec's EnsureSize guard rejects it.
        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "head-bad", new byte[8],
            "trace-reg-bad", CancellationToken.None);

        Assert.Equal((byte)StatusCode.BadRequest, resp.Status);
        Assert.Empty(_registry.Snapshot());

        // Still in sync afterwards.
        var ok = await client.RequestAsync(
            OpCode.HeadRegister, "head-ok", RegisterPayload(),
            "trace-reg-ok2", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, ok.Status);
    }

    [Fact]
    public async Task Register_AbiMismatch_ReturnsBadRequest()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.HeadRegister, "head-future", RegisterPayload(abiVersion: 99),
            "trace-reg-abi", CancellationToken.None);

        Assert.Equal((byte)StatusCode.BadRequest, resp.Status);
        Assert.Empty(_registry.Snapshot());
    }

    [Fact]
    public async Task Register_WithoutRegistry_AcknowledgesOk()
    {
        // V1-style deployment: StoreServer constructed without a V2HeadRegistry
        // must still acknowledge the frame (status-only Ok) so the head stays
        // alive, even though there is nowhere to record it.
        var dir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-headreg-noreg-{Guid.NewGuid():N}"));
        try
        {
            var engine = new StorageEngine(dir);
            var chunkStore = new ChunkStore(dir);
            var cfg = new StoreConfig
            {
                Host = "127.0.0.1",
                Port = 0,
                StoreDir = dir.FullName,
            };

            await using var server = new StoreServer(cfg, engine, chunkStore);
            _ = Task.Run(() => server.RunAsync(CancellationToken.None));
            await Task.Delay(300);

            await using var client = new RpcClient("127.0.0.1", server.Port);
            await client.ConnectAsync(CancellationToken.None);

            var resp = await client.RequestAsync(
                OpCode.HeadRegister, "head-noreg", RegisterPayload(),
                "trace-reg-noreg", CancellationToken.None);

            Assert.Equal((byte)StatusCode.Ok, resp.Status);
            Assert.True(string.IsNullOrEmpty(resp.Meta));
        }
        finally
        {
            if (dir.Exists)
                dir.Delete(recursive: true);
        }
    }

    // ── HEAD_HEARTBEAT (0x51) ───────────────────────────────────────────────

    [Fact]
    public async Task Heartbeat_KnownHead_UpdatesFreeSlots()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var reg = await client.RequestAsync(
            OpCode.HeadRegister, "head-hb", RegisterPayload(maxConcurrent: 4),
            "trace-hb-reg", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, reg.Status);

        var hb = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-hb", HeartbeatPayload(freeSlots: 2),
            "trace-hb-1", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, hb.Status);
        Assert.True(string.IsNullOrEmpty(hb.Meta)); // status-only response

        var head = FindHead("head-hb");
        Assert.NotNull(head);
        Assert.Equal(2, head!.FreeSlots);
        Assert.True(head.Healthy);
    }

    [Fact]
    public async Task Heartbeat_UnknownHead_ReturnsNotFound()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // A head whose register frame was lost stays invisible until it
        // re-registers; the heartbeat must not crash or create an entry.
        var hb = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-ghost", HeartbeatPayload(),
            "trace-hb-ghost", CancellationToken.None);

        Assert.Equal((byte)StatusCode.NotFound, hb.Status);
        Assert.Empty(_registry.Snapshot());
    }

    [Fact]
    public async Task Heartbeat_InvalidRequests_ReturnBadRequest_AndKeepConnectionSynced()
    {
        Assert.NotNull(_server);
        await using var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var emptyKey = await client.RequestAsync(
            OpCode.HeadHeartbeat, "", HeartbeatPayload(),
            "trace-hb-empty", CancellationToken.None);
        Assert.Equal((byte)StatusCode.BadRequest, emptyKey.Status);

        var badSize = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-x", new byte[HydraV2Abi.HeadHeartbeatSize - 4],
            "trace-hb-size", CancellationToken.None);
        Assert.Equal((byte)StatusCode.BadRequest, badSize.Status);

        var abiMismatch = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-x", HeartbeatPayload(abiVersion: 99),
            "trace-hb-abi", CancellationToken.None);
        Assert.Equal((byte)StatusCode.BadRequest, abiMismatch.Status);

        // Still in sync: a valid heartbeat after three rejections is processed
        // (NotFound because "head-x" never registered, but the connection stays
        // synced).
        var ok = await client.RequestAsync(
            OpCode.HeadHeartbeat, "head-x", HeartbeatPayload(),
            "trace-hb-ok", CancellationToken.None);
        Assert.Equal((byte)StatusCode.NotFound, ok.Status);
    }
}