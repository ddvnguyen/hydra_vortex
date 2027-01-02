using System.Runtime.InteropServices;
using Hydra.Head;

class Program
{
    static async Task Main(string[] args)
    {
        Console.WriteLine("Hydra.Head V2 worker starting...");

        var coreHost = args.Length > 0 ? args[0] : "localhost";
        var corePort = args.Length > 1 ? int.Parse(args[1]) : 9000;
        var engineUdsPath = args.Length > 2 ? args[2] : "/tmp/llama-shim.sock";
        var headRpcUdsPath = args.Length > 3 ? args[3] : "/tmp/hydra-head.sock";

        // Optional: --vram-gib <N> overrides the advertised total VRAM (GiB).
        // Defaults to 12 GiB (RTX 3060). P100 is 16 GiB; pass --vram-gib 16.
        string? headId = null;   // --head-id <name>; defaults to the machine name
        long totalVramBytes = 12L * 1024 * 1024 * 1024;
        int? slots = null;
        string? shimBin = null;
        string? shimModel = null;
        int? shimGpuLayers = null;
        int? shimCtx = null;
        int? shimSlots = null;
        string? shimShm = null;
        int? shimThreads = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--head-id" && i + 1 < args.Length) headId = args[++i];
            else if (args[i] == "--vram-gib" && i + 1 < args.Length && double.TryParse(args[i + 1], out var gib))
            {
                totalVramBytes = (long)(gib * 1024 * 1024 * 1024);
                i++;
            }
            else if (args[i] == "--slots" && i + 1 < args.Length && int.TryParse(args[i + 1], out var sl))
            {
                slots = sl;
                i++;
            }
            else if (args[i] == "--shim-bin" && i + 1 < args.Length) shimBin = args[++i];
            else if (args[i] == "--shim-model" && i + 1 < args.Length) shimModel = args[++i];
            else if (args[i] == "--shim-gpu-layers" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ngl))
            {
                shimGpuLayers = ngl;
                i++;
            }
            else if (args[i] == "--shim-ctx" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ctx))
            {
                shimCtx = ctx;
                i++;
            }
            else if (args[i] == "--shim-slots" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ssl))
            {
                shimSlots = ssl;
                i++;
            }
            else if (args[i] == "--shim-shm" && i + 1 < args.Length) shimShm = args[++i];
            else if (args[i] == "--shim-threads" && i + 1 < args.Length && int.TryParse(args[i + 1], out var thr))
            {
                shimThreads = thr;
                i++;
            }
        }

        var shimOptions = new LlamaShimOptions
        {
            BinaryPath = shimBin,
            ModelPath = shimModel,
            UdsPath = engineUdsPath,
            NGpuLayers = shimGpuLayers,
            ContextSize = shimCtx,
            Slots = shimSlots ?? slots,
            ShmName = shimShm,
            Threads = shimThreads,
        };

        Console.WriteLine($"Connecting to Hydra.Core at: {coreHost}:{corePort}");
        Console.WriteLine($"Engine adapter UDS: {engineUdsPath}");
        Console.WriteLine($"Head RPC endpoint: {headRpcUdsPath}");
        Console.WriteLine($"Total VRAM advertised: {totalVramBytes / (1024 * 1024 * 1024)} GiB");
        if (shimOptions.IsManaged)
            Console.WriteLine($"Supervising llama-shim: bin={shimOptions.BinaryPath} model={shimOptions.ModelPath}");
        else
            Console.WriteLine("Running in attach-only mode (external llama-shim)");

        var worker = new HydraHeadWorker(
            coreHost, corePort, engineUdsPath, headRpcUdsPath,
            totalVramBytes, headId, slots, shimOptions);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        using var sigtermReg = !OperatingSystem.IsWindows()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                Console.WriteLine("[Head] Received SIGTERM; initiating graceful shutdown");
                cts.Cancel();
            })
            : null;

        try
        {
            await worker.RunAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("Hydra.Head worker shutting down...");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Fatal error: {ex.Message}");
            Environment.ExitCode = 1;
        }
        finally
        {
            await worker.DisposeAsync();
        }
    }
}
