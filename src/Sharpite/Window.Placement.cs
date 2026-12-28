using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

[JsonSerializable(typeof(Placement))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal partial class PlacementJson : JsonSerializerContext;

internal sealed record Placement(int? X = null, int? Y = null, int? Width = null, int? Height = null,
    bool? Maximized = null, bool? Visible = null, bool? Fullscreen = null, bool? Decorated = null)
{
    internal WindowStateParts Parts => (X.HasValue && Y.HasValue ? WindowStateParts.Position : WindowStateParts.None) |
        (ValidSize(Width, Height) ? WindowStateParts.Size : WindowStateParts.None) |
        (Maximized.HasValue ? WindowStateParts.Maximized : WindowStateParts.None) |
        (Visible.HasValue ? WindowStateParts.Visible : WindowStateParts.None) |
        (Fullscreen.HasValue ? WindowStateParts.Fullscreen : WindowStateParts.None) |
        (Decorated.HasValue ? WindowStateParts.Decorations : WindowStateParts.None);

    internal static Placement? Read(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        if (file.Length > 1024) return null;
        var placement = JsonSerializer.Deserialize(file, PlacementJson.Default.Placement);
        return placement is { Parts: not WindowStateParts.None } &&
            ((!placement.Width.HasValue && !placement.Height.HasValue) || ValidSize(placement.Width, placement.Height)) ? placement : null;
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

    internal Placement Select(WindowStateParts parts)
    {
        parts &= Parts;
        return new(parts.HasFlag(WindowStateParts.Position) ? X : null, parts.HasFlag(WindowStateParts.Position) ? Y : null,
            parts.HasFlag(WindowStateParts.Size) ? Width : null, parts.HasFlag(WindowStateParts.Size) ? Height : null,
            parts.HasFlag(WindowStateParts.Maximized) ? Maximized : null, parts.HasFlag(WindowStateParts.Visible) ? Visible : null,
            parts.HasFlag(WindowStateParts.Fullscreen) ? Fullscreen : null,
            parts.HasFlag(WindowStateParts.Decorations) ? Decorated : null);
    }

    internal Placement Capture(WindowState state)
    {
        var normal = state.IsVisible && !state.IsMinimized && !state.IsMaximized && !state.IsFullscreen && ValidSize(state.Width, state.Height);
        return new(normal ? state.X : X, normal ? state.Y : Y,
            normal ? state.Width : Width, normal ? state.Height : Height,
            state.IsMinimized || state.IsFullscreen ? (state.IsMaximized ? true : Maximized) : state.IsMaximized,
            state.IsMinimized ? Visible ?? true : state.IsVisible,
            state.IsMinimized && !state.IsFullscreen ? Fullscreen : state.IsFullscreen,
            state.IsDecorated ?? Decorated);
    }

    internal Placement Merge(Placement saved) => new(saved.X ?? X, saved.Y ?? Y, saved.Width ?? Width, saved.Height ?? Height,
        saved.Maximized ?? Maximized, saved.Visible ?? Visible, saved.Fullscreen ?? Fullscreen, saved.Decorated ?? Decorated);

    internal bool VisibleOn(DesktopRect area) => X is { } x && Y is { } y &&
        x >= area.X && (long)x + Math.Min(64, Width ?? 64) <= (long)area.X + area.Width &&
        y >= area.Y && (long)y + Math.Min(32, Height ?? 32) <= (long)area.Y + area.Height;

    internal static int FitDimension(int value, int minimum, int maximum, int available, int scale) =>
        Math.Max(minimum, Math.Min(value, Math.Min(maximum > 0 ? maximum : int.MaxValue,
            (int)Math.Clamp((long)available * 100 / Math.Max(1, scale), 1, int.MaxValue))));

    private static bool ValidSize(int? width, int? height) => width is > 0 and <= 32768 && height is > 0 and <= 32768;
}

public sealed partial class Window
{
    private Placement? placement;
    private bool resetPlacement, restoringPlacement, deferHiddenMain;

    private WindowStateParts ManualPlacementParts => Options.RememberedParts == WindowStateParts.None
        ? WindowOptions.LegacyPlacementParts : Options.RememberedParts;

    private string PlacementPath => Path.Combine(app.Paths.LocalAppData ??
        throw new PlatformNotSupportedException("No local application data directory."), "Sharpite",
        SharpiteApp.StorageKey(app.Info.Id), SharpiteApp.StorageKey(Name) + ".json");

    private WindowStateParts RestoreConfiguredStateOnStartup()
    {
        var parts = Options.RememberedParts;
        if (parts == WindowStateParts.None) return parts;
        if (TryInspect(out var info)) TrackPlacement(Snapshot(info), info.Fullscreen == SimpleFullscreenState);
        if (!Options.RestoreStateOnStartup) return WindowStateParts.None;
        return RestorePlacement(parts, startup: true);
    }

    private WindowStateParts RestorePlacement(WindowStateParts parts, bool startup = false)
    {
        if (parts == WindowStateParts.None) return parts;
        try
        {
            if (Placement.Read(PlacementPath)?.Select(parts) is not { Parts: not WindowStateParts.None } saved)
                return WindowStateParts.None;
            var current = Inspect();
            var geometry = saved.Parts & (WindowStateParts.Size | WindowStateParts.Position);
            // Some window managers restore asynchronously. Do not write normal bounds into a specialized frame.
            if (!startup && (current.IsMinimized || (current.IsMaximized || current.IsFullscreen) && geometry != 0 ||
                current.IsFullscreen && saved.Maximized.HasValue)) return WindowStateParts.None;

            restoringPlacement = true;
            var applied = saved.Parts;
            if (saved.Decorated is { } decorated && decorated != current.IsDecorated && !ApplyDecorations(decorated))
                applied &= ~WindowStateParts.Decorations;
            if (geometry != 0) saved = RestoreGeometry(saved);
            if (saved.Maximized is { } maximized && maximized != current.IsMaximized)
            {
                if (!maximized) Restore();
                else if (current.IsResizable && !Options.FixedSize) Maximize();
                else applied &= ~WindowStateParts.Maximized;
            }
            if (saved.Fullscreen is { } fullscreen && fullscreen != current.IsFullscreen) SetFullscreen(fullscreen);
            if (saved.Visible is { } visible && !RestoreVisibility(visible, startup))
                applied &= ~WindowStateParts.Visible;
            if (saved.Visible is null && !current.IsVisible && (saved.Maximized.HasValue || saved.Fullscreen.HasValue)) Hide();

            // Retain the normal bounds when the OS moves straight into a specialized state.
            placement = (placement ?? new()).Merge(saved.Select(applied));
            return applied;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or PlatformNotSupportedException)
        {
            app.Report(new("restore", ex.Message, Name, ex));
            return WindowStateParts.None;
        }
        finally { restoringPlacement = false; }
    }

    private Placement RestoreGeometry(Placement saved)
    {
        var displays = Native.Displays(Id);
        var display = displays.FirstOrDefault(d => saved.VisibleOn(d.WorkArea));
        var area = display ?? displays.FirstOrDefault(d => d.IsCurrent) ?? displays.FirstOrDefault();
        if (saved.Width is { } width && saved.Height is { } height)
        {
            var scale = OperatingSystem.IsWindows() ? area?.ScalePercent ?? 100 : 100;
            width = Placement.FitDimension(width, minimum.Width, maximum.Width, area?.WorkArea.Width ?? 32768, scale);
            height = Placement.FitDimension(height, minimum.Height, maximum.Height, area?.WorkArea.Height ?? 32768, scale);
            SetSize(width, height);
            saved = saved with { Width = width, Height = height };
        }
        if (saved.X is { } x && saved.Y is { } y)
        {
            if (display is null) Center();
            else SetPosition(x, y);
        }
        return saved;
    }

    private bool RestoreVisibility(bool visible, bool startup)
    {
        if (!visible && Name == "main" && !app.HasActiveTray)
        {
            deferHiddenMain = startup;
            return false;
        }
        if (visible && !Inspect().IsVisible) Show();
        else if (!visible) Hide();
        return true;
    }

    internal void RestoreDeferredPlacementVisibility()
    {
        if (!deferHiddenMain) return;
        deferHiddenMain = false;
        if (app.HasActiveTray) Hide();
    }

    internal void TrackPlacement(WindowState state, bool simpleFullscreen = false)
    {
        if (restoringPlacement) return;
        placement = (placement ?? new()).Capture(state);
        if (simpleFullscreen) placement = placement with { Fullscreen = false };
    }

    private void SavePlacement() => SavePlacement(ManualPlacementParts);

    private bool SavePlacement(WindowStateParts parts, bool preserveOtherParts = false)
    {
        var current = InspectNative();
        TrackPlacement(Snapshot(current), current.Fullscreen == SimpleFullscreenState);
        if (placement?.Select(ManualPlacementParts) is { Parts: not WindowStateParts.None } saved)
        {
            saved = saved.Select(parts);
            if (saved.Parts == WindowStateParts.None) return false;
            if (preserveOtherParts && Placement.Read(PlacementPath) is { } previous)
                saved = previous.Merge(saved);
            saved.Write(PlacementPath);
            resetPlacement = false;
            return true;
        }
        resetPlacement = false;
        return false;
    }

    internal bool SaveConfiguredPlacement(WindowStateParts parts)
    {
        parts &= Options.RememberedParts;
        if (parts == WindowStateParts.None) return false;
        try { return SavePlacement(parts, preserveOtherParts: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or PlatformNotSupportedException)
        {
            app.Report(new("save", ex.Message, Name, ex));
            return false;
        }
    }

    internal bool RestoreConfiguredPlacement(WindowStateParts parts) =>
        RestorePlacement(parts & Options.RememberedParts) != WindowStateParts.None;

    internal void PersistOnClose()
    {
        if (Options.RememberedParts == WindowStateParts.None || !Options.SaveStateOnClose || resetPlacement) return;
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

    /// <summary>Restores remembered window state from disk on the UI thread.</summary>
    /// <param name="parts">State to restore. Defaults to the automatic persistence options, or basic placement when automatic persistence is off.</param>
    /// <returns>Whether any remembered state could be applied.</returns>
    /// <remarks>Return the window to its normal state before restoring saved geometry manually.</remarks>
    public Task<bool> RestoreStateAsync(WindowStateParts? parts = null)
    {
        var selected = parts ?? ManualPlacementParts;
        WindowOptions.ValidateStateParts(selected);
        return app.OnUiAsync(() => RestorePlacement(selected) != WindowStateParts.None);
    }

    /// <summary>Deletes saved placement and skips automatic saving until explicitly saved or reopened.</summary>
    public Task ResetStateAsync() => app.DispatchAsync(ResetPlacement);
}
