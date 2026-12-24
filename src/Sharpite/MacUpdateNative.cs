using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Sharpite;

[SupportedOSPlatform("macos")]
internal static partial class MacUpdateNative
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const uint SwapNames = 0x00000002; // RENAME_SWAP
    // kSecCSCheckAllArchitectures, kSecCSCheckNestedCode, kSecCSStrictValidate, kSecCSRestrictSymlinks
    private const uint Validation = 1 | 8 | 16 | 128;

    [LibraryImport("/usr/lib/libSystem.B.dylib", EntryPoint = "renamex_np", StringMarshalling = StringMarshalling.Utf8,
        SetLastError = true)]
    private static partial int Rename(string original, string replacement, uint flags);

    [LibraryImport(CoreFoundation)]
    // Native CoreFoundation ABI accepts a pinned UTF-8 byte buffer and explicit length.
    private static unsafe partial nint CFURLCreateFromFileSystemRepresentation(nint allocator, byte* path, nint length, byte isDirectory); // sonda-ignore: cs/unsafe-code

    [LibraryImport(CoreFoundation)]
    private static partial void CFRelease(nint value);

    [LibraryImport(Security)]
    private static partial int SecStaticCodeCreateWithPath(CfHandle path, uint flags, out nint code);

    [LibraryImport(Security)]
    private static partial int SecCodeCopyDesignatedRequirement(CfHandle code, uint flags, out nint requirement);

    [LibraryImport(Security, EntryPoint = "SecStaticCodeCheckValidity")]
    private static partial int CheckCode(CfHandle code, uint flags, CfHandle requirement);

    [LibraryImport(Security, EntryPoint = "SecStaticCodeCheckValidity")]
    private static partial int CheckCode(CfHandle code, uint flags, nint requirement);

    internal static void Swap(string installed, string staged)
    {
        if (Rename(installed, staged, SwapNames) != 0)
            throw new IOException("macOS could not atomically exchange the installed and staged app bundles.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
    }

    internal static CfHandle ReadRequirement(string bundle)
    {
        using var code = OpenCode(bundle);
        RequireSuccess(CheckCode(code, Validation, 0), "validate the installed app signature");
        RequireSuccess(SecCodeCopyDesignatedRequirement(code, 0, out var requirement), "read the app's designated signing requirement");
        return new CfHandle(requirement);
    }

    internal static void Verify(string bundle, CfHandle requirement)
    {
        using var code = OpenCode(bundle);
        RequireSuccess(CheckCode(code, Validation, requirement), "verify the bundle against the installed app's signing requirement");
    }

    // The UTF-8 buffer is pinned until the native URL constructor returns.
    private static unsafe CfHandle OpenCode(string bundle) // sonda-ignore: cs/unsafe-code
    {
        var path = Encoding.UTF8.GetBytes(bundle);
        fixed (byte* bytes = path)
        {
            using var url = new CfHandle(CFURLCreateFromFileSystemRepresentation(0, bytes, path.Length, 1));
            if (url.IsInvalid) throw new InvalidDataException("Could not construct the installed bundle URL.");
            RequireSuccess(SecStaticCodeCreateWithPath(url, 0, out var code), "open the app signature");
            return new CfHandle(code);
        }
    }

    private static void RequireSuccess(int status, string action)
    {
        if (status != 0) throw new InvalidDataException($"macOS could not {action} (OSStatus {status}).");
    }

    internal sealed class CfHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        internal CfHandle(nint value) : base(true) => SetHandle(value);

        protected override bool ReleaseHandle()
        {
            CFRelease(handle);
            return true;
        }
    }
}
