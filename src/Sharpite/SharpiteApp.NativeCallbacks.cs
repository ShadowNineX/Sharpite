using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

public sealed partial class SharpiteApp
{
    internal static int WindowsEvent(int id, int kind, string value)
    {
        try { return current?.HandleEvent(id, kind, value, "") ?? 0; }
        catch (Exception error)
        {
            current?.Report(new($"callback {kind}", error.Message, Exception: error));
            return 0;
        }
    }

    // The native ABI needs unmanaged function pointers. Callbacks copy data before returning.
    private static unsafe class NativeCallbacks // sonda-ignore: cs/unsafe-code
    {
        internal static int Initialize(bool chromium)
        {
            if (!OperatingSystem.IsWindows()) return Native.sp_init(&OnEvent, &OnAsset);
            if (!Native.Windows) throw new PlatformNotSupportedException("Windows 10 version 1607 or later is required.");
            if (!chromium && Native.sp_init(&OnEvent, &OnAsset) == 0) return 0;
            return WindowsHost.Initialize(chromium);
        }

        internal static void SetAppIcon()
        {
            if (Native.Windows)
            {
                // With UseAppHost=false the icon belongs to the entry DLL.
                WindowsIcons.Load(Environment.GetCommandLineArgs()[0]);
                return;
            }

            using var icon = Assembly.GetEntryAssembly()!.GetManifestResourceStream("Sharpite.Icon");
            if (icon is null) return;
            var image = new byte[checked((int)icon.Length)];
            icon.ReadExactly(image);
            fixed (byte* bytes = image) Native.sp_app_icon(null, bytes, image.Length);
        }

        [UnmanagedCallersOnly]
        private static int OnEvent(int id, int kind, byte* value, byte* source)
        {
            try
            {
                return current!.HandleEvent(id, kind, Marshal.PtrToStringUTF8((nint)value) ?? "",
                    Marshal.PtrToStringUTF8((nint)source) ?? "");
            }
            catch (Exception error)
            {
                current?.Report(new($"callback {kind}", error.Message, Exception: error));
                return kind == 2 ? 1 : 0;
            }
        }

        [UnmanagedCallersOnly]
        private static void OnAsset(int id, byte* url, nint context,
            delegate* unmanaged<nint, int, byte*, byte*, int, void> reply)
        {
            var result = Asset.Missing;
            try
            {
                if (current!.windows.TryGetValue(id, out var window) &&
                    Uri.TryCreate(Marshal.PtrToStringUTF8((nint)url), UriKind.Absolute, out var uri))
                    result = window.Serve(current.Assets, uri);
            }
            catch (Exception error) { Console.Error.WriteLine($"Sharpite asset failed: {error.Message}"); }
            fixed (byte* mime = Encoding.UTF8.GetBytes(result.Mime + "\0"))
            fixed (byte* bytes = result.Bytes)
                reply(context, result.Status, mime, bytes, result.Bytes.Length);
        }
    }
}
