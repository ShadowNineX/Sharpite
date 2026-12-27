namespace Sharpite;

/// <summary>Visual state of a task with a known completion percentage.</summary>
public enum TaskbarProgressState
{
    /// <summary>The task is in progress.</summary>
    Normal,
    /// <summary>The task is waiting to resume.</summary>
    Paused,
    /// <summary>The task needs attention after an error.</summary>
    Error
}

public sealed partial class Window
{
    /// <summary>Shows progress in the Windows taskbar, macOS Dock or a supported Linux launcher.</summary>
    /// <param name="percent">A whole percentage from zero to one hundred.</param>
    /// <param name="state">The visual state of the operation.</param>
    /// <returns>A task completed after the native request.</returns>
    public Task SetProgressAsync(int percent, TaskbarProgressState state) =>
        app.DispatchAsync(() => Extra(ProgressFeature(percent, state), percent));

    /// <summary>Shows activity without a known completion percentage.</summary>
    public Task SetIndeterminateProgressAsync() => SetProgressAsync(-2);

    /// <summary>Removes the progress indicator, preserving the app badge.</summary>
    public Task ClearProgressAsync() => SetProgressAsync(-1);

    internal static Feature ProgressFeature(int percent, TaskbarProgressState state)
    {
        if (percent is < 0 or > 100) throw new ArgumentOutOfRangeException(nameof(percent));
        return state switch
        {
            TaskbarProgressState.Normal => Feature.Progress,
            TaskbarProgressState.Paused => Feature.ProgressPaused,
            TaskbarProgressState.Error => Feature.ProgressError,
            _ => throw new ArgumentOutOfRangeException(nameof(state))
        };
    }
}
