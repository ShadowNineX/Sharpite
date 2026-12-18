using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsWebView
{
    internal static string ProfileDirectory(string profile)
    {
        if (profile.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new ArgumentException("Invalid profile key.", nameof(profile));
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (root.Length == 0) throw new DirectoryNotFoundException("The local application data directory is unavailable.");
        var name = profile.Length == 0 ? DefaultProfile() : "profile-" + profile;
        return Directory.CreateDirectory(Path.Combine(root, "Sharpite", name)).FullName;
    }

    // Preserve the adapter-path hash used by existing apps, even when hosted by dotnet.exe.
    private static unsafe string DefaultProfile() // sonda-ignore: cs/unsafe-code -- GetModuleHandle returns a borrowed module handle.
    {
        var path = new char[32768];
        fixed (char* name = "sharpite_native.dll", buffer = path)
        {
            var module = PInvoke.GetModuleHandle(new PCWSTR(name));
            if ((nint)module == 0) throw new Win32Exception(Marshal.GetLastPInvokeError());
            var count = PInvoke.GetModuleFileName(module, buffer, (uint)path.Length);
            if (count == 0 || count >= path.Length) throw new Win32Exception(Marshal.GetLastPInvokeError());
            // The previous native adapter used towlower in the default C locale (ASCII only).
            ulong hash = 14695981039346656037;
            foreach (char c in path.AsSpan(0, (int)count))
                hash = unchecked((hash ^ (c is >= 'A' and <= 'Z' ? (char)(c + 32) : c)) * 1099511628211);
            return hash.ToString(CultureInfo.InvariantCulture);
        }
    }
}
