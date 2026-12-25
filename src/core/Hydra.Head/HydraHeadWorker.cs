using System.Runtime.CompilerServices;
using Hydra.Shared;
using Hydra.Shared.V2;

namespace Hydra.Head;

/// <summary>
/// Main Hydra.Head worker process. Registers with Hydra.Core, maintains
/// heartbeats, hosts an RpcServer for Main -> Head V2 control calls, and
/// dispatches execution requests to the engine adapter over UDS.
/// </summary>
public class HydraHeadWorker : IAsyncDisposable
{
    private readonly string _headId;
    private readonly string _coreHost;
    private readonly int _corePort;
    private readonly string _engineUdsPath;
    private readonly string _headRpcUdsPath;
    private RpcClient? _coreClient;
    private IEngineAdapter? _engineAdapter;
    private RpcServer? _rpcServer;
    private readonly CancellationTokenSource _stopCts = new();
    private readonly long _bootId;
    private readonly DateTime _startTime;
    private const int MaxConcurrentSlots = 4;
    private readonly long _totalVramBytes;
    private int _activeSlots;

    public HydraHeadWorker(string coreHost, int corePort, string engineUdsPath, string headRpcUdsPath,
        long totalVramBytes = 12L * 1024 * 1024 * 1024, string? headId = null)
    {
        _headId = string.IsNullOrWhiteSpace(headId) ? Environment.MachineName : headId;
        _coreHost = coreHost;
        _corePort = corePort;
        _engineUdsPath = engineUdsPath;
        _headRpcUdsPath = headRpcUdsPath;
        _totalVramBytes = totalVramBytes;
        _bootId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _startTime = DateTime.UtcNow;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        var token = linkedCts.Token;

        Console.WriteLine($"[Head] Boot ID: {_bootId}");

        await ConnectToCoreAsync(token);
        // Register last: Core routes to a Head as soon as it is registered.
        await InitializeEngineAdapterAsync(token);
        var rpcTask = RunRpcServerAsync(token);
        await RegisterWithCoreAsync(token);
        var heartbeatTask = HeartbeatLoopAsync(token);

        try
        {
            await Task.WhenAll(heartbeatTask, rpcTask);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[Head] Shutdown signal received");
        }
    }

