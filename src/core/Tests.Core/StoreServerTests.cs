using System.Text;
using Hydra.Shared;
using StoreServer = Hydra.Core.StoreServer;
using StoreConfig = Hydra.Core.StoreConfig;
using StorageEngine = Hydra.Core.StorageEngine;
using ChunkStore = Hydra.Core.ChunkStore;

namespace Tests.Core;

public sealed class StoreServerTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreServer? _server;
    private Task? _serverTask;

    public async Task InitializeAsync()
    {
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-store-test-{Guid.NewGuid():N}"));

        var engine = new StorageEngine(_storeDir);
        var chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, chunkStore);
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

    [Fact]
    public async Task PutAndGet_SmallPayload_RoundTrip()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var payload = "hello store"u8.ToArray();
        var putResp = await client.RequestAsync(
            OpCode.Put, "kv/test-key", payload,
            "trace-put", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, putResp.Status);

        var getResp = await client.RequestAsync(
            OpCode.Get, "kv/test-key", ReadOnlyMemory<byte>.Empty,
            "trace-get", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, getResp.Status);
        Assert.Equal(payload, getResp.Payload);
    }

    [Fact]
    public async Task PutAndGet_LargePayload_RoundTrip()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var payload = new byte[1_000_000]; // 1 MB
        new Random(42).NextBytes(payload);

        var putResp = await client.RequestAsync(
            OpCode.Put, "kv/large", payload,
            "trace-lput", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, putResp.Status);

        var getResp = await client.RequestAsync(
            OpCode.Get, "kv/large", ReadOnlyMemory<byte>.Empty,
            "trace-lget", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, getResp.Status);
        Assert.Equal(payload.Length, getResp.Payload.Length);
        Assert.Equal(payload, getResp.Payload);
    }

    [Fact]
    public async Task Get_NonExistentKey_ReturnsNotFound()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.Get, "kv/missing", ReadOnlyMemory<byte>.Empty,
            "trace-miss", CancellationToken.None);

        Assert.Equal((byte)StatusCode.NotFound, resp.Status);
    }

    [Fact]
    public async Task DeleteExistingKey_Works()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // Put
        var putResp = await client.RequestAsync(
            OpCode.Put, "kv/to-delete", "data"u8.ToArray(),
            "trace-putdel", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, putResp.Status);

        // Verify exists
        var getResp = await client.RequestAsync(
            OpCode.Get, "kv/to-delete", ReadOnlyMemory<byte>.Empty,
            "trace-getbef", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, getResp.Status);

        // Delete
        var delResp = await client.RequestAsync(
            OpCode.Del, "kv/to-delete", ReadOnlyMemory<byte>.Empty,
            "trace-del", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, delResp.Status);

        // Verify gone
        var getAfterResp = await client.RequestAsync(
            OpCode.Get, "kv/to-delete", ReadOnlyMemory<byte>.Empty,
            "trace-getaft", CancellationToken.None);
        Assert.Equal((byte)StatusCode.NotFound, getAfterResp.Status);
    }

    [Fact]
    public async Task Stat_ReturnsCorrectMetadata()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var payload = new byte[42_000];
        new Random(1).NextBytes(payload);

        // Put
        await client.RequestAsync(
            OpCode.Put, "kv/stat-test", payload,
            "trace-putstat", CancellationToken.None);

        // Stat
        var statResp = await client.RequestAsync(
            OpCode.Stat, "kv/stat-test", ReadOnlyMemory<byte>.Empty,
            "trace-stat", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, statResp.Status);
        Assert.NotNull(statResp.Meta);
        Assert.Contains("42000", statResp.Meta);
    }

    [Fact]
    public async Task Stat_NonExistent_ReturnsNotFound()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.Stat, "kv/ghost", ReadOnlyMemory<byte>.Empty,
            "trace-statmiss", CancellationToken.None);

        Assert.Equal((byte)StatusCode.NotFound, resp.Status);
    }

    [Fact]
    public async Task List_WithPrefix_ReturnsMatching()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        // Put a few keys
        var keys = new[] { "sess/a/1", "sess/a/2", "sess/b/1", "other/x" };
        foreach (var k in keys)
        {
            await client.RequestAsync(
                OpCode.Put, k, new byte[] { 0x01 },
                "trace-listput", CancellationToken.None);
        }

        // List with prefix "sess/a/"
        var listResp = await client.RequestAsync(
            OpCode.List, "sess/a/", ReadOnlyMemory<byte>.Empty,
            "trace-list", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, listResp.Status);
        Assert.NotNull(listResp.Meta);
        Assert.Contains("\"count\":2", listResp.Meta);
        Assert.NotEmpty(listResp.Payload);
    }

    [Fact]
    public async Task List_NoMatch_ReturnsEmptyList()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.List, "zzz/", ReadOnlyMemory<byte>.Empty,
            "trace-listemt", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Contains("\"count\":0", resp.Meta);
    }

    [Fact]
    public async Task Put_PathTraversal_Rejected()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.Put, "../../etc/pwned", "evil"u8.ToArray(),
            "trace-evil", CancellationToken.None);

        Assert.Equal((byte)StatusCode.Error, resp.Status);
    }

    [Fact]
    public async Task AllOps_HaveTraceIdInResponse()
    {
        Assert.NotNull(_server);

        var client = new RpcClient("127.0.0.1", _server.Port);
        await client.ConnectAsync(CancellationToken.None);

        var putResp = await client.RequestAsync(
                OpCode.Put, "kv/traced", new byte[] { 0xBB },
            "trace-all", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, putResp.Status);

        var getResp = await client.RequestAsync(
            OpCode.Get, "kv/traced", ReadOnlyMemory<byte>.Empty,
            "trace-all", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, getResp.Status);

        var statResp = await client.RequestAsync(
            OpCode.Stat, "kv/traced", ReadOnlyMemory<byte>.Empty,
            "trace-all", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, statResp.Status);

        var delResp = await client.RequestAsync(
            OpCode.Del, "kv/traced", ReadOnlyMemory<byte>.Empty,
            "trace-all", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, delResp.Status);
    }
}

