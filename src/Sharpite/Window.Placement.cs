using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

[JsonSerializable(typeof(Placement))]
internal partial class PlacementJson : JsonSerializerContext;

internal sealed record Placement(int X, int Y, int Width, int Height, bool Maximized)
{
    internal static Placement? Read(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        if (file.Length > 1024) return null;
        var placement = JsonSerializer.Deserialize(file, PlacementJson.Default.Placement);
        return placement is { Width: > 0 and <= 32768, Height: > 0 and <= 32768 } ? placement : null;
    }

    internal void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                JsonSerializer.Serialize(file, this, PlacementJson.Default.Placement);
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    internal bool VisibleOn(DesktopRect area) =>
        X >= area.X && (long)X + Math.Min(64, Width) <= (long)area.X + area.Width &&
        Y >= area.Y && (long)Y + Math.Min(32, Height) <= (long)area.Y + area.Height;
}

public sealed partial class Window
{
    private Placement? placement;
    private bool resetPlacement;

    private string PlacementPath => Path.Combine(app.Paths.LocalAppData ??
        throw new PlatformNotSupportedException("No local application data directory."), "Sharpite",
        SharpiteApp.StorageKey(app.Info.Id), SharpiteApp.StorageKey(Name) + ".json");

    private void RestorePlacement()
    {
        try
        {
            placement = Placement.Read(PlacementPath);
            if (placement is not { } saved) return;
            var displays = Native.Displays(Id);
            var display = displays.FirstOrDefault(d => saved.VisibleOn(d.WorkArea));
            var area = display ?? displays.FirstOrDefault(d => d.IsCurrent) ?? displays.FirstOrDefault();
            var scale = OperatingSystem.IsWindows() ? Math.Max(1, area?.ScalePercent ?? 100) : 100;
            static int Clamp(int value, int min, int max, int available) =>
                Math.Max(min, Math.Min(value, Math.Min(max > 0 ? max : int.MaxValue, Math.Max(1, available))));
            SetSize(Clamp(saved.Width, Options.Minimum.Width, Options.Maximum.Width, (area?.WorkArea.Width ?? 32768) * 100 / scale),
                Clamp(saved.Height, Options.Minimum.Height, Options.Maximum.Height, (area?.WorkArea.Height ?? 32768) * 100 / scale));
            if (display is null) Center();
            else SetPosition(saved.X, saved.Y);
            if (saved.Maximized && !Options.FixedSize) Maximize();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or PlatformNotSupportedException)
        {
            app.Report(new("restore", ex.Message, Name, ex));
        }
    }

    internal void TrackPlacement(WindowState state)
    {
        if (state.IsMinimized || state.IsFullscreen || !state.IsVisible) return;
        if (state.IsMaximized)
        {
            placement = (placement ?? new(state.X, state.Y, Options.Width, Options.Height, false)) with { Maximized = true };
        }
        else if (state.Width > 0 && state.Height > 0)
            placement = new(state.X, state.Y, state.Width, state.Height, false);
    }

    private void SavePlacement()
    {
        TrackPlacement(Inspect());
        placement?.Write(PlacementPath);
        resetPlacement = false;
    }

    internal void PersistOnClose()
    {
        if (!Options.RememberState || resetPlacement) return;
        try { SavePlacement(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
        {
            app.Report(new("save", ex.Message, Name, ex));
        }
    }

    private void ResetPlacement()
    {
        File.Delete(PlacementPath);
        resetPlacement = true;
        placement = null;
    }

    /// <summary>Saves the current window placement for the next launch with PersistState enabled.</summary>
    public Task SaveStateAsync() => app.DispatchAsync(SavePlacement);

    /// <summary>Deletes saved placement and skips automatic saving until explicitly saved or reopened.</summary>
    public Task ResetStateAsync() => app.DispatchAsync(ResetPlacement);
}
