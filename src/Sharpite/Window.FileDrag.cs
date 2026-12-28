using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Progress of a native file drag over a window's webview.</summary>
public enum FileDragPhase
{
    /// <summary>The drag entered the webview with the given paths.</summary>
    [JsonStringEnumMemberName("enter")]
    Enter,
    /// <summary>The drag moved across the webview.</summary>
    [JsonStringEnumMemberName("over")]
    Over,
    /// <summary>The user dropped the given paths onto the webview.</summary>
    [JsonStringEnumMemberName("drop")]
    Drop,
    /// <summary>The drag left or was cancelled.</summary>
    [JsonStringEnumMemberName("leave")]
    Leave
}

/// <summary>A native file drag update.</summary>
/// <param name="Phase">The current drag phase.</param>
/// <param name="X">Horizontal position in physical pixels from the webview's left edge, when present.</param>
/// <param name="Y">Vertical position in physical pixels from the webview's top edge, when present.</param>
/// <param name="Paths">Absolute paths offered on enter or accepted on drop.</param>
public sealed record FileDragEvent(
    [property: JsonRequired] FileDragPhase Phase,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? X,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] double? Y,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Paths);

public sealed partial class WindowOptions
{
    internal bool FileDragEvents { get; private set; }
    internal bool FileDragAccess { get; private set; }

    /// <summary>Accepts native file drops and enables enter, movement, drop and leave events for the host.</summary>
    /// <returns>This configuration.</returns>
    public WindowOptions TrackFileDrags()
    {
        Drops = FileDragEvents = true;
        return this;
    }

    /// <summary>Allows a trusted local document in a window with file drag tracking to observe all drag phases.</summary>
    /// <returns>This configuration.</returns>
    /// <remarks>Enter can expose paths before the user drops them. This grant does not give the document file access.</remarks>
    public WindowOptions AllowFileDragEvents()
    {
        FileDragAccess = true;
        return this;
    }
}

public sealed partial class Window
{
    private Document? fileDragDocument;

    /// <summary>Occurs on the UI thread when a tracked file drag changes phase over this window.</summary>
    public event Action<FileDragEvent>? FileDragChanged;

    private void ConfigureFileDrops()
    {
        if (!Options.Drops) return;
        if (UsesWebView2FileDrops)
        {
            ConfigureWebView2FileDrops();
            return;
        }
        if (!Options.FileDragEvents)
        {
            Extra(Feature.Drops, 1);
            return;
        }

        bool enabled;
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393))
            enabled = WindowsHost.SetDrops(Id, true, ReportWindowsFileDrag);
        else
        {
            Extra(Feature.Drops, 1);
            try { enabled = Native.sp_window_file_drag_enabled(Id, 1) != 0; }
            catch (EntryPointNotFoundException) { enabled = false; }
        }

        if (!enabled) app.Report(new("file drag", "Native file drag tracking is unavailable.", Name));
    }

    [SupportedOSPlatform("windows10.0.14393")]
    private void ReportWindowsFileDrag(int _, WindowsDropTarget.DragEvent drag) => PublishFileDrag(new(drag.Phase switch
    {
        WindowsDropTarget.DragPhase.Enter => FileDragPhase.Enter,
        WindowsDropTarget.DragPhase.Over => FileDragPhase.Over,
        WindowsDropTarget.DragPhase.Drop => FileDragPhase.Drop,
        _ => FileDragPhase.Leave
    }, drag.X, drag.Y, drag.Paths));

    internal void ReceiveNativeFileDrag(string json)
    {
        if (!Options.Drops || !Options.FileDragEvents) return;
        try
        {
            if (JsonSerializer.Deserialize(json, DesktopJson.Default.FileDragEvent) is { } drag)
                PublishFileDrag(drag);
        }
        catch (JsonException ex) { app.Report(new("file drag", "Invalid native file drag event.", Name, Exception: ex)); }
    }

    internal void PublishFileDrag(FileDragEvent drag)
    {
        if (!Options.Drops || !Options.FileDragEvents) return;
        switch (drag.Phase)
        {
            case FileDragPhase.Enter or FileDragPhase.Drop:
                if (!HasPosition(drag) || drag.Paths is not { Count: > 0 } paths ||
                    paths.Any(path => path is null || path.Contains('\0') || !Path.IsPathFullyQualified(path))) return;
                drag = drag with { Paths = Array.AsReadOnly(paths.ToArray()) };
                break;
            case FileDragPhase.Over:
                if (!HasPosition(drag) || drag.Paths is not null) return;
                break;
            case FileDragPhase.Leave:
                if (drag.X is not null || drag.Y is not null || drag.Paths is not null) return;
                break;
            default: return;
        }

        const string wireName = DesktopMethod.Prefix + DesktopMethod.FileDragChanged;
        if (drag.Phase == FileDragPhase.Enter)
            fileDragDocument = document?.Observes(wireName) == true && PermitsEvent(wireName) ? document : null;
        var recipient = fileDragDocument;
        if (drag.Phase is FileDragPhase.Drop or FileDragPhase.Leave) fileDragDocument = null;
        if (recipient is not null && ReferenceEquals(document, recipient)) recipient.DesktopEvent(wireName, drag);

        if (FileDragChanged is not null) app.Post(() =>
        {
            if (app.IsCurrentWindow(this)) FileDragChanged?.Invoke(drag);
        });

        static bool HasPosition(FileDragEvent value) => value.X is { } x && value.Y is { } y && double.IsFinite(x) && double.IsFinite(y);
    }
}

internal static partial class Native
{
    internal const int FileDragChangedEvent = 55;

    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    internal static partial int sp_window_file_drag_enabled(int id, int enabled);
}