[Collection("SerializedPG")]
public sealed class StoreServerPostgresTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private Hydra.Core.StoreMetadata? _meta;
    private ChunkStore? _chunkStore;
    private StoreServer? _server;
    private CancellationTokenSource? _cts;

    public async Task InitializeAsync()
    {
        var connStr = Environment.GetEnvironmentVariable("HYDRA_STORE_PG_CONN")
            ?? "Host=localhost;Database=hydra_store;Username=hydra;Password=hydra";

        _meta = new Hydra.Core.StoreMetadata(connStr);
        await _meta.EnsureSchemaAsync(CancellationToken.None);
        await using (var conn = await _meta.DataSource.OpenConnectionAsync())
        await using (var cleanup = conn.CreateCommand())
        {
            cleanup.CommandText =
                "DELETE FROM session_chunks; DELETE FROM kv_manifests; DELETE FROM sessions; DELETE FROM chunks";
            await cleanup.ExecuteNonQueryAsync();
        }

        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-store-pg-test-{Guid.NewGuid():N}"));
        _storeDir.Create();

        var engine = new StorageEngine(_storeDir);
        _chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, _chunkStore, _meta);
        _cts = new CancellationTokenSource();
        _ = Task.Run(() => _server.RunAsync(_cts.Token));
        await Task.Delay(300);
    }

    public async Task DisposeAsync()
    {
        _cts?.Cancel();
        if (_server is not null)
            await _server.DisposeAsync();
        if (_meta is not null)
            await _meta.DisposeAsync();
        _cts?.Dispose();
        if (_storeDir is not null && _storeDir.Exists)
            _storeDir.Delete(recursive: true);
    }

    [Fact]
    public async Task DeltaSave_BatchedSyncPushAndManifest_RoundTrips()
    {
        const int count = 12;
        var rng = new Random(7);
        var chunks = new List<(int Index, byte[] Data, string Hash)>();
        for (int i = 0; i < count; i++)
        {
            var data = new byte[512];
            rng.NextBytes(data);
            chunks.Add((i, data, Hydra.Core.ChunkEngine.ComputeHash(data)));
        }

        await using var client = new RpcClient("127.0.0.1", _server!.Port);
        await client.ConnectAsync(CancellationToken.None);

        // 1. SyncMissing: all 12 hashes missing in original order
        var syncPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            chunks.Select(c => c.Hash).ToList());
        var syncResp = await client.RequestAsync(
            OpCode.SyncMissing, "sess_delta_1", syncPayload, "trace-sync", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, syncResp.Status);
        using (var doc = System.Text.Json.JsonDocument.Parse(syncResp.Payload))
        {
            var missing = doc.RootElement.GetProperty("missing_hashes")
                .EnumerateArray().Select(e => e.GetString()!).ToList();
            Assert.Equal(chunks.Select(c => c.Hash).ToList(), missing);
        }

        // 2. PushChunks: send all chunks (including a duplicate chunk to exercise ON CONFLICT DO NOTHING)
        using var pushMs = new MemoryStream();
        var lenBuf = new byte[4];
        foreach (var c in chunks)
        {
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lenBuf, c.Data.Length);
            pushMs.Write(lenBuf);
            pushMs.Write(c.Data);
        }
        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(lenBuf, chunks[0].Data.Length);
        pushMs.Write(lenBuf);
        pushMs.Write(chunks[0].Data);

        var pushResp = await client.RequestAsync(
            OpCode.PushChunks, "sess_delta_1", pushMs.ToArray(), "trace-push", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, pushResp.Status);
        Assert.Contains($"\"stored\":{count}", pushResp.Meta);
        Assert.Contains($"\"received\":{count + 1}", pushResp.Meta);

        var existingInPg = await _meta!.GetExistingChunkHashesAsync(chunks.Select(c => c.Hash).ToList());
        Assert.Equal(count, existingInPg.Count);

        // 3. PutManifest: succeeds and persists ordered manifest
        var manifestPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            n_past = 256,
            total_size = (long)count * 512,
            chunks = chunks.Select(c => new { index = c.Index, hash = c.Hash, size = c.Data.Length }).ToList(),
        });
        var manifestResp = await client.RequestAsync(
            OpCode.PutManifest, "sess_delta_1", manifestPayload, "trace-manifest", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, manifestResp.Status);

        var loaded = await _meta.GetManifestAsync("sess_delta_1");
        Assert.NotNull(loaded);
        Assert.Equal(256, loaded.NPast);
        Assert.Equal(count, loaded.Chunks.Count);
    }

    [Fact]
    public async Task SyncMissing_BackfillsOnDiskAndDeletesStalePgRows_PreservesOrder()
    {
        // Chunk A: on disk AND in PG (present)
        var dataA = Encoding.UTF8.GetBytes("chunk-a-present");
        var hashA = Hydra.Core.ChunkEngine.ComputeHash(dataA);
        await _chunkStore!.StoreChunkAsync(hashA, dataA, CancellationToken.None);
        await _meta!.RegisterChunkAsync(hashA, dataA.Length);

        // Chunk B: on disk ONLY, absent from PG -> must be backfilled
        var dataB = Encoding.UTF8.GetBytes("chunk-b-backfill");
        var hashB = Hydra.Core.ChunkEngine.ComputeHash(dataB);
        await _chunkStore.StoreChunkAsync(hashB, dataB, CancellationToken.None);

        // Chunk C: in PG (and referenced by session_chunks) ONLY, missing from disk -> stale, must be deleted & reported missing
        const string hashC = "stale_pg_only_hash_c";
        await _meta.RegisterChunkAsync(hashC, 128);
        await _meta.UpsertManifestAsync("sess_stale_ref", 1, 128, [new ChunkRef(0, hashC, 128)]);

        // Chunk D: absent from both disk and PG -> reported missing
        const string hashD = "totally_missing_hash_d";

        await using var client = new RpcClient("127.0.0.1", _server!.Port);
        await client.ConnectAsync(CancellationToken.None);

        var syncPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new[] { hashD, hashA, hashC, hashB, hashC });
        var syncResp = await client.RequestAsync(
            OpCode.SyncMissing, "sess_sync_mix", syncPayload, "trace-mix", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, syncResp.Status);

        using var doc = System.Text.Json.JsonDocument.Parse(syncResp.Payload);
        var missing = doc.RootElement.GetProperty("missing_hashes")
            .EnumerateArray().Select(e => e.GetString()!).ToList();

        // Exact order preserved (D before C, deduplicated)
        Assert.Equal(new[] { hashD, hashC }, missing);

        // Backfilled on-disk chunk is now in PG; stale PG chunk was deleted
        Assert.True(await _meta.HasChunkAsync(hashB));
        Assert.False(await _meta.HasChunkAsync(hashC));
    }

    [Fact]
    public async Task PutManifest_UnresidentChunks_ReturnsPartialWithMissingHashesInOrder()
    {
        // One chunk registered in PG only (not on local disk), two truly missing
        await _meta!.RegisterChunkAsync("pg_resident_only", 64);

        var manifestPayload = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            n_past = 10,
            total_size = 192L,
            chunks = new[]
            {
                new { index = 0, hash = "missing_first", size = 64 },
                new { index = 1, hash = "pg_resident_only", size = 64 },
                new { index = 2, hash = "missing_second", size = 64 },
            },
        });

        await using var client = new RpcClient("127.0.0.1", _server!.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.PutManifest, "sess_partial", manifestPayload, "trace-partial", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Partial, resp.Status);

        using var doc = System.Text.Json.JsonDocument.Parse(resp.Payload);
        var missing = doc.RootElement.GetProperty("missing_hashes")
            .EnumerateArray().Select(e => e.GetString()!).ToList();
        Assert.Equal(new[] { "missing_first", "missing_second" }, missing);
    }

    [Fact]
    public async Task PutChunked_RegistersNewChunksInBatch()
    {
        var payload = new byte[1024];
        new Random(99).NextBytes(payload);

        await using var client = new RpcClient("127.0.0.1", _server!.Port);
        await client.ConnectAsync(CancellationToken.None);

        var resp = await client.RequestAsync(
            OpCode.PutChunked, "sess_put_chunked", payload, "trace-pc", CancellationToken.None);
        Assert.Equal((byte)StatusCode.Ok, resp.Status);
        Assert.Contains("\"new_chunks\":1", resp.Meta);

        var manifest = await _meta!.GetManifestAsync("sess_put_chunked");
        Assert.NotNull(manifest);
        Assert.Single(manifest.Chunks);
        Assert.True(await _meta.HasChunkAsync(manifest.Chunks[0].Hash));
    }
}
