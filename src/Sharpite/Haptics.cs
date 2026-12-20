using System.Text.Json.Serialization;

namespace Sharpite;

/// <summary>Haptic operations that an app can grant to its local frontend.</summary>
[Flags]
public enum HapticAccess
{
    /// <summary>No haptic operations.</summary>
    None = 0,
    /// <summary>Play a vibration for a specified duration.</summary>
    Vibrate = 1,
    /// <summary>Play an impact effect.</summary>
    Impact = 2,
    /// <summary>Play an effect indicating an outcome.</summary>
    Notification = 4,
    /// <summary>Play a selection change effect.</summary>
    Selection = 8,
    /// <summary>All haptic operations.</summary>
    All = Vibrate | Impact | Notification | Selection
}

/// <summary>The strength and feel of an impact.</summary>
public enum HapticImpact
{
    /// <summary>A light impact.</summary>
    [JsonStringEnumMemberName("light")] Light,
    /// <summary>A medium impact.</summary>
    [JsonStringEnumMemberName("medium")] Medium,
    /// <summary>A heavy impact.</summary>
    [JsonStringEnumMemberName("heavy")] Heavy,
    /// <summary>A cushioned impact.</summary>
    [JsonStringEnumMemberName("soft")] Soft,
    /// <summary>A sharp impact.</summary>
    [JsonStringEnumMemberName("rigid")] Rigid
}

/// <summary>The outcome announced by a haptic effect.</summary>
public enum HapticNotification
{
    /// <summary>The action succeeded.</summary>
    [JsonStringEnumMemberName("success")] Success,
    /// <summary>The action raised a warning.</summary>
    [JsonStringEnumMemberName("warning")] Warning,
    /// <summary>The action failed.</summary>
    [JsonStringEnumMemberName("error")] Error
}

/// <summary>The local frontend's haptic grant excludes this operation.</summary>
public sealed class HapticsDeniedException() : JsException("haptics_denied", "This haptic operation is not enabled.");

/// <summary>Haptic feedback from a foreground mobile activity.</summary>
/// <remarks>Each method returns whether the platform accepted the effect. Device settings determine what the user feels.</remarks>
public interface IHaptics
{
    /// <summary>Requests a vibration for a positive number of milliseconds.</summary>
    [JsThrows<HapticsDeniedException>]
    Task<bool> VibrateAsync(int durationMs, CancellationToken cancellationToken = default);

    /// <summary>Requests a haptic impact with the selected style.</summary>
    [JsThrows<HapticsDeniedException>]
    Task<bool> ImpactFeedbackAsync(HapticImpact style = HapticImpact.Medium, CancellationToken cancellationToken = default);

    /// <summary>Requests feedback for a success, warning or error.</summary>
    [JsThrows<HapticsDeniedException>]
    Task<bool> NotificationFeedbackAsync(HapticNotification outcome = HapticNotification.Success,
        CancellationToken cancellationToken = default);

    /// <summary>Requests a haptic cue for a selection change.</summary>
    [JsThrows<HapticsDeniedException>]
    Task<bool> SelectionFeedbackAsync(CancellationToken cancellationToken = default);
}
