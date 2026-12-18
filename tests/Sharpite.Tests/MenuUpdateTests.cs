using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks native menu updates without changing the desktop.</summary>
public sealed class MenuUpdateTests
{
    /// <summary>A popup command is valid only for the menu that created it, even with identical labels.</summary>
    [Fact]
    public void ReplacingTrayMenuInvalidatesPendingCommands()
    {
        var tray = new WindowsTrayMenu();
        tray.Replace("Open\nQuit");
        var first = tray.Generation;
        Assert.True(tray.IsCurrent(first));
        tray.Replace("Quit\nOpen");
        Assert.False(tray.IsCurrent(first));
        var second = tray.Generation;
        tray.Replace("Quit\nOpen");
        Assert.False(tray.IsCurrent(second));
        tray.Replace(null);
        Assert.False(tray.IsCurrent(tray.Generation));
    }

    /// <summary>A queued checkbox click cannot overwrite a replacement tray menu or run either action.</summary>
    [Fact]
    public void PendingCheckDoesNotRefreshAReplacedMenu()
    {
        bool stale = false, current = false;
        var builder = SharpiteApp.CreateBuilder([]).UseTray(t => t.Menu(m => m.Checkbox("Sync", false, _ => stale = true)));
        using var app = builder.Build();
        var tray = builder.Tray!;
        var previous = tray.Items;
        tray.Menu(m => m.Item("Quit", () => current = true));
        app.InvokeMenu(0, previous, 0);
        Assert.False(stale);
        Assert.False(current);
        app.InvokeMenu(0, tray.Items, 0);
        Assert.True(current);
    }

    /// <summary>A renamed checkbox dispatches the original callback with its new state.</summary>
    [Fact]
    public void UpdatesKeepCallbacksAndCheckboxState()
    {
        bool? result = null;
        var original = new MenuBuilder().Checkbox("Check", false, value => result = value).Id("check");
        var updated = original.Updated("check", "Renamed", isChecked: true, enabled: true);
        Assert.Contains("Renamed", updated.Labels);
        updated.Click(0, null!);
        Assert.False(result);
        Assert.Contains("Check", original.Labels);
    }

    /// <summary>Disabled commands cannot run even if an old native click arrives.</summary>
    [Fact]
    public void DisabledItemsDoNotInvokeCallbacks()
    {
        var called = false;
        var menu = new MenuBuilder().Item("Run", () => called = true).Id("run")
            .Updated("run", null, false, null);
        menu.Click(0, null!);
        Assert.False(called);
    }

    /// <summary>Identifiers and editable fields are checked before updating the menu.</summary>
    [Fact]
    public void DuplicateIdsAndInvalidUpdatesAreRejected()
    {
        var menu = new MenuBuilder().Item("One", () => { }).Id("same");
        Assert.Throws<ArgumentException>(() => menu.Item("Two", () => { }).Id("same"));
        Assert.Throws<KeyNotFoundException>(() => menu.Updated("missing", null, null, null));
        Assert.Throws<InvalidOperationException>(() => menu.Updated("same", null, null, true));
        Assert.Throws<ArgumentException>(() => menu.Updated("same", "bad\nlabel", null, null));
    }

    /// <summary>Items in different submenus share the same ID namespace.</summary>
    [Fact]
    public void DuplicateIdsAcrossSubmenusAreRejected()
    {
        var menu = new MenuBuilder().Item("One", () => { }).Id("shared");
        Assert.Throws<ArgumentException>(() => menu.Submenu("Group", child => child.Item("Two", () => { }).Id("shared")));
    }
}
