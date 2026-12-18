using Xunit;

namespace Sharpite.Tests;

/// <summary>Shell action and progress contracts without accessing the native shell.</summary>
public sealed class ShellIntegrationTests
{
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
