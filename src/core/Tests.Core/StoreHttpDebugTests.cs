using Hydra.Core;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Tests.Core;

public sealed class StoreHttpDebugTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreServer? _server;
    private HttpClient? _httpClient;
    private int _debugPort;
    private CancellationTokenSource? _cts;

    public async Task InitializeAsync()
    {
        // Reserve a genuinely free ephemeral port. The previous approach
        // (19500 + GetHashCode() % 200) is signed and yields a fixed
        // 19301-19699 window that collides when two dotnet test runs run
        // concurrently on the shared CI host (issue #547) — and this runner
        // can land on the shared self-hosted box when cloud is busy.
        _debugPort = GetFreeEphemeralPort();
        
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-store-http-test-{Guid.NewGuid():N}"));

        var engine = new StorageEngine(_storeDir);
        var chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            DebugHttpPort = _debugPort,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, chunkStore);
        
        _cts = new CancellationTokenSource();

        // Start the debug endpoint task (blocks until cancelled). The server
        // signals readiness via IHostApplicationLifetime.ApplicationStarted
        // (the onStarted callback), so we await it deterministically instead
        // of polling the port.
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = Task.Run(() => _server.StartDebugEndpointAsync(_cts.Token, () => started.TrySetResult()));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
    }

    public async Task DisposeAsync()
    {
        try
        {
            _cts?.Cancel();
            await Task.Delay(1000); // Wait for server to shut down
        }
        finally
        {
            _httpClient?.Dispose();
            if (_server is not null)
                await _server.DisposeAsync();
            _cts?.Dispose();
            if (_storeDir is not null && _storeDir.Exists)
                _storeDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GET_DevVersion_ReturnsOk()
    {
        Assert.NotNull(_httpClient);
        
        var response = await _httpClient.GetAsync($"http://127.0.0.1:{_debugPort}/version");
        
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("hydra-store", body);
    }

    [Fact]
    public async Task POST_DevGc_ReturnsOk()
    {
        Assert.NotNull(_httpClient);
        
        // Valid JSON with empty keep_sessions array
        var jsonBody = "{\"keep_sessions\":[]}";
        var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        
        var response = await _httpClient.PostAsync($"http://127.0.0.1:{_debugPort}/debug/gc", content);
        
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("chunks_removed", body);
    }

    [Fact]
    public async Task POST_DevGc_MissingKeepSessions_ReturnsOk()
    {
        Assert.NotNull(_httpClient);
        
        // JSON without keep_sessions field - body will be null, KeepSessions stays empty HashSet
        var jsonBody = "{}";
        var content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        
        var response = await _httpClient.PostAsync($"http://127.0.0.1:{_debugPort}/debug/gc", content);
        
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("chunks_removed", body);
    }

    [Fact]
    public async Task GET_DevDebug_ReturnsOk()
    {
        Assert.NotNull(_httpClient);
        
        var response = await _httpClient.GetAsync($"http://127.0.0.1:{_debugPort}/debug");
        
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("raw", body);
        Assert.Contains("chunks", body);
    }

    [Fact]
    public async Task GET_DevDebug_UnknownPath_ReturnsNotFound()
    {
        Assert.NotNull(_httpClient);
        
        var response = await _httpClient.GetAsync($"http://127.0.0.1:{_debugPort}/unknown");
        
        Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>
    /// Returns a port that is currently free on 127.0.0.1 by binding to
    /// port 0 and reading the OS-assigned ephemeral port. The listener is
    /// closed before the caller uses the port; the release-then-reuse
    /// window is tiny and acceptable for a unit test, and it completely
    /// avoids the fixed port range that used to collide between concurrent
    /// CI runs (issue #547).
    /// </summary>
    private static int GetFreeEphemeralPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

[Collection("SerializedPG")]
public sealed class StoreHttpDebugPostgresTests : IAsyncLifetime
{
    private DirectoryInfo? _storeDir;
    private StoreMetadata? _meta;
    private StoreServer? _server;
    private HttpClient? _httpClient;
    private int _debugPort;
    private CancellationTokenSource? _cts;

    public async Task InitializeAsync()
    {
        var connStr = Environment.GetEnvironmentVariable("HYDRA_STORE_PG_CONN")
            ?? "Host=localhost;Database=hydra_store;Username=hydra;Password=hydra";

        _meta = new StoreMetadata(connStr);
        await _meta.EnsureSchemaAsync(CancellationToken.None);
        await using (var conn = await _meta.DataSource.OpenConnectionAsync())
        await using (var cleanup = conn.CreateCommand())
        {
            cleanup.CommandText =
                "DELETE FROM session_chunks; DELETE FROM kv_manifests; DELETE FROM sessions; DELETE FROM chunks";
            await cleanup.ExecuteNonQueryAsync();
        }

        _debugPort = GetFreeEphemeralPort();
        _storeDir = new DirectoryInfo(
            Path.Combine(Path.GetTempPath(), $"hydra-store-http-pg-test-{Guid.NewGuid():N}"));
        _storeDir.Create();

        var engine = new StorageEngine(_storeDir);
        var chunkStore = new ChunkStore(_storeDir);
        var cfg = new StoreConfig
        {
            Host = "127.0.0.1",
            Port = 0,
            DebugHttpPort = _debugPort,
            StoreDir = _storeDir.FullName,
        };

        _server = new StoreServer(cfg, engine, chunkStore, _meta);
        _cts = new CancellationTokenSource();

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _ = Task.Run(() => _server.StartDebugEndpointAsync(_cts.Token, () => started.TrySetResult()));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(15));

        _httpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public async Task DisposeAsync()
    {
        try
        {
            _cts?.Cancel();
            await Task.Delay(500);
        }
        finally
        {
            _httpClient?.Dispose();
            if (_server is not null)
                await _server.DisposeAsync();
            if (_meta is not null)
                await _meta.DisposeAsync();
            _cts?.Dispose();
            if (_storeDir is not null && _storeDir.Exists)
                _storeDir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task GET_DevDebug_WithPostgresMetadata_ReturnsRecentSessionSummaries()
    {
        await _meta!.RegisterChunkAsync("dbg_chunk", 256);
        await _meta.UpsertManifestAsync("sess_dbg_older", 100, 4096, [new ChunkRef(0, "dbg_chunk", 256)]);
        await _meta.UpsertManifestAsync("sess_dbg_newer", 200, 8192, [new ChunkRef(0, "dbg_chunk", 256)]);

        await using (var conn = await _meta.DataSource.OpenConnectionAsync())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE sessions SET updated_at = now() - interval '2 minutes' WHERE session_id = 'sess_dbg_older';
                UPDATE sessions SET updated_at = now() - interval '1 minute'  WHERE session_id = 'sess_dbg_newer';
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        var response = await _httpClient!.GetAsync($"http://127.0.0.1:{_debugPort}/debug");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var body = await response.Content.ReadAsStringAsync();
        using var doc = System.Text.Json.JsonDocument.Parse(body);
        var sessions = doc.RootElement.GetProperty("sessions");
        Assert.Equal(2, sessions.GetArrayLength());

        Assert.Equal("sess_dbg_newer", sessions[0].GetProperty("session_id").GetString());
        Assert.Equal(200, sessions[0].GetProperty("n_past").GetInt32());
        Assert.Equal(8192L, sessions[0].GetProperty("total_size").GetInt64());

        Assert.Equal("sess_dbg_older", sessions[1].GetProperty("session_id").GetString());
        Assert.Equal(100, sessions[1].GetProperty("n_past").GetInt32());
        Assert.Equal(4096L, sessions[1].GetProperty("total_size").GetInt64());
    }

    private static int GetFreeEphemeralPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}
