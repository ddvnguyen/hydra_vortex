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
        string engine = "llama-shim";
        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--head-id" && i + 1 < args.Length) headId = args[++i];
            else if (args[i] == "--engine" && i + 1 < args.Length) engine = args[++i];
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
        }

        Console.WriteLine($"Connecting to Hydra.Core at: {coreHost}:{corePort}");
        Console.WriteLine($"Engine adapter UDS: {engineUdsPath}");
        Console.WriteLine($"Head RPC endpoint: {headRpcUdsPath}");
        Console.WriteLine($"Total VRAM advertised: {totalVramBytes / (1024 * 1024 * 1024)} GiB");

        var worker = new HydraHeadWorker(coreHost, corePort, engineUdsPath, headRpcUdsPath, totalVramBytes, headId, slots, engine);
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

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
            Environment.Exit(1);
        }
        finally
        {
            await worker.DisposeAsync();
        }
    }
}
