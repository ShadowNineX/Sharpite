using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Shell action and progress contracts without accessing the native shell.</summary>
public sealed class ShellIntegrationTests
{
    /// <summary>A host-defined profile changes the child directory and environment without widening window grants.</summary>
    [Fact]
    public async Task NamedProfileStartsTrustedChildWithConfiguredSettings()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-shell-profile-");
        try
        {
            var executable = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe") : "/bin/sh";
            var options = new ShellCommandOptions();
            options.FixedArguments = OperatingSystem.IsWindows() ? ["/d", "/c", "cd & echo %SHARPITE_PROFILE_PROBE%"]
                : ["-c", "pwd; printf '%s\\n' \"$SHARPITE_PROFILE_PROBE\""];
            options.Environment["SHARPITE_PROFILE_PROBE"] = "default";
            options.AddProfile("safe", profile => { profile.WorkingDirectory = fixture.FullName; profile.Environment["SHARPITE_PROFILE_PROBE"] = "profile-value"; });
            var command = ShellCommand.Create(executable, options);
            var allowed = new WindowOptions("allowed").AllowCommand("worker", ShellAccess.Execute).AllowCommandProfile("worker", "safe");
            var denied = new WindowOptions("denied").AllowCommand("worker", ShellAccess.Execute);
            Assert.True(allowed.AllowsCommandProfile("worker", "safe"));
            Assert.False(allowed.AllowsCommandProfile("other", "safe"));
            Assert.False(denied.AllowsCommandProfile("worker", "safe"));
            Assert.Throws<ShellAccessException>(() => command.Prepare([], "unknown"));
            var start = command.Prepare([], "safe");
            Assert.Equal(fixture.FullName, start.WorkingDirectory);
            using var child = Process.Start(start)!;
            var output = child.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var error = child.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            await child.WaitForExitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(0, child.ExitCode);
            var text = await output;
            Assert.Contains(fixture.Name, text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("profile-value", text, StringComparison.Ordinal);
            Assert.Equal("", await error);
            Assert.Equal("default", command.Prepare([]).Environment["SHARPITE_PROFILE_PROBE"]);
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Profile wire data cannot carry arbitrary launch settings or duplicate fields.</summary>
    [Fact]
    public void ProfileWireOnlyAcceptsNameAndArguments()
    {
        using var valid = JsonDocument.Parse("""{"args":["one"],"profile":"safe"}""");
        var (args, profile) = Window.ShellArguments(valid.RootElement);
        Assert.Equal("safe", profile);
        Assert.Equal("one", args[0].GetString());
        using var extra = JsonDocument.Parse("""{"args":[],"profile":"safe","cwd":"/tmp"}""");
        Assert.Throws<ArgumentException>(() => Window.ShellArguments(extra.RootElement));
        using var duplicate = JsonDocument.Parse("""{"args":[],"profile":"safe","profile":"other"}""");
        Assert.Throws<ArgumentException>(() => Window.ShellArguments(duplicate.RootElement));
    }
    /// <summary>Action identifiers and titles must obey the registered input limits.</summary>
    [Fact]
    public void ValidatesActionDefinitions()
    {
        var actions = new AppActionBuilder().Item("valid_-09", " Title ");
        Assert.Throws<ArgumentException>(() => actions.Item("bad id", "Title"));
        Assert.Throws<ArgumentException>(() => actions.Item(new string('a', 65), "Title"));
        Assert.Throws<ArgumentException>(() => actions.Item("bad", "Line\nbreak"));
        Assert.Throws<ArgumentException>(() => actions.Item("long", new string('x', 129)));
        Assert.Throws<ArgumentException>(() => actions.Item("valid_-09", "Duplicate"));
        for (var i = 0; i < 9; i++) actions.Item($"id{i}", "Task");
        Assert.Throws<InvalidOperationException>(() => actions.Item("eleventh", "Task"));
    }

    /// <summary>Selection preserves order and punctuation and rejects unknown or duplicate IDs.</summary>
    [Fact]
    public void SelectionPreservesOrderAndReservedCharacters()
    {
        var actions = new AppActionBuilder().Item("first", "  A & B = 100%  ").Item("second", "C; D");
        var selected = actions.Select(["second", "first"]);
        Assert.Equal(("second", "C; D"), selected[0]);
        Assert.Equal(("first", "A & B = 100%"), selected[1]);
        Assert.Empty(actions.Select([]));
        Assert.Throws<ArgumentException>(() => actions.Select(["first", "first"]));
        Assert.Throws<ArgumentException>(() => actions.Select(["unknown"]));
    }

    /// <summary>Cold and later activation only accept one exact registered argument.</summary>
    [Fact]
    public void ActivationRejectsTamperedArguments()
    {
        var actions = new AppActionBuilder().Item("open", "Open");
        Assert.Equal("open", actions.FromArguments(["--sharpite-action=open"]));
        Assert.Null(actions.FromArguments([]));
        Assert.Null(actions.FromArguments(["--sharpite-action=unknown"]));
        Assert.Null(actions.FromArguments(["--sharpite-action=open", "extra"]));
        Assert.Null(actions.FromArguments(["--sharpite-action=open%00"]));
        Assert.Null(actions.FromArguments(["--sharpite-action=Open"]));
        Assert.Null(actions.FromArguments(["prefix--sharpite-action=open"]));
        using var app = SharpiteApp.CreateBuilder(["--sharpite-action=open"])
            .UseAppActions(a => a.Item("open", "Open")).Build();
        Assert.Equal("open", app.InitialAppAction);
    }

    /// <summary>Callbacks receive registered actions; later invocations also raise the event.</summary>
    [Fact]
    public void DispatchesOnlyRegisteredActions()
    {
        var calls = new List<string>();
        using var app = SharpiteApp.CreateBuilder().UseAppActions(a => a.Item("open", "Open", _ => calls.Add("callback"))).Build();
        app.AppActionInvoked += id => calls.Add(id);
        app.InvokeAppAction("open", initial: true);
        app.InvokeAppAction("unknown");
        app.InvokeAppAction(null);
        app.InvokeAppAction("open");
        Assert.Equal(["callback", "callback", "open"], calls);
    }

    /// <summary>Taskbar progress accepts only valid percentages and states.</summary>
    [Fact]
    public void ValidatesProgressStates()
    {
        Assert.Equal(Feature.Progress, Window.ProgressFeature(0, TaskbarProgressState.Normal));
        Assert.Equal(Feature.ProgressPaused, Window.ProgressFeature(100, TaskbarProgressState.Paused));
        Assert.Equal(Feature.ProgressError, Window.ProgressFeature(50, TaskbarProgressState.Error));
        Assert.Throws<ArgumentOutOfRangeException>(() => Window.ProgressFeature(-1, TaskbarProgressState.Normal));
        Assert.Throws<ArgumentOutOfRangeException>(() => Window.ProgressFeature(101, TaskbarProgressState.Normal));
        Assert.Throws<ArgumentOutOfRangeException>(() => Window.ProgressFeature(50, (TaskbarProgressState)42));
    }
}
