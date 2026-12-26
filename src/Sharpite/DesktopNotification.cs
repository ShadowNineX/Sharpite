namespace Sharpite;

/// <summary>Outcome of a desktop notification request. Acceptance does not guarantee a visible banner.</summary>
public enum DesktopNotificationStatus
{
    /// <summary>The desktop service or required application identity is unavailable.</summary>
    Unavailable,
    /// <summary>The desktop allows notifications.</summary>
    Allowed,
    /// <summary>Notification permission is disabled.</summary>
    Denied,
    /// <summary>The user has not made a permission choice yet.</summary>
    Undetermined,
    /// <summary>The service accepted the operation.</summary>
    Accepted,
    /// <summary>The requested operation is unavailable on this desktop.</summary>
    Unsupported,
    /// <summary>The desktop reported an error or failed to acknowledge the operation in time.</summary>
    Failed,
    /// <summary>The running app queued a future delivery. Exiting cancels this timer.</summary>
    Scheduled
}

/// <summary>Requested notification interruption level, subject to desktop policy and entitlements.</summary>
public enum NotificationPriority
{
    /// <summary>Request quiet delivery.</summary>
    Passive,
    /// <summary>Use the desktop's normal priority.</summary>
    Normal,
    /// <summary>Request time-sensitive delivery where supported.</summary>
    TimeSensitive,
    /// <summary>Request critical delivery where supported and authorized.</summary>
    Critical
}

/// <summary>One button in a host-registered notification category.</summary>
/// <param name="Id">Stable action key other than default and dismiss.</param>
/// <param name="Title">Button label.</param>
/// <param name="IsDestructive">Request destructive styling on supporting desktops.</param>
/// <param name="AcceptsReply">Request a text reply on supporting desktops.</param>
/// <param name="ReplyPlaceholder">Hint for the optional text field.</param>
public sealed record NotificationAction(string Id, string Title, bool IsDestructive = false,
    bool AcceptsReply = false, string? ReplyPlaceholder = null);

/// <summary>Host-owned desktop notification. Sending the same ID again requests replacement.</summary>
/// <param name="Id">Stable application-local key of up to 64 ASCII letters, digits, dots, underscores or hyphens.</param>
/// <param name="Title">Notification heading.</param>
/// <param name="Body">Notification message.</param>
public sealed record DesktopNotification(string Id, string Title, string Body)
{
    /// <summary>Optional secondary heading, displayed on macOS.</summary>
    public string? Subtitle { get; init; }
    /// <summary>Action category previously registered by the host.</summary>
    public string? Category { get; init; }
    /// <summary>Optional conversation or grouping key.</summary>
    public string? Group { get; init; }
    /// <summary>Optional platform sound name. Leave unset for the default sound.</summary>
    public string? Sound { get; init; }
    /// <summary>Request silent delivery. Cannot be combined with a sound name.</summary>
    public bool Silent { get; init; }
    /// <summary>Requested priority. Desktop services can ignore or restrict this setting.</summary>
    public NotificationPriority Priority { get; init; } = NotificationPriority.Normal;
    /// <summary>Absolute paths to trusted local files. The notification service may read or copy them.</summary>
    public IReadOnlyList<string> Attachments { get; init; } = [];
    /// <summary>Optional delivery time. Windows and Linux require the app to remain running.</summary>
    public DateTimeOffset? DeliverAt { get; init; }
    /// <summary>Application data returned with responses in this process. Never sent to the desktop.</summary>
    public string? Data { get; init; }
}

/// <summary>A response to an active notification received while the host is running.</summary>
/// <param name="Id">Original notification key.</param>
/// <param name="ActionId">Button key, default for a body click, or dismiss for dismissal.</param>
/// <param name="Reply">User input for a reply action. Treat it as untrusted text.</param>
/// <param name="Data">The host's original application data.</param>
public sealed record NotificationResponse(string Id, string ActionId, string? Reply, string? Data);
