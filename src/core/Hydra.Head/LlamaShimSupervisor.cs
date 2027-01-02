using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Hydra.Head;

/// <summary>
/// Configuration for supervising a local llama-shim child process inside Hydra.Head.
/// When <see cref="BinaryPath"/> or <see cref="ModelPath"/> is omitted, the supervisor
/// operates in attach-only mode for local debugging against an externally managed shim.
/// </summary>
public sealed record LlamaShimOptions
{
    public string? BinaryPath { get; init; }
    public string? ModelPath { get; init; }
    public required string UdsPath { get; init; }
    public int? NGpuLayers { get; init; }
    public int? ContextSize { get; init; }
    public int? Slots { get; init; }
    public string? ShmName { get; init; }
    public int? Threads { get; init; }
    public IReadOnlyList<string>? ExtraArgs { get; init; }
    public TimeSpan InitialBackoff { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaxBackoff { get; init; } = TimeSpan.FromSeconds(30);
    public TimeSpan StableUptimeReset { get; init; } = TimeSpan.FromSeconds(30);
    public int MaxConsecutiveFailures { get; init; } = 5;
    public TimeSpan StopGracePeriod { get; init; } = TimeSpan.FromSeconds(5);

    public bool IsManaged =>
        !string.IsNullOrWhiteSpace(BinaryPath) && !string.IsNullOrWhiteSpace(ModelPath);
}

/// <summary>
/// Owns the lifecycle of the local llama-shim process: cleans stale UDS/SHM files,
/// spawns the child inheriting Hydra.Head's CPU affinity (taskset), monitors for
/// unexpected exits, escalates SIGTERM to SIGKILL on wedged children, and applies
/// exponential backoff with a restart-loop circuit breaker.
/// </summary>
public sealed class LlamaShimSupervisor : IAsyncDisposable
{
    private const int SIGTERM = 15;

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int pid, int sig);

    private readonly LlamaShimOptions _options;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;
    private CancellationTokenSource? _monitorCts;
    private Task? _monitorTask;
    private DateTimeOffset? _lastHealthyAt;
    private int _consecutiveFailures;
    private int _restartCount;
    private volatile bool _circuitOpen;
    private volatile bool _intentionalStop;
    private int _disposed;

