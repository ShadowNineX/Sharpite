namespace Sharpite.Cli;

internal static class Program
{
    internal static async Task<int> Main(string[] args)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
        try
        {
            var processes = new ProcessRunner(Environment.GetEnvironmentVariable("PATH"));
            var cli = new CommandLine(
                new ProjectCommands(processes), new Packaging(processes), new DevelopmentSession(processes),
                new DebianBundle(processes), new RpmBundle(processes), new MacBundle(processes), new AppImageBundle(processes),
                new PacmanBundle(processes), new NsisBundle(processes), new MsiBundle(processes), new MsixBundle(processes));
            return await cli.RunAsync(args, stop.Token);
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { return 130; }
        catch (Exception ex) { Console.Error.WriteLine($"Sharpite: {ex.Message}"); return 1; }
    }
}
