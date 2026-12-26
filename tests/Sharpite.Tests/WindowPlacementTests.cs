using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks remembered state independently of the compositor.</summary>
public sealed class WindowPlacementTests
{
    /// <summary>Manual persistence remains opt-in and batch filters are snapshotted.</summary>
    [Fact]
    public void ConfiguresManualStateAndSnapshotsBatchSelection()
    {
        var options = new WindowOptions("test").ConfigureStatePersistence(WindowStateParts.Size | WindowStateParts.Visible,
            restoreOnStartup: false, saveOnClose: false);
        Assert.Equal(WindowStateParts.Size | WindowStateParts.Visible, options.RememberedParts);
        Assert.False(options.RestoreStateOnStartup);
        Assert.False(options.SaveStateOnClose);
        var names = new List<string> { "main", "preview" };
        var batch = new WindowStateBatchOptions { Names = names, Parts = WindowStateParts.Visible };
        var snapshot = batch.SnapshotNames();
        names.Clear();
        Assert.Equal(2, snapshot!.Count);
        Assert.Contains("main", snapshot);
        Assert.Throws<ArgumentOutOfRangeException>(() => new WindowStateBatchOptions { Parts = (WindowStateParts)128 }.SnapshotNames());
        Assert.Throws<ArgumentException>(() => new WindowStateBatchOptions { Names = [""] }.SnapshotNames());
    }

    /// <summary>Updating only selected fields preserves the previously saved remainder.</summary>
    [Fact]
    public void PartialSaveMergesExistingFields()
    {
        var previous = new Placement(10, 20, 400, 300, Visible: false);
        var selected = new Placement(50, 60, 600, 500, Visible: true).Select(WindowStateParts.Visible);
        Assert.Equal(new Placement(10, 20, 400, 300, Visible: true), previous.Merge(selected));
    }

    /// <summary>The original overload selects the original three fields.</summary>
    [Fact]
    public void ConfiguresLegacyAndSelectedPartsIndependently()
    {
        var options = new WindowOptions("test").PersistState();
        Assert.Equal(WindowStateParts.Size | WindowStateParts.Position | WindowStateParts.Maximized, options.RememberedParts);
        options.PersistState(WindowStateParts.Visible | WindowStateParts.Fullscreen);
        Assert.Equal(WindowStateParts.Visible | WindowStateParts.Fullscreen, options.RememberedParts);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.PersistState((WindowStateParts)128));
        Assert.Equal(WindowStateParts.None, options.PersistState(false).RememberedParts);
    }

    /// <summary>Unselected data is omitted and an explicit false fullscreen value survives serialization.</summary>
    [Fact]
    public void ReadsLegacyStateAndWritesOnlyTheSelectedFields()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-placement-");
        var path = Path.Combine(directory.FullName, "placement.json");
        try
        {
            File.WriteAllText(path, """{"X":-800,"Y":120,"Width":640,"Height":480,"Maximized":true}""");
            var old = Assert.IsType<Placement>(Placement.Read(path));
            Assert.Equal(WindowOptions.LegacyPlacementParts, old.Parts);
            Assert.Equal(-800, old.X);
            Assert.Null(old.Visible);
            Assert.Null(old.Fullscreen);
            Assert.Null(old.Decorated);

            var selected = (old with { Visible = false, Fullscreen = false }).Select(WindowStateParts.Visible | WindowStateParts.Fullscreen);
            selected.Write(path);
            Assert.Equal(selected, Placement.Read(path));
            Assert.Equal("""{"Visible":false,"Fullscreen":false}""", File.ReadAllText(path));

            var decorated = (old with { Decorated = false }).Select(WindowStateParts.Decorations);
            decorated.Write(path);
            Assert.Equal(decorated, Placement.Read(path));
            Assert.Equal("""{"Decorated":false}""", File.ReadAllText(path));

            File.WriteAllText(path, """{"Width":640,"Visible":false}""");
            Assert.Null(Placement.Read(path));
        }
        finally
        {
            File.Delete(path);
            directory.Delete();
        }
    }

    /// <summary>Specialized frames and hiding never replace the normal geometry.</summary>
    [Fact]
    public void KeepsNormalGeometryAcrossMaximizeFullscreenMinimizeAndHide()
    {
        var normal = new WindowState("test", "Test", -800, 120, 640, 480, IsVisible: true, IsFocused: true,
            IsMinimized: false, IsMaximized: false, IsFullscreen: false, IsAlwaysOnTop: false, IsResizable: true,
            Zoom: 100, CanGoBack: false, CanGoForward: false);
        var first = new Placement().Capture(normal);
        var max = first.Capture(normal with { IsMaximized = true, X = -1920, Y = 40, Width = 1920, Height = 1040 });
        var full = max.Capture(normal with { IsFullscreen = true, X = -1920, Y = 0, Width = 1920, Height = 1080 });
        var minimized = full.Capture(normal with { IsVisible = false, IsMinimized = true, X = -32000 });
        Assert.Equal(full, minimized);
        var hidden = minimized.Capture(normal with { IsVisible = false, X = 0, Y = 0, Width = 1, Height = 1 });
        Assert.Equal(new Placement(-800, 120, 640, 480, true, true, true), full);
        Assert.Equal(new Placement(-800, 120, 640, 480, false, false, false), hidden);
    }

    /// <summary>Independent position and visibility require no saved size.</summary>
    [Fact]
    public void SelectsValidPairsAndChecksNegativeMonitorCoordinates()
    {
        var missingSize = new Placement(-800, 120, Visible: false);
        Assert.Equal(WindowStateParts.Position | WindowStateParts.Visible, missingSize.Parts);
        var position = missingSize.Select(WindowStateParts.Position);
        Assert.True(position.VisibleOn(new(-1920, 40, 1920, 1040)));
        Assert.False(position.VisibleOn(new(0, 40, 1920, 1040)));
        Assert.Equal(1280, Placement.FitDimension(1600, 100, 1700, 1920, 150));
        Assert.Equal(400, Placement.FitDimension(80, 400, 0, 150, 100));
    }
}
