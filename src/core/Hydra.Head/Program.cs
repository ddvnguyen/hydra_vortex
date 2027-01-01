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
        var basaltOpts = new BasaltLaunchOptions { BinaryPath = Environment.GetEnvironmentVariable("BASALT_BINARY") ?? "basalt" };
        bool noThp = false;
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
            else if (args[i] == "--model" && i + 1 < args.Length) { basaltOpts = basaltOpts with { ModelPath = args[++i] }; }
            else if (args[i] == "--gpu" && i + 1 < args.Length) { basaltOpts = basaltOpts with { Gpu = args[++i] }; }
            else if (args[i] == "--max-context" && i + 1 < args.Length && int.TryParse(args[i + 1], out var mc)) { basaltOpts = basaltOpts with { MaxContext = mc }; i++; }
            else if (args[i] == "--kv" && i + 1 < args.Length) { basaltOpts = basaltOpts with { Kv = args[++i] }; }
            else if (args[i] == "--vram-reserve-mib" && i + 1 < args.Length && int.TryParse(args[i + 1], out var vr)) { basaltOpts = basaltOpts with { VramReserveMib = vr }; i++; }
            else if (args[i] == "--prefill-cpu-share" && i + 1 < args.Length && int.TryParse(args[i + 1], out var pcs)) { basaltOpts = basaltOpts with { PrefillCpuShare = pcs }; i++; }
            else if (args[i] == "--conversation-cache-mib" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ccm)) { basaltOpts = basaltOpts with { ConversationCacheMib = ccm }; i++; }
            else if (args[i] == "--conversation-cache-slots" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ccs)) { basaltOpts = basaltOpts with { ConversationCacheSlots = ccs }; i++; }
            else if (args[i] == "--conversation-cache-disk-mib" && i + 1 < args.Length && int.TryParse(args[i + 1], out var ccd)) { basaltOpts = basaltOpts with { ConversationCacheDiskMib = ccd }; i++; }
            else if (args[i] == "--grammar" && i + 1 < args.Length) { basaltOpts = basaltOpts with { Grammar = args[++i] }; }
            else if (args[i] == "--vision" && i + 1 < args.Length) { basaltOpts = basaltOpts with { Vision = args[++i] }; }
            else if (args[i] == "--no-thp") { noThp = true; }
        }
        basaltOpts = basaltOpts with { NoThp = noThp };

        Console.WriteLine($"Connecting to Hydra.Core at: {coreHost}:{corePort}");
        Console.WriteLine($"Engine adapter UDS: {engineUdsPath}");
        Console.WriteLine($"Head RPC endpoint: {headRpcUdsPath}");
        Console.WriteLine($"Total VRAM advertised: {totalVramBytes / (1024 * 1024 * 1024)} GiB");

        var worker = new HydraHeadWorker(coreHost, corePort, engineUdsPath, headRpcUdsPath, totalVramBytes, headId, slots, engine,
            engine.Equals("basalt", StringComparison.OrdinalIgnoreCase) ? basaltOpts : null);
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
