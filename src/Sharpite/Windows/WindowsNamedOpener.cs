using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Shell;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
internal static unsafe class WindowsNamedOpener // sonda-ignore: cs/unsafe-code -- Shell associations are native STA COM interfaces.
{
    private const int MaxHandlers = 512;

    internal static bool OpenPath(string authorizedAbsolutePath, string absoluteExecutable, Action? beforeInvoke = null)
    {
        var extension = Path.GetExtension(authorizedAbsolutePath);
        return Path.IsPathFullyQualified(authorizedAbsolutePath) && extension.Length > 1 &&
            File.Exists(authorizedAbsolutePath) &&
            Open(authorizedAbsolutePath, extension, absoluteExecutable, protocol: false, beforeInvoke);
    }

    internal static bool OpenUrl(Uri authorizedAddress, string absoluteExecutable, Action? beforeInvoke = null) =>
        authorizedAddress.IsAbsoluteUri && !authorizedAddress.IsFile &&
        Open(authorizedAddress.AbsoluteUri, authorizedAddress.Scheme, absoluteExecutable, protocol: true, beforeInvoke);

    internal static string? ExecutableIdentity(string path)
    {
        try
        {
            var fullPath = DesktopOpener.Normalize(path);
            if (!string.Equals(Path.GetExtension(fullPath), ".exe", StringComparison.OrdinalIgnoreCase) ||
                new DriveInfo(Path.GetPathRoot(fullPath)!).DriveType is DriveType.Network or DriveType.Unknown or DriveType.NoRootDirectory ||
                !DesktopOpener.CheckPath(fullPath, null) || !File.Exists(fullPath))
                return null;
            return DesktopOpener.LongPath(fullPath);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or OpenerAccessException)
        {
            return null;
        }
    }

    private static bool Open(string target, string association, string executable, bool protocol, Action? beforeInvoke)
    {
        if (Thread.CurrentThread.GetApartmentState() != ApartmentState.STA)
            throw new InvalidOperationException("Windows shell associations must be invoked on the desktop STA.");
        var identity = ExecutableIdentity(executable);
        if (identity is null) return false;

        IEnumAssocHandlers* handlers = null;
        IAssocHandler* selected = null;
        try
        {
            var iid = IEnumAssocHandlers.IID_Guid;
            HRESULT result;
            fixed (char* name = association)
                result = protocol
                    ? PInvoke.SHAssocEnumHandlersForProtocolByApplication(name, &iid, (void**)&handlers)
                    : PInvoke.SHAssocEnumHandlers(name, ASSOC_FILTER.ASSOC_FILTER_NONE, &handlers);
            if (result.Failed || handlers == null) return false;

            for (int index = 0; index <= MaxHandlers; index++)
            {
                IAssocHandler* candidate = null;
                try
                {
                    uint fetched = 0;
                    result = handlers->Next(1, &candidate, &fetched);
                    if (result.Value == 1 && fetched == 0 && candidate == null)
                        return selected != null && Invoke(selected, target, identity, beforeInvoke);
                    if (result.Value != 0 || fetched != 1 || candidate == null || index == MaxHandlers)
                        return false;
                    if (!Matches(candidate, identity)) continue;
                    // Shell association ordering and recommendation are user preferences.
                    // A matching executable must identify exactly one association.
                    if (selected != null) return false;
                    selected = candidate;
                    candidate = null;
                }
                finally { if (candidate != null) candidate->Release(); }
            }
            return false;
        }
        finally
        {
            if (selected != null) selected->Release();
            if (handlers != null) handlers->Release();
        }
    }

    private static bool Matches(IAssocHandler* handler, string expectedIdentity)
    {
        PWSTR path = default;
        try
        {
            if (handler->GetName(&path).Failed || path.Value == null) return false;
            var candidate = ExecutableIdentity(path.ToString());
            // Comparing the resolved path ordinally cannot select a different file
            // in a Windows directory with case-sensitive filenames.
            return string.Equals(candidate, expectedIdentity, StringComparison.Ordinal);
        }
        finally { Marshal.FreeCoTaskMem((nint)path.Value); }
    }

    private static bool Invoke(IAssocHandler* handler, string target, string identity, Action? beforeInvoke)
    {
        IShellItem* item = null;
        IDataObject* data = null;
        try
        {
            if (PInvoke.SHCreateItemFromParsingName(target, null, out item).Failed || item == null) return false;
            var dataHandler = PInvoke.BHID_DataObject;
            var iid = IDataObject.IID_Guid;
            if (item->BindToHandler(null, &dataHandler, &iid, (void**)&data).Failed || data == null ||
                !Matches(handler, identity))
                return false;

            // Shell binding can reenter the calling apartment. Check the original
            // document again before making the external handoff.
            beforeInvoke?.Invoke();
            return handler->Invoke(data).Value == 0;
        }
        finally
        {
            if (data != null) data->Release();
            if (item != null) item->Release();
        }
    }
}
