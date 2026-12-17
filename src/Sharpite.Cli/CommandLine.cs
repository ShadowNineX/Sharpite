using System.CommandLine;

namespace Sharpite.Cli;

/// <summary>Routes public commands and private MSBuild invocations.</summary>
internal sealed class CommandLine(ProjectCommands projects, Packaging packaging, DevelopmentSession development)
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
            Dev(args), Bindings(), Doctor(), Assets(), Session()
        };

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

    private Command Assets()
    {
        var options = new Argument<string[]>("options") { CaptureRemainingTokens = true };
        var command = new Command("assets") { Hidden = true, Arguments = { options } };
        command.SetAction((result, token) => packaging.CreateAsync(result.GetRequiredValue(options), token));
        return command;
    }

    private Command Session()
    {
        // MSBuild already separated SDK options from app arguments. Never parse app flags as CLI options.
        var options = new Argument<string[]>("options") { CaptureRemainingTokens = true };
        var command = new Command("session") { Hidden = true, Arguments = { options } };
        command.SetAction((result, token) =>
        {
            if (result.GetRequiredValue(options) is not
                [var project, var mode, var generated, var entry, var config, var framework, var rid, var frontend, .. var pass] ||
                !rid.StartsWith("rid=", StringComparison.Ordinal))
            {
                Console.Error.WriteLine("Sharpite: invalid arguments for the development session.");
                return Task.FromResult(2);
            }
            return development.RunAsync(new(project, mode, generated, entry, config, framework, rid[4..], frontend, pass), token);
        });
        return command;
    }
}
