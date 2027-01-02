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
    private readonly LlamaShimOptions _shimOptions;
    private readonly LlamaShimAdapterOptions _adapterOptions;
    private readonly TimeSpan _heartbeatInterval;
    private readonly LlamaShimSupervisor _supervisor;
    private readonly SemaphoreSlim _recoveryLock = new(1, 1);
    private RpcClient? _coreClient;
    private IEngineAdapter? _engineAdapter;
    private RpcServer? _rpcServer;
    private readonly CancellationTokenSource _stopCts = new();
    private CancellationTokenSource? _runCts;
    private long _bootId;
    private readonly DateTime _startTime;
    private int _maxConcurrentSlots = 4;
    private readonly bool _slotsExplicit;
    private readonly long _totalVramBytes;
    private int _activeSlots;
    private int _drainHeartbeatSent;
    private ulong _lastObservedInstanceId;
    private int _disposed;

    internal Func<CancellationToken, Task>? RpcServerRunnerOverride { get; set; }

    public long BootId => Interlocked.Read(ref _bootId);
    public LlamaShimSupervisor Supervisor => _supervisor;

    public HydraHeadWorker(string coreHost, int corePort, string engineUdsPath, string headRpcUdsPath,
        long totalVramBytes = 12L * 1024 * 1024 * 1024, string? headId = null, int? maxConcurrentSlots = null,
        LlamaShimOptions? shimOptions = null, LlamaShimAdapterOptions? adapterOptions = null,
        TimeSpan? heartbeatInterval = null)
    {
        _slotsExplicit = maxConcurrentSlots.HasValue;
        if (maxConcurrentSlots.HasValue) _maxConcurrentSlots = Math.Max(1, maxConcurrentSlots.Value);
        _headId = string.IsNullOrWhiteSpace(headId) ? Environment.MachineName : headId;
        _coreHost = coreHost;
        _corePort = corePort;
        _engineUdsPath = engineUdsPath;
        _headRpcUdsPath = headRpcUdsPath;
        _totalVramBytes = totalVramBytes;
        _bootId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        _startTime = DateTime.UtcNow;
        _shimOptions = shimOptions ?? new LlamaShimOptions { UdsPath = engineUdsPath };
        _adapterOptions = adapterOptions ?? new LlamaShimAdapterOptions();
        _heartbeatInterval = heartbeatInterval ?? TimeSpan.FromSeconds(5);
        _supervisor = new LlamaShimSupervisor(_shimOptions);
        _supervisor.ChildExitedUnexpectedly += OnShimExitedUnexpectedlyAsync;
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopCts.Token);
        _runCts = linkedCts;
        var token = linkedCts.Token;

        Console.WriteLine($"[Head] Boot ID: {BootId} (supervised={_supervisor.IsManaged})");

        try
        {
            await ConnectToCoreAsync(token);
            // Register last: Core routes to a Head as soon as it is registered.
            await InitializeEngineAdapterAsync(token);
            var rpcTask = RunRpcServerAsync(token);
            await RegisterWithCoreAsync(token);
            var heartbeatTask = HeartbeatLoopAsync(token);

            var first = await Task.WhenAny(heartbeatTask, rpcTask);
            await linkedCts.CancelAsync();

            try
            {
                await Task.WhenAll(heartbeatTask, rpcTask);
            }
            catch (OperationCanceledException) when (!first.IsFaulted)
            {
                Console.WriteLine("[Head] Shutdown signal received");
            }
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("[Head] Shutdown signal received");
        }
        finally
        {
            _runCts = null;
        }
    }

    private long RotateBootId()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        while (true)
        {
            var current = Interlocked.Read(ref _bootId);
            var next = now > current ? now : current + 1;
            if (Interlocked.CompareExchange(ref _bootId, next, current) == current)
                return next;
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

    private async Task<bool> RegisterWithCoreAsync(CancellationToken ct)
    {
        var bootId = BootId;
        Console.WriteLine($"[Head] Sending HEAD_REGISTER to Hydra.Core (bootId={bootId}, slots={_maxConcurrentSlots})");
        var registerPayload = new HeadRegisterPayload(
            AbiVersion: HydraV2Abi.AbiVersion,
            Flags: 0,
            GpuCount: 1,
            TotalVramBytes: (ulong)_totalVramBytes,
            MaxConcurrent: (ushort)_maxConcurrentSlots,
            BootId: (ulong)bootId,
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
                    Console.WriteLine($"[Head] Successfully registered with Hydra.Core (bootId={bootId})");
                    return true;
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
        return false;
    }

    private async Task InitializeEngineAdapterAsync(CancellationToken ct)
    {
        Console.WriteLine($"[Head] Initializing engine adapter for {_engineUdsPath}");
        var adapter = new LlamaShimAdapter(_engineUdsPath, _adapterOptions);
        adapter.UnhealthyDetected += OnAdapterUnhealthy;
        _engineAdapter = adapter;

        if (_supervisor.IsManaged)
        {
            await _supervisor.EnsureStartedAsync(ct);
            var ready = await adapter.WaitForReadyAsync(ct, () => _supervisor.IsProcessAlive);
            if (!ready)
            {
                // Initial spawn exited early or timed out; run supervised recovery loop.
                await RecoverEngineAsync("initial llama-shim startup failed", reregisterOnSuccess: false, ct);
                if (!adapter.IsHealthy)
                    throw new InvalidOperationException($"Failed to start supervised llama-shim at {_engineUdsPath}");
            }
            else
            {
                _supervisor.MarkHealthy();
            }
        }
        else
        {
            await adapter.StartAsync(ct);
        }

        await RefreshSlotCountAsync(ct);
        _lastObservedInstanceId = adapter.LastInstanceId;
        Console.WriteLine("[Head] Engine adapter initialized");
    }

    private async Task RefreshSlotCountAsync(CancellationToken ct)
    {
        if (!_slotsExplicit && _engineAdapter is IEngineAdapter adapter)
        {
            var slots = await adapter.GetSlotsAsync(ct);
            _maxConcurrentSlots = Math.Max(1, slots);
            Console.WriteLine($"[Head] Adopted engine slot count: {_maxConcurrentSlots}");
        }
    }

    private Task OnShimExitedUnexpectedlyAsync(string reason)
    {
        var token = _runCts?.Token ?? _stopCts.Token;
        if (token.IsCancellationRequested) return Task.CompletedTask;
        return Task.Run(() => RecoverEngineAsync(reason, reregisterOnSuccess: true, token), CancellationToken.None);
    }

    private void OnAdapterUnhealthy(string reason)
    {
        var token = _runCts?.Token ?? _stopCts.Token;
        if (token.IsCancellationRequested) return;
        _ = Task.Run(() => RecoverEngineAsync(reason, reregisterOnSuccess: true, token), CancellationToken.None);
    }

    private async Task SendDrainHeartbeatOnceAsync(CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _drainHeartbeatSent, 1) != 0)
            return;
        if (_coreClient is null) return;

        try
        {
            var uptime = DateTime.UtcNow - _startTime;
            var payload = new HeadHeartbeatPayload(
                AbiVersion: HydraV2Abi.AbiVersion,
                ActiveSlots: (uint)Math.Max(0, Volatile.Read(ref _activeSlots)),
                FreeSlots: 0,
                UptimeMs: (ulong)uptime.TotalMilliseconds,
                LastEvictTsMs: 0,
                QueueDepth: 0);
            var payloadBytes = new byte[HydraV2Abi.HeadHeartbeatSize];
            HydraV2Codec.WriteHeadHeartbeat(payloadBytes, payload);
            Console.WriteLine("[Head] Sending FreeSlots=0 drain heartbeat to Hydra.Core");
            await _coreClient.RequestAsync(OpCode.HeadHeartbeat, _headId,
                payloadBytes, traceId: "", ct,
                requestTimeoutOverride: TimeSpan.FromSeconds(10), payloadIdleBudget: null);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Head] Drain heartbeat failed: {ex.Message}");
        }
    }

    private async Task RecoverEngineAsync(string reason, bool reregisterOnSuccess, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref _disposed) != 0) return;

        if (!await _recoveryLock.WaitAsync(0, ct))
            return; // Another recovery pass is already in progress.

        try
        {
            if (_engineAdapter is LlamaShimAdapter adapter)
                adapter.MarkUnhealthy(reason, notify: false);

            if (reregisterOnSuccess)
                await SendDrainHeartbeatOnceAsync(ct);

            if (!_supervisor.IsManaged)
                return;

            while (!ct.IsCancellationRequested && !_supervisor.IsCircuitOpen)
            {
                var spawned = await _supervisor.RecoverAsync(reason, ct);
                if (!spawned) return;

                if (_engineAdapter is LlamaShimAdapter shimAdapter)
                {
                    var ready = await shimAdapter.WaitForReadyAsync(ct, () => _supervisor.IsProcessAlive);
                    if (!ready)
                    {
                        reason = "restarted llama-shim did not become ready";
                        continue;
                    }

                    await CompleteRecoveryAsync(shimAdapter, reregisterOnSuccess, ct);
                    return;
                }
                return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Head] Engine recovery failed: {ex.Message}");
        }
        finally
        {
            _recoveryLock.Release();
        }
    }

    private async Task CompleteRecoveryAsync(LlamaShimAdapter shimAdapter, bool reregister, CancellationToken ct)
    {
        await RefreshSlotCountAsync(ct);
        shimAdapter.MarkHealthy();
        _supervisor.MarkHealthy();
        _lastObservedInstanceId = shimAdapter.LastInstanceId;

        if (reregister)
        {
            var newBootId = RotateBootId();
            Console.WriteLine($"[Head] llama-shim recovered; rotated BootId={newBootId}, re-registering with Core");
            if (!await RegisterWithCoreAsync(ct))
                await ReconnectAndRegisterAsync(ct);
        }

        Interlocked.Exchange(ref _drainHeartbeatSent, 0);
    }

    private async Task ReconnectAndRegisterAsync(CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        int attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                try { if (_coreClient != null) await _coreClient.DisposeAsync(); } catch { }
                _coreClient = null;
                await ConnectToCoreAsync(ct);
                if (await RegisterWithCoreAsync(ct))
                {
                    Console.WriteLine("[Head] Reconnected and re-registered with Hydra.Core");
                    return;
                }
                Console.WriteLine("[Head] Reconnect: registration not yet successful; retrying with backoff");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[Head] Reconnect attempt failed: {ex.Message}; retrying with backoff");
            }

            var delaySeconds = Math.Min(16, 1 << Math.Min(attempt, 4));
            attempt++;
            try { await Task.Delay(TimeSpan.FromSeconds(delaySeconds), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        Console.WriteLine("[Head] Starting heartbeat loop");
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_heartbeatInterval, ct);

                if (_engineAdapter is ITokenTraceAdapter engine)
                {
                    var wasHealthy = engine.IsHealthy;
                    var probeOk = await engine.ProbeAsync(ct);
                    if (!probeOk || !engine.IsHealthy)
                    {
                        Console.WriteLine("[Head] Engine is not healthy or not answering; draining and skipping healthy heartbeat");
                        await RecoverEngineAsync("heartbeat probe failed", reregisterOnSuccess: true, ct);
                        continue;
                    }

                    // Attach-only mode: detect external shim restart or recovery and rotate BootId.
                    if (engine is LlamaShimAdapter shimAdapter)
                    {
                        var instId = shimAdapter.LastInstanceId;
                        var instanceChanged = _lastObservedInstanceId != 0 && instId != 0 && instId != _lastObservedInstanceId;
                        if (!wasHealthy || instanceChanged)
                        {
                            await CompleteRecoveryAsync(shimAdapter, reregister: true, ct);
                        }
                        else if (instId != 0)
                        {
                            _lastObservedInstanceId = instId;
                        }
                    }
                }
                else if (_engineAdapter is not { IsHealthy: true })
                {
                    await SendDrainHeartbeatOnceAsync(ct);
                    continue;
                }

                var uptime = DateTime.UtcNow - _startTime;
                var active = Math.Max(0, Volatile.Read(ref _activeSlots));
                var payload = new HeadHeartbeatPayload(
                    AbiVersion: HydraV2Abi.AbiVersion,
                    ActiveSlots: (uint)active,
                    FreeSlots: (uint)Math.Max(0, _maxConcurrentSlots - active),
                    UptimeMs: (ulong)uptime.TotalMilliseconds,
                    LastEvictTsMs: 0,
                    QueueDepth: 0);
                var payloadBytes = new byte[HydraV2Abi.HeadHeartbeatSize];
                HydraV2Codec.WriteHeadHeartbeat(payloadBytes, payload);
                var response = await _coreClient!.RequestAsync(OpCode.HeadHeartbeat, _headId,
                    payloadBytes, traceId: "", ct,
                    requestTimeoutOverride: TimeSpan.FromSeconds(10), payloadIdleBudget: null);
                if ((StatusCode)response.Status == StatusCode.NotFound)
                {
                    Console.WriteLine("[Head] Core reports unknown head (Core restarted); reconnecting");
                    await ReconnectAndRegisterAsync(ct);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Console.WriteLine($"[Head] Heartbeat failed: {ex.Message}; reconnecting");
                await ReconnectAndRegisterAsync(ct);
            }
        }
        Console.WriteLine("[Head] Heartbeat loop stopped");
    }

    private async Task RunRpcServerAsync(CancellationToken ct)
    {
        if (RpcServerRunnerOverride is not null)
        {
            await RpcServerRunnerOverride(ct);
            return;
        }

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
            throw new EngineUnavailableException("Engine adapter is not ready for token-trace execution");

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

    internal Task EvictSlotViaAdapterAsync(int slotId, CancellationToken ct)
    {
        if (_engineAdapter is IEngineAdapter adapter)
            return adapter.EvictSlotAsync(slotId, ct);
        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _stopCts.Cancel();
        if (_rpcServer is not null) await _rpcServer.DisposeAsync();
        if (_engineAdapter is not null) await _engineAdapter.DisposeAsync();
        await _supervisor.DisposeAsync();
        if (_coreClient is not null) await _coreClient.DisposeAsync();
        _recoveryLock.Dispose();
        _stopCts.Dispose();
        Console.WriteLine("[Head] Disposed");
    }
}
