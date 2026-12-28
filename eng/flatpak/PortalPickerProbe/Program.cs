using Sharpite;

const string identity = "org.sharpite.PortalPickerCi";
if (!OperatingSystem.IsLinux() || !File.Exists("/.flatpak-info") ||
    Environment.GetEnvironmentVariable("FLATPAK_ID") != identity ||
    Environment.GetEnvironmentVariable("SHARPITE_CI_PORTAL_PICKER") != "1" ||
    args.Length != 2 || args.Any(path => !Path.IsPathFullyQualified(path)))
    throw new InvalidOperationException("Run the picker probe from its private Flatpak CI launcher.");

var candidate = args[0];
var decoy = args[1];
using var app = SharpiteApp.CreateBuilder(args).Identity(identity, "Sharpite portal qualification")
    .MainWindow(window => window.Title("Sharpite portal qualification").Size(450, 220))
    .Build();
Environment.ExitCode = 1;
var started = false;
app.WindowReady += async window =>
{
    if (window.Name != "main" || started) return;
    started = true;
    try
    {
        ExpectDenied(candidate);
        ExpectDenied(decoy);
        Console.WriteLine("READY: Sharpite portal cancel");
        if (await window.PickFileAsync(new FileDialogOptions { Title = "Sharpite portal cancel" }) is not null)
            throw new InvalidOperationException("The canceled picker returned a selection.");
        ExpectDenied(candidate);
        ExpectDenied(decoy);

        Console.WriteLine("READY: Sharpite portal choose");
        var selected = await window.PickFileAsync(new FileDialogOptions
        {
            Title = "Sharpite portal choose",
            Filters =
            [
                new() { Name = "Text documents", Extensions = ["txt", "text"] },
                new() { Name = "Archives", Extensions = ["zip", "7z"] },
            ],
        })
            ?? throw new InvalidOperationException("The OpenFile picker returned no selection.");
        var runtime = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR")
            ?? throw new InvalidOperationException("The sandbox had no runtime directory.");
        var documentPath = Path.GetRelativePath(Path.Combine(runtime, "doc"), selected).Split(Path.DirectorySeparatorChar);
        if (documentPath.Length != 2 || documentPath[0] is "" or "." or ".." ||
            documentPath[1] != Path.GetFileName(candidate))
            throw new InvalidOperationException("The chooser did not return the selected document portal path.");
        if (await File.ReadAllTextAsync(selected) != "Sharpite restricted portal payload")
            throw new InvalidOperationException("The selected portal document contents differed.");
        ExpectDenied(candidate);
        ExpectDenied(decoy);
        Console.WriteLine($"DOCUMENT: {selected}");
        Console.WriteLine("PASS: Flatpak managed picker canceled and read only the selected portal document");
        Environment.ExitCode = 0;
    }
    catch (Exception exception) { Console.Error.WriteLine(exception); }
    finally { app.Quit(); }
};
app.Run();

static void ExpectDenied(string path)
{
    try
    {
        using var file = File.OpenRead(path);
    }
    catch (FileNotFoundException) { return; }
    catch (DirectoryNotFoundException) { return; }
    catch (UnauthorizedAccessException) { return; }
    throw new InvalidOperationException("Flatpak could access a fixture host path without a document grant.");
}
