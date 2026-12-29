using System.CommandLine;

namespace Sharpite.Cli;

/// <summary>Routes public commands and private MSBuild invocations.</summary>
internal sealed class CommandLine(ProjectCommands projects, Packaging packaging, DevelopmentSession development,
    DebianBundle debian, RpmBundle rpm, MacBundle mac, AppImageBundle appImage, PacmanBundle pacman,
    NsisBundle nsis, MsiBundle msi, MsixBundle msix)
{
    internal async Task<int> RunAsync(string[] args, CancellationToken token)
    {
        var root = new RootCommand("""
            Sharpite desktop development

            Create an app with dotnet new sharpite -n MyApp --frontend html
            Choose html, vite, react, vue, svelte, razor or razor-interop.
            For Vite-based projects, run bun install --cwd frontend once.
            Run dev, doctor or bindings from the app folder or any subfolder.
            """)
        {
            Dev(args), Bindings(), Doctor(), Bundle(), Icons(), UpdateCommands.Create(), CheckPortCommand.Create(),
            InstallerInspection.Create(), ShellCompletion.Create(), Assets(), Session("session"), Session("session-watch", watchDirectories: true)
        };

        if (args is [ShellCompletion.Request, var prefix, .. var previous] && prefix.StartsWith('x'))
        {
            ShellCompletion.WriteCandidates(root, prefix[1..], previous);
            return 0;
        }

        // Preserve literal @-prefixed arguments and SDK options such as -p:Name=Value.
        var parser = new ParserConfiguration { ResponseFileTokenReplacer = null, EnablePosixBundling = false };
        var result = root.Parse(args is [] or ["help"] ? ["--help"] : args, parser);
        if (result.Errors.Count > 0)
        {
            Console.Error.WriteLine("Sharpite: invalid arguments. Run sharpite --help for usage.");
            foreach (var error in result.Errors) Console.Error.WriteLine(error.Message);
            return 2;
        }

        // Program owns Ctrl+C cancellation, error reporting and the corresponding exit codes.
        var invocation = new InvocationConfiguration { EnableDefaultExceptionHandler = false, ProcessTerminationTimeout = null };
        return await result.InvokeAsync(invocation, token);
    }

    private static Option<string> ProjectOption() => new("--project")
    {
        Description = "Select a .csproj file or directory. Defaults to the nearest project in this folder or its parents.",
        HelpName = "path"
    };

    private Command Dev(string[] args)
    {
        var command = new Command("dev",
            "Start the same Debug session as dotnet run. Place app arguments after --. Press Ctrl+C to stop.")
        {
            TreatUnmatchedTokensAsErrors = false,
            Options =
            {
                ProjectOption(),
                new Option<string>("--configuration", "-c") { Description = "Build configuration to run." },
                new Option<bool>("--no-build") { Description = "Use an existing build." }
            }
        };
        // dotnet run owns the full SDK option set. Preserve order, separators and application arguments.
        command.SetAction((_, token) => projects.DevAsync(args[1..], token));
        return command;
    }

    private Command Bindings()
    {
        var project = ProjectOption();
        var watch = new Option<bool>("--watch") { Description = "Regenerate after C#, Razor and project edits." };
        var output = new Option<string>("--output", "-o", "-d")
        {
            HelpName = "directory",
            Description = "Export bindings.js and bindings.d.ts to a directory relative to this terminal or an absolute path."
        };
        var typescript = new Option<bool>("--typescript", "--ts", "-ts")
        {
            Description = "Export a standalone bindings.ts module. Defaults to bindings/ inside the frontend directory."
        };
        var command = new Command("bindings", "Refresh generated clients and IntelliSense without launching the app.")
        {
            project, watch, output, typescript
        };
        command.SetAction((result, token) => projects.BindingsAsync(result.GetValue(project), result.GetValue(watch),
            result.GetValue(output), result.GetValue(typescript), token));
        return command;
    }

    private Command Doctor()
    {
        var project = ProjectOption();
        var command = new Command("doctor", "Check the SDK, system webview and project frontend prerequisites.") { project };
        command.SetAction((result, token) => projects.DoctorAsync(result.GetValue(project), token));
        return command;
    }

    private static Command Icons()
    {
        var input = new Argument<string>("input") { Description = "PNG source, SVG source, or a JSON icon manifest." };
        var output = new Option<string>("--output", "-o") { Required = true, Description = "New output directory." };
        var name = new Option<string>("--name") { Description = "Linux icon name (default: app)." };
        var fit = new Option<string>("--fit") { Description = "Fit a non-square source using contain or cover." };
        fit.AcceptOnlyFromAmong("contain", "cover");
        var png = new Option<int[]>("--png", "-p") { Description = "Generate only these PNG sizes (1–1024 pixels). Repeat for each size." };
        var command = new Command("icons", "Generate Windows, macOS and Linux icons.") { input, output, name, fit, png };
        command.SetAction(result => IconGenerator.Generate(result.GetRequiredValue(input), result.GetRequiredValue(output),
            result.GetValue(name) ?? "app", result.GetValue(fit), result.GetValue(png) ?? []));
        return command;
    }

    private Command Bundle() => new("bundle", "Create a native package from published application files.")
    {
        BundleCommand("deb", "Bundle a published Linux app using dpkg-deb.", "Published Linux app directory.", debian.BuildAsync),
        BundleCommand("rpm", "Bundle a published Linux app using rpmbuild.", "Published Linux app directory.", rpm.BuildAsync),
        WindowsSetupInstaller(),
        WindowsInstaller(),
        Msix(),
        Pacman(),
        AppImage(),
        BundleCommand("app", "Assemble a published macOS app into an application bundle.", "Published macOS app directory.", mac.BuildAsync),
        DiskImage()
    };

    private Command Pacman()
    {
        var input = new Option<string>("--input") { Required = true, Description = "Published Linux app directory." };
        var manifest = new Option<string>("--manifest") { Required = true, Description = "Arch package metadata in JSON." };
        var output = new Option<string>("--output", "-o") { Description = "New output directory for the package, recipe and source archive." };
        var recipeOnly = new Option<bool>("--recipe-only") { Description = "Generate the recipe and source archive without building the package." };
        var command = new Command("pacman", "Bundle a published Linux app and generate an Arch package recipe.")
        {
            input, manifest, output, recipeOnly
        };
        command.SetAction((result, token) => pacman.BuildAsync(result.GetRequiredValue(input),
            result.GetRequiredValue(manifest), result.GetValue(output), result.GetValue(recipeOnly), token));
        return command;
    }

    private Command AppImage()
    {
        var input = new Option<string>("--input") { Required = true, Description = "Self-contained Linux publish directory." };
        var manifest = new Option<string>("--manifest") { Required = true, Description = "AppImage metadata in JSON." };
        var runtime = new Option<string>("--runtime") { Required = true, Description = "Local AppImage type 2 runtime for the target architecture." };
        var output = new Option<string>("--output", "-o") { Description = "Destination .AppImage path. Defaults to the current directory." };
        var command = new Command("appimage", "Bundle a published Linux app and its webview libraries into an AppImage.")
        {
            input, manifest, runtime, output
        };
        command.SetAction((result, token) => appImage.BuildAsync(result.GetRequiredValue(input),
            result.GetRequiredValue(manifest), result.GetRequiredValue(runtime), result.GetValue(output), token));
        return command;
    }

    private static Option<string> SignCommandOption() => new("--sign-command")
    {
        Description = "Trusted JSON command to sign the staged application and finished installer."
    };

    private Command WindowsSetupInstaller()
    {
        var input = new Option<string>("--input") { Required = true, Description = "Published Windows app directory." };
        var manifest = new Option<string>("--manifest") { Required = true, Description = "Package metadata in JSON." };
        var output = new Option<string>("--output", "-o") { Description = "Destination .exe path. Defaults to the current directory." };
        var sign = SignCommandOption();
        var command = new Command("nsis", "Build a Windows setup executable using NSIS.") { input, manifest, output, sign };
        command.SetAction((result, token) => nsis.BuildAsync(result.GetRequiredValue(input),
            result.GetRequiredValue(manifest), result.GetValue(output), token, result.GetValue(sign)));
        return command;
    }

    private Command WindowsInstaller()
    {
        var input = new Option<string>("--input") { Required = true, Description = "Published Windows app directory." };
        var manifest = new Option<string>("--manifest") { Required = true, Description = "Package metadata in JSON." };
        var output = new Option<string>("--output", "-o") { Description = "Destination .msi path. Defaults to the current directory." };
        var authoring = new Option<string>("--emit-authoring")
        {
            Description = "Export relocatable WiX source and staged files to a new directory without building an MSI."
        };
        var acceptEula = new Option<string>("--accept-wix-eula")
        {
            Description = "Pass the WiX EULA ID you explicitly accept, such as wix7."
        };
        var sign = SignCommandOption();
        var command = new Command("msi", "Build a Windows Installer package using WiX.")
        {
            input, manifest, output, acceptEula, authoring, sign
        };
        command.SetAction((result, token) => msi.BuildAsync(result.GetRequiredValue(input),
            result.GetRequiredValue(manifest), result.GetValue(output), result.GetValue(acceptEula), token,
            result.GetValue(authoring), result.GetValue(sign)));
        return command;
    }

    private Command Msix()
    {
        var input = new Option<string>("--input") { Required = true, Description = "Published Windows app directory." };
        var manifest = new Option<string>("--manifest") { Description = "Authored AppxManifest.xml. Use either --manifest or --metadata." };
        var metadata = new Option<string>("--metadata") { Description = "Generate an AppxManifest.xml and artwork from JSON metadata." };
        var output = new Option<string>("--output", "-o") { Description = "Destination .msix path. Defaults to the current directory." };
        var command = new Command("msix", "Build an unsigned Windows MSIX package using MakeAppx.")
        {
            input, manifest, metadata, output
        };
        command.SetAction((result, token) => msix.BuildAsync(result.GetRequiredValue(input), result.GetValue(manifest),
            result.GetValue(metadata), result.GetValue(output), token));
        return command;
    }

    private static Command BundleCommand(string format, string description, string source,
        Func<string, string, string?, CancellationToken, Task<int>> build, string? extension = null)
    {
        var input = new Option<string>("--input") { Required = true, Description = source };
        var manifest = new Option<string>("--manifest") { Required = true, Description = "Package metadata in JSON." };
        var output = new Option<string>("--output", "-o") { Description = $"Destination .{extension ?? format} path. Defaults to the current directory." };
        var command = new Command(format, description) { input, manifest, output };
        command.SetAction((result, token) => build(result.GetRequiredValue(input),
            result.GetRequiredValue(manifest), result.GetValue(output), token));
        return command;
    }

    private Command DiskImage()
    {
        var input = new Option<string>("--input") { Required = true, Description = "Completed macOS .app bundle." };
        var output = new Option<string>("--output", "-o") { Description = "Destination .dmg file. Defaults to the current directory." };
        var volumeName = new Option<string>("--volume-name") { Description = "Mounted volume name. Defaults to the app bundle name." };
        var command = new Command("dmg", "Wrap a macOS app bundle in a disk image with an Applications link.") { input, output, volumeName };
        command.SetAction((result, token) => mac.DiskImageAsync(result.GetRequiredValue(input), result.GetValue(output),
            result.GetValue(volumeName), token));
        return command;
    }

    private Command Assets()
    {
        var options = new Argument<string[]>("options") { CaptureRemainingTokens = true };
        var command = new Command("assets") { Hidden = true, Arguments = { options } };
        command.SetAction((result, token) => packaging.CreateAsync(result.GetRequiredValue(options), token));
        return command;
    }

    private Command Session(string name, bool watchDirectories = false)
    {
        // MSBuild already separated SDK options from app arguments. Never parse app flags as CLI options.
        var options = new Argument<string[]>("options") { CaptureRemainingTokens = true };
        var command = new Command(name) { Hidden = true, Arguments = { options } };
        command.SetAction((result, token) =>
        {
            if (result.GetRequiredValue(options) is not
                [var project, var mode, var generated, var entry, var config, var framework, var rid, var frontend, .. var pass] ||
                !rid.StartsWith("rid=", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Sharpite: invalid arguments for the development session.");
                return Task.FromResult(2);
            }
            return development.RunAsync(new(project, mode, generated, entry, config, framework, rid[4..], frontend, pass, watchDirectories), token);
        });
        return command;
    }
}
