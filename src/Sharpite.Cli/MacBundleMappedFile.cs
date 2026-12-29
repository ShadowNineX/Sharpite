using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace Sharpite.Cli;

internal static class MacBundleMappedFile
{
    private const uint NoFollow = 1; // FSOPT_NOFOLLOW in Darwin sys/attr.h.
    private const uint RegularNode = 1; // VREG in Darwin sys/vnode.h.
    private const int ResultSize = 8;
    private const UnixFileMode SpecialModes = UnixFileMode.SetUser | UnixFileMode.SetGroup | UnixFileMode.StickyBit;

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct TypeAttributes
    {
        [FieldOffset(0)] internal ushort BitmapCount;
        [FieldOffset(4)] internal uint CommonAttributes;
    }

    // ATTR_CMN_OBJTYPE returns a 32-bit vnode type after the 32-bit reply length.
    [StructLayout(LayoutKind.Sequential)]
    private struct NodeType
    {
        internal uint Length, Type;
    }

    // Darwin's LP64 unistd.h declares unsigned int options for these two functions.
    [DllImport("libc", EntryPoint = "getattrlist", SetLastError = true)]
    private static extern int GetType([MarshalAs(UnmanagedType.LPUTF8Str)] string path, in TypeAttributes attributes,
        out NodeType result, nuint size, uint options);

    [DllImport("libc", EntryPoint = "fgetattrlist", SetLastError = true)]
    private static extern int GetType(int descriptor, in TypeAttributes attributes, out NodeType result, nuint size, uint options);

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    internal static string RequireRegular(string path, SafeFileHandle? handle = null)
    {
        if (OperatingSystem.IsMacOS() ? IsRegularMacFile(path, handle)
            : LinuxPackageAssets.IsRegularFile(path, "mapped macOS resource", handle))
            return path;
        throw new InvalidDataException($"Expected a regular mapped bundle resource file at '{path}'.");
    }

    [SupportedOSPlatform("macos"), SupportedOSPlatform("linux")]
    internal static void Copy(string source, string destination)
    {
        // Check before opening special files. Nonblocking, no-follow open and descriptor checking
        // also stop a FIFO or symlink substituted between the path check and open.
        RequireRegular(source);
        const int macOpenFlags = 0x01000000 | 0x100 | 4; // O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK
        const int linuxOpenFlags = (1 << 19) | (1 << 11); // O_CLOEXEC | O_NONBLOCK
        int linuxNoFollow = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 ? 1 << 15 : 1 << 17;
        int descriptor = Open(source, OperatingSystem.IsMacOS() ? macOpenFlags : linuxOpenFlags | linuxNoFollow);
        if (descriptor < 0)
            throw new IOException($"Could not open mapped bundle resource '{source}'.", new Win32Exception(Marshal.GetLastPInvokeError()));
        using var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        RequireRegular(source, handle);
        var mode = File.GetUnixFileMode(handle) & ~SpecialModes;
        using var input = new FileStream(handle, FileAccess.Read);
        using var output = new FileStream(destination, FileMode.CreateNew, FileAccess.Write);
        input.CopyTo(output);
        File.SetUnixFileMode(output.SafeFileHandle, mode);
    }

    private static bool IsRegularMacFile(string path, SafeFileHandle? handle)
    {
        var attributes = new TypeAttributes { BitmapCount = 5, CommonAttributes = 8 };
        NodeType result;
        int status, error;
        var retained = false;
        try
        {
            // fgetattrlist takes an int descriptor. Keep the handle alive until the call returns.
            handle?.DangerousAddRef(ref retained);
            status = handle is null ? GetType(path, attributes, out result, ResultSize, NoFollow)
                : GetType(handle.DangerousGetHandle().ToInt32(), attributes, out result, ResultSize, 0); // sonda-ignore: cs/dangerous-get-handle
            error = Marshal.GetLastPInvokeError();
        }
        finally
        {
            if (retained) handle!.DangerousRelease();
        }
        if (status != 0)
            throw new IOException($"Could not read mapped bundle resource type at '{path}'.", new Win32Exception(error));
        return result.Length == ResultSize && result.Type == RegularNode;
    }
}
