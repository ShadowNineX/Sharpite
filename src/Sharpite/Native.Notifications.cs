using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    /// <summary>Host-only notification permissions, categories, scheduling and responses.</summary>
    public DesktopNotifications Notifications { get; }

    internal static DesktopNotifications? ActiveNotifications => Volatile.Read(ref current)?.Notifications;
}

internal enum NotificationOperation { Status, Authorize, Register, Unregister, Show, Remove, Clear, Shutdown }

// The static cdecl callback copies the three borrowed UTF-8 fields before returning.
internal static unsafe partial class Native // sonda-ignore: cs/unsafe-code
{
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    [LibraryImport(Library)]
    private static partial int sp_notification_request(int operation, long ticket, byte* payload, int length,
        delegate* unmanaged[Cdecl]<long, int, nint, nint, nint, void> callback);

    internal static bool RequestNotification(NotificationOperation operation, long ticket, byte[] payload)
    {
        fixed (byte* bytes = payload)
            return sp_notification_request((int)operation, ticket, bytes, payload.Length, &OnNotification) == 1;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void OnNotification(long ticket, int status, nint id, nint action, nint reply)
    {
        try
        {
            if (SharpiteApp.ActiveNotifications is not { } center) return;
            if (status == -1)
            {
                center.Receive(ticket, Marshal.PtrToStringUTF8(id) ?? "",
                    Marshal.PtrToStringUTF8(action) ?? "", Marshal.PtrToStringUTF8(reply) ?? "");
            }
            else center.Complete(ticket, (DesktopNotificationStatus)status);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Sharpite notification callback failed ({ex.GetType().Name}).");
        }
    }
}
