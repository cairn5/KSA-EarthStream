namespace EarthStream.Prefetch;

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        using var cts = new CancellationTokenSource();
        int presses = 0;
        Console.CancelKeyPress += (_, e) =>
        {
            // First Ctrl+C stops cleanly (queued work dropped, running bakes cancelled, cache closed); a second one kills.
            if (Interlocked.Increment(ref presses) > 1) return;
            e.Cancel = true;
            Console.Error.WriteLine("Ctrl+C: stopping (press again to kill). A rerun resumes from the cache.");
            cts.Cancel();
        };
        return await Cli.RunAsync(args, Console.Out, Console.Error, cts.Token).ConfigureAwait(false);
    }
}