    public LlamaShimSupervisor(LlamaShimOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public bool IsManaged => _options.IsManaged;
    public bool IsCircuitOpen => _circuitOpen;
    public int RestartCount => Volatile.Read(ref _restartCount);

    public int? CurrentProcessId
    {
        get
        {
            var p = Volatile.Read(ref _process);
            try { return p is { HasExited: false } ? p.Id : null; }
            catch { return null; }
        }
    }

    public bool IsProcessAlive
    {
        get
        {
            var p = Volatile.Read(ref _process);
            try { return p is { HasExited: false }; }
            catch { return false; }
        }
    }

    /// <summary>Raised asynchronously when the supervised child exits unexpectedly.</summary>
    public event Func<string, Task>? ChildExitedUnexpectedly;

    public void MarkHealthy()
    {
        _lastHealthyAt = DateTimeOffset.UtcNow;
    }

    /// <summary>Ensures the supervised llama-shim process is started. No-op in attach-only mode.</summary>
    public async Task EnsureStartedAsync(CancellationToken ct)
    {
        if (!IsManaged) return;

        await _gate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            if (IsProcessAlive) return;

            CleanupStaleFiles();
            SpawnLocked();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Terminates any existing/wedged child (SIGTERM -> grace -> SIGKILL), cleans stale
    /// UDS/SHM files, applies exponential backoff, and spawns a fresh child unless the
    /// restart-loop circuit breaker has tripped.
    /// </summary>
    public async Task<bool> RecoverAsync(string reason, CancellationToken ct)
    {
        if (!IsManaged) return false;

        await _gate.WaitAsync(ct);
        try
        {
            if (Volatile.Read(ref _disposed) != 0 || ct.IsCancellationRequested)
                return false;

            if (_circuitOpen)
            {
                Console.WriteLine($"[ShimSupervisor] Circuit breaker is open; refusing restart (reason={reason})");
                return false;
            }

            await TerminateLockedAsync(ct);
            CleanupStaleFiles();

            if (_lastHealthyAt.HasValue &&
                (DateTimeOffset.UtcNow - _lastHealthyAt.Value) >= _options.StableUptimeReset)
            {
                _consecutiveFailures = 0;
            }
            _lastHealthyAt = null;

            _consecutiveFailures++;
            if (_consecutiveFailures > _options.MaxConsecutiveFailures)
            {
                _circuitOpen = true;
                Console.WriteLine(
                    $"[ShimSupervisor] Circuit breaker tripped after {_consecutiveFailures} consecutive failures " +
                    $"(limit={_options.MaxConsecutiveFailures}); keeping head drained");
                return false;
            }

            var backoff = ComputeBackoff(_consecutiveFailures);
            Console.WriteLine(
                $"[ShimSupervisor] Recovering llama-shim (reason={reason}, failure={_consecutiveFailures}/{_options.MaxConsecutiveFailures}, backoff={backoff.TotalMilliseconds:F0}ms)");
            if (backoff > TimeSpan.Zero)
                await Task.Delay(backoff, ct);

            CleanupStaleFiles();
            SpawnLocked();
            Interlocked.Increment(ref _restartCount);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync(CancellationToken ct = default)
    {
        if (!IsManaged) return;

        await _gate.WaitAsync(ct);
        try
        {
            await TerminateLockedAsync(ct);
            CleanupStaleFiles();
        }
        finally
        {
            _gate.Release();
        }
    }

    public void CleanupStaleFiles()
    {
        TryDeleteFile(_options.UdsPath);

        if (!string.IsNullOrWhiteSpace(_options.ShmName))
        {
            var shmFile = Path.Combine("/dev/shm", _options.ShmName.TrimStart('/'));
            TryDeleteFile(shmFile);
        }
    }

    private TimeSpan ComputeBackoff(int failureCount)
    {
        if (_options.InitialBackoff <= TimeSpan.Zero) return TimeSpan.Zero;
        var exponent = Math.Min(failureCount - 1, 10);
        var scaledMs = _options.InitialBackoff.TotalMilliseconds * (1 << exponent);
        var maxMs = Math.Max(_options.InitialBackoff.TotalMilliseconds, _options.MaxBackoff.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(Math.Min(scaledMs, maxMs));
    }

    private void SpawnLocked()
    {
        var psi = new ProcessStartInfo
        {
            FileName = _options.BinaryPath!,
            UseShellExecute = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false,
        };

        psi.ArgumentList.Add(_options.ModelPath!);
        psi.ArgumentList.Add(_options.UdsPath);
        if (_options.NGpuLayers.HasValue)
        {
            psi.ArgumentList.Add("--n-gpu-layers");
            psi.ArgumentList.Add(_options.NGpuLayers.Value.ToString());
        }
        if (_options.ContextSize.HasValue)
        {
            psi.ArgumentList.Add("--ctx");
            psi.ArgumentList.Add(_options.ContextSize.Value.ToString());
        }
        if (_options.Slots.HasValue)
        {
            psi.ArgumentList.Add("--slots");
            psi.ArgumentList.Add(_options.Slots.Value.ToString());
        }
        if (!string.IsNullOrWhiteSpace(_options.ShmName))
        {
            psi.ArgumentList.Add("--shm");
            psi.ArgumentList.Add(_options.ShmName);
        }
        if (_options.Threads.HasValue)
        {
            psi.ArgumentList.Add("--threads");
            psi.ArgumentList.Add(_options.Threads.Value.ToString());
        }
        if (_options.ExtraArgs is { Count: > 0 })
        {
            foreach (var arg in _options.ExtraArgs)
                psi.ArgumentList.Add(arg);
        }

        _intentionalStop = false;
        var proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"Failed to start llama-shim process '{_options.BinaryPath}'");

        Volatile.Write(ref _process, proc);
        Console.WriteLine($"[ShimSupervisor] Spawned llama-shim pid={proc.Id} uds={_options.UdsPath}");

        _monitorCts?.Cancel();
        _monitorCts?.Dispose();
        _monitorCts = new CancellationTokenSource();
        var monitorToken = _monitorCts.Token;
        _monitorTask = Task.Run(() => MonitorProcessAsync(proc, monitorToken));
    }

    private async Task MonitorProcessAsync(Process proc, CancellationToken ct)
    {
        try
        {
            await proc.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Fall through to check if it exited.
        }

        if (_intentionalStop || Volatile.Read(ref _disposed) != 0)
            return;

        int? exitCode = null;
        try { exitCode = proc.ExitCode; } catch { }
        var reason = $"llama-shim pid={proc.Id} exited unexpectedly (code={exitCode?.ToString() ?? "unknown"})";
        Console.WriteLine($"[ShimSupervisor] {reason}");

        var handler = ChildExitedUnexpectedly;
        if (handler is not null)
        {
            try { await handler(reason); }
            catch (Exception ex)
            {
                Console.WriteLine($"[ShimSupervisor] Unexpected-exit handler failed: {ex.Message}");
            }
        }
    }

    private async Task TerminateLockedAsync(CancellationToken ct)
    {
        _intentionalStop = true;
        _monitorCts?.Cancel();

        var proc = Interlocked.Exchange(ref _process, null);
        if (proc is null) return;

        try
        {
            if (!proc.HasExited)
            {
                var pid = proc.Id;
                var sentSigterm = TrySendSigterm(pid);
                if (sentSigterm)
                {
                    Console.WriteLine($"[ShimSupervisor] Sent SIGTERM to llama-shim pid={pid}; waiting up to {_options.StopGracePeriod.TotalSeconds:F1}s");
                    using var graceCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    graceCts.CancelAfter(_options.StopGracePeriod);
                    try
                    {
                        await proc.WaitForExitAsync(graceCts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        // Grace period expired or caller cancelled — escalate to SIGKILL below.
                    }
                }

                if (!proc.HasExited)
                {
                    Console.WriteLine($"[ShimSupervisor] Escalating to SIGKILL for llama-shim pid={pid}");
                    try { proc.Kill(entireProcessTree: true); } catch { }
                    using var killWaitCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                    try { await proc.WaitForExitAsync(killWaitCts.Token); } catch { }
                }
            }
        }
        catch (InvalidOperationException)
        {
            // Process already exited.
        }
        finally
        {
            proc.Dispose();
        }

        if (_monitorTask is not null)
        {
            try { await _monitorTask.WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            _monitorTask = null;
        }
    }

    private static bool TrySendSigterm(int pid)
    {
        if (OperatingSystem.IsWindows()) return false;
        try
        {
            return kill(pid, SIGTERM) == 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        await _gate.WaitAsync();
        try
        {
            if (IsManaged)
            {
                await TerminateLockedAsync(CancellationToken.None);
                CleanupStaleFiles();
            }
        }
        finally
        {
            _gate.Release();
            _monitorCts?.Dispose();
            _gate.Dispose();
        }
    }
}