    private async Task ConnectToCoreAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Connecting to Hydra.Core at {_coreHost}:{_corePort}");
        _coreClient = new RpcClient(_coreHost, _corePort);

        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                await _coreClient.ConnectAsync(ct);
                Console.WriteLine("[Head] Connected to Hydra.Core");
                return;
            }
            catch (Exception ex) when (attempt < 4)
            {
                Console.WriteLine($"[Head] Connection attempt {attempt + 1} failed: {ex.Message}");
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
            }
        }

        throw new InvalidOperationException("Failed to connect to Hydra.Core after 5 attempts");
    }

    private async Task RegisterWithCoreAsync(CancellationToken ct)
    {
        Console.WriteLine("[Head] Sending HEAD_REGISTER to Hydra.Core");
        var registerPayload = new HeadRegisterPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            Flags: 0,
            GpuCount: 1,
            TotalVramBytes: (ulong)_totalVramBytes,
            MaxConcurrent: MaxConcurrentSlots,
            BootId: (ulong)_bootId,
            Endpoint: _headRpcUdsPath);

        var endpointBytes = System.Text.Encoding.UTF8.GetByteCount(_headRpcUdsPath);
        var payloadBytes = new byte[HydraV2Abi.HeadRegisterSize + endpointBytes];
        HydraV2Codec.WriteHeadRegister(payloadBytes, registerPayload);

        // HYDR-13: registration must never take the head down. Core may still
        // be booting (or an older Core without 0x50/0x51 dispatch may be up),
        // so retry with exponential backoff and degrade to a warning: the head
        // keeps serving locally and stays invisible to V2 scheduling until a
        // later registration succeeds.
        const int maxAttempts = 5;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            try
            {
                var response = await _coreClient!.RequestAsync(
                    OpCode.HeadRegister, _headId, payloadBytes, traceId: "", ct,
                    requestTimeoutOverride: TimeSpan.FromSeconds(15), payloadIdleBudget: null);

                if ((StatusCode)response.Status == StatusCode.Ok)
                {
                    Console.WriteLine("[Head] Successfully registered with Hydra.Core");
                    return;
                }

                Console.WriteLine($"[Head] HEAD_REGISTER rejected by Core (status {response.Status}); attempt {attempt + 1}/{maxAttempts}");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Head] HEAD_REGISTER attempt {attempt + 1}/{maxAttempts} failed: {ex.Message}");
            }

            if (attempt < maxAttempts - 1)
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)), ct);
        }

        Console.WriteLine($"[Head] WARNING: not registered with Hydra.Core after {maxAttempts} attempts; continuing unregistered (V2 scheduling will not see this head)");
    }

    private async Task InitializeEngineAdapterAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Initializing engine adapter for {_engineUdsPath}");
        _engineAdapter = new LlamaShimAdapter(_engineUdsPath);
        await _engineAdapter.StartAsync(ct);
        Console.WriteLine("[Head] Engine adapter initialized");
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        Console.WriteLine("[Head] Starting heartbeat loop");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), ct);
                // No heartbeat without an engine: Core drops this Head from routing
                // and takes it back on the first heartbeat after the engine returns.
                if (_engineAdapter is ITokenTraceAdapter engine && !await engine.ProbeAsync(ct))
                {
                    Console.WriteLine("[Head] Engine is not answering; heartbeat skipped");
                    continue;
                }
                var uptime = DateTime.UtcNow - _startTime;
                var payload = new HeadHeartbeatPayload(
                    AbiVersion: HydraV2Abi.AbiVersion,
                    ActiveSlots: (ushort)_activeSlots,
                    FreeSlots: (ushort)Math.Max(0, MaxConcurrentSlots - _activeSlots),
                    UptimeMs: (ulong)uptime.TotalMilliseconds,
                    LastEvictTsMs: 0,
                    QueueDepth: 0);
                var payloadBytes = new byte[HydraV2Abi.HeadHeartbeatSize];
                HydraV2Codec.WriteHeadHeartbeat(payloadBytes, payload);
                await _coreClient!.RequestAsync(OpCode.HeadHeartbeat, _headId,
                    payloadBytes, traceId: "", ct);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Console.WriteLine($"[Head] Heartbeat failed: {ex.Message}"); }
        }
        Console.WriteLine("[Head] Heartbeat loop stopped");
    }

    private async Task RunRpcServerAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Hosting V2 RPC endpoint at {_headRpcUdsPath}");
        // "host:port" when Core is on another machine, otherwise a UDS path.
        var colon = _headRpcUdsPath.LastIndexOf(':');
        _rpcServer = !_headRpcUdsPath.Contains('/') && colon > 0
            ? new HeadRpcServer(this, _headRpcUdsPath[..colon], int.Parse(_headRpcUdsPath[(colon + 1)..]))
            : new HeadRpcServer(this, _headRpcUdsPath);
        await _rpcServer.RunAsync(ct);
    }

    /// <summary>Bridge a Main V2 EXEC_REQUEST to the engine, token by token.</summary>
    internal async IAsyncEnumerable<EngineToken> ExecuteViaAdapterAsync(
        ulong requestId, ExecRequestPayload exec, ReadOnlyMemory<byte> trace,
        Func<EngineExecInfo, Task> onAccepted, [EnumeratorCancellation] CancellationToken ct)
    {
        if (_engineAdapter is not ITokenTraceAdapter { IsHealthy: true } adapter)
            throw new InvalidOperationException("Engine adapter is not ready for token-trace execution");

        Interlocked.Increment(ref _activeSlots);
        var produced = 0;
        try
        {
            await foreach (var token in adapter.ExecuteWithTraceAsync(exec, trace, ct, onAccepted))
            {
                produced++;
                yield return token;
            }
        }
        finally
        {
            Interlocked.Decrement(ref _activeSlots);
            Console.WriteLine($"[Head] request {requestId} ended: {produced} tokens");
        }
    }

    internal Task AbortViaAdapterAsync(ulong requestId, byte reason, CancellationToken ct)
    {
        var adapter = _engineAdapter ?? throw new InvalidOperationException("Engine adapter not initialized");
        return adapter.AbortAsync(requestId, reason, ct);
    }

    public async ValueTask DisposeAsync()
    {
        _stopCts.Cancel();
        if (_rpcServer is not null) await _rpcServer.DisposeAsync();
        if (_engineAdapter is not null) await _engineAdapter.DisposeAsync();
        if (_coreClient is not null) await _coreClient.DisposeAsync();
        _stopCts.Dispose();
        Console.WriteLine("[Head] Disposed");
    }
}
