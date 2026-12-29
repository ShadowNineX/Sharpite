using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace Sharpite;

[StructLayout(LayoutKind.Sequential)]
// Sequential native ABI record for bounded asset stream function pointers.
internal unsafe struct NativeAssetStream // sonda-ignore: cs/unsafe-code
{
    internal nint Context;
    internal long Length;
    internal delegate* unmanaged[Cdecl]<nint, long, byte*, int, int> Read;
    internal delegate* unmanaged[Cdecl]<nint, void> Close;
    internal delegate* unmanaged[Cdecl]<nint, void> Cancel;
}

public sealed partial class SharpiteApp
{
    internal bool SupportsBinaryUploads { get; private set; }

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
        internal static int Initialize(bool chromium, string? fixedWebView2Runtime, bool singleSignOn,
            MacActivationPolicy? macActivationPolicy)
        {
            if (macActivationPolicy is MacActivationPolicy.Accessory or MacActivationPolicy.Prohibited)
            {
                try
                {
                    int result = Native.sp_mac_init_with_activation_policy(&OnEvent, &OnAsset, &OnUpload,
                        (int)macActivationPolicy.Value);
                    return result >= 0 ? result : throw new InvalidOperationException($"AppKit rejected the startup activation policy '{macActivationPolicy}'.");
                }
                catch (EntryPointNotFoundException ex)
                {
                    throw new PlatformNotSupportedException("The native adapter does not support macOS startup activation policy.", ex);
                }
            }
            if (!OperatingSystem.IsWindows()) return Native.sp_init(&OnEvent, &OnAsset, &OnUpload);
            if (!Native.Windows) throw new PlatformNotSupportedException("Windows 10 version 1607 or later is required.");
            if (!chromium && Native.sp_init(&OnEvent, &OnAsset, &OnUpload) == 0) return 0;
            return WindowsHost.Initialize(chromium, fixedWebView2Runtime, singleSignOn);
        }

        internal static void InitializeAssetMiddleware(bool middleware, IEnumerable<string> names)
        {
            var schemes = string.Join('\n', names);
            bool enabled = middleware || schemes.Length > 0;
            Native.sp_asset_middleware(enabled ? &OnAssetRequest : null, enabled ? &OnCancelAssetRequest : null,
                middleware ? 1 : 0, schemes);
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnAssetRequest(int id, int ticket, byte* url, byte* method, byte* headers, byte* body, int length)
        {
            try
            {
                if (length is < 0 or > AssetMiddleware.BodyLimit)
                {
                    CompleteAssetRequest(id, ticket, AssetStatus(413));
                    return;
                }
                current!.BeginAssetRequest(id, ticket, Marshal.PtrToStringUTF8((nint)url) ?? "",
                    Marshal.PtrToStringUTF8((nint)method) ?? "", Marshal.PtrToStringUTF8((nint)headers) ?? "",
                    new ReadOnlySpan<byte>(body, length).ToArray(), asset => CompleteAssetRequest(id, ticket, asset));
            }
            catch (Exception ex)
            {
                CompleteAssetRequest(id, ticket, AssetStatus(500));
                Console.Error.WriteLine($"Sharpite asset request failed ({ex.GetType().Name}).");
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnCancelAssetRequest(int id, int ticket) => current?.CancelAssetRequest(id, ticket);

        private static void CompleteAssetRequest(int id, int ticket, Asset asset)
        {
            fixed (byte* mime = Encoding.UTF8.GetBytes(asset.Mime + "\0"))
            fixed (byte* headers = Encoding.UTF8.GetBytes(asset.Headers + "\0"))
            fixed (byte* body = asset.Bytes)
            {
                var stream = HoldAssetBody(asset.Body);
                Native.sp_asset_complete(id, ticket, asset.Status, mime, headers, body, asset.Bytes.Length,
                    stream.Context == 0 ? null : &stream);
            }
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

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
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
                return kind switch { 2 => 1, 28 => (int)WebViewPermissionDecision.Deny, _ => 0 };
            }
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void OnAsset(int id, byte* url, byte* method, byte* range, byte* origin, nint context,
            delegate* unmanaged[Cdecl]<nint, int, byte*, byte*, byte*, int, NativeAssetStream*, void> reply)
        {
            var result = Asset.Missing;
            try
            {
                if (current!.windows.TryGetValue(id, out var window) &&
                    Uri.TryCreate(Marshal.PtrToStringUTF8((nint)url), UriKind.Absolute, out var uri))
                    result = FileAssets.Matches(uri)
                        ? window.ServeFileAsset(uri, Marshal.PtrToStringUTF8((nint)method) ?? "",
                            Marshal.PtrToStringUTF8((nint)range), Marshal.PtrToStringUTF8((nint)origin))
                        : window.Serve(current.Assets, uri);
            }
            catch (Exception error) { Console.Error.WriteLine($"Sharpite asset failed: {error.Message}"); }
            fixed (byte* mime = Encoding.UTF8.GetBytes(result.Mime + "\0"))
            fixed (byte* headers = result.Headers is null ? null : Encoding.UTF8.GetBytes(result.Headers + "\0"))
            fixed (byte* bytes = result.Bytes)
            {
                var stream = HoldAssetBody(result.Body);
                reply(context, result.Status, mime, headers, bytes, result.Bytes.Length,
                    stream.Context == 0 ? null : &stream);
            }
        }

        private static NativeAssetStream HoldAssetBody(AssetBody? body) => body is null ? default : new()
        {
            Context = GCHandle.ToIntPtr(GCHandle.Alloc(body)),
            Length = body.Length,
            Read = &ReadAssetBody,
            Close = &CloseAssetBody,
            Cancel = body is HttpAssetBody ? &CancelAssetBody : null
        };

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int ReadAssetBody(nint context, long offset, byte* buffer, int length) =>
            ((AssetBody)GCHandle.FromIntPtr(context).Target!).Read(offset, new Span<byte>(buffer, length));

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void CancelAssetBody(nint context) =>
            ((AssetBody)GCHandle.FromIntPtr(context).Target!).Dispose();

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static void CloseAssetBody(nint context)
        {
            var handle = GCHandle.FromIntPtr(context);
            ((AssetBody)handle.Target!).Dispose();
            handle.Free();
        }

        [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
        private static int OnUpload(int id, byte* url, nint context, delegate* unmanaged[Cdecl]<nint, byte*, int, int> read)
        {
            try
            {
                if (current!.windows.TryGetValue(id, out var window) &&
                    Uri.TryCreate(Marshal.PtrToStringUTF8((nint)url), UriKind.Absolute, out var uri) &&
                    window.AcceptBinaryUpload(uri, length =>
                    {
                        var bytes = new byte[length];
                        fixed (byte* data = bytes)
                            return read(context, data, length) == 1 ? bytes : null;
                    }))
                    return 1;
            }
            catch (Exception error) { Console.Error.WriteLine($"Sharpite upload failed ({error.GetType().Name})."); }
            return 0;
        }
    }
}
