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

        Console.WriteLine($"Connecting to Hydra.Core at: {coreHost}:{corePort}");
        Console.WriteLine($"Engine adapter UDS: {engineUdsPath}");
        Console.WriteLine($"Head RPC UDS: {headRpcUdsPath}");

        var worker = new HydraHeadWorker(coreHost, corePort, engineUdsPath, headRpcUdsPath);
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
