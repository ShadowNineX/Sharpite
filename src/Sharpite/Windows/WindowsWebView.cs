using System.ComponentModel;
using System.Globalization;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace Sharpite;

[SupportedOSPlatform("windows10.0.14393")]
internal static class WindowsWebView
{
    internal static string ResolveFixedRuntime(string baseDirectory, string directory)
    {
        var runtime = Path.GetFullPath(directory, baseDirectory);
        if (runtime.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(runtime).DriveType == DriveType.Network)
            throw new InvalidOperationException("A fixed WebView2 runtime must be on a local drive.");

        var executable = Path.Combine(runtime, "msedgewebview2.exe");
        try
        {
            using var file = File.OpenRead(executable);
            using var image = new PEReader(file);
            var headers = image.PEHeaders;
            if (headers.PEHeader is null || headers.CoffHeader.Characteristics.HasFlag(Characteristics.Dll))
                throw new BadImageFormatException("Expected a Windows executable.");
            var machine = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X86 => Machine.I386,
                Architecture.X64 => Machine.Amd64,
                Architecture.Arm64 => Machine.Arm64,
                _ => Machine.Unknown,
            };
            if (machine == Machine.Unknown || headers.CoffHeader.Machine != machine)
                throw new InvalidOperationException("The fixed WebView2 runtime must match the application's x86, x64 or ARM64 architecture.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            throw new InvalidOperationException($"Could not read the fixed WebView2 runtime at '{executable}'. " +
                "Deploy the complete Fixed Version runtime next to your app.", ex);
        }
        return runtime;
    }

    internal static int Attach(int id, nint parent, string url, string initJs, int transparent, int borderless,
        string profile, int width, int height, string? runtime, bool singleSignOn, WebView2StartOptions options, string? userAgent)
    {
        singleSignOn &= (options & WebView2StartOptions.InPrivate) == 0;
        var folder = ProfileDirectory(profile, singleSignOn);
        try
        {
            var environmentOptions = options | (singleSignOn ? WebView2StartOptions.SingleSignOn : 0);
            if (userAgent is not null)
                return Native.sp_webview_attach_with_user_agent(id, parent, url, initJs, transparent, borderless,
                    folder, width, height, runtime, environmentOptions, userAgent);
            if ((options & (WebView2StartOptions.FluentOverlayScrollbars | WebView2StartOptions.DisableJavaScript |
                WebView2StartOptions.InPrivate | WebView2StartOptions.DisableDownloads | WebView2StartOptions.DisableZoomControls |
                WebView2StartOptions.DisableBrowserAcceleratorKeys | WebView2StartOptions.DisableSwipeNavigation |
                WebView2StartOptions.EnableSwipeNavigation | WebView2StartOptions.DisablePasswordAutosave |
                WebView2StartOptions.EnablePasswordAutosave | WebView2StartOptions.NonClientRegions | WebView2StartOptions.CompositionMask)) != 0)
                return Native.sp_webview_attach_with_options(id, parent, url, initJs, transparent, borderless,
                    folder, width, height, runtime, environmentOptions);
            if ((options & WebView2StartOptions.DisableGeneralAutofill) != 0)
                return Native.sp_webview_attach_without_autofill(id, parent, url, initJs, transparent, borderless,
                    folder, width, height, runtime, singleSignOn ? 1 : 0);
            if (singleSignOn)
                return Native.sp_webview_attach_with_sso(id, parent, url, initJs, transparent, borderless, folder, width, height, runtime);
            if (runtime is null)
                return Native.sp_webview_attach(id, parent, url, initJs, transparent, borderless, folder, width, height);
            return Native.sp_webview_attach_with_runtime(id, parent, url, initJs, transparent, borderless, folder, width, height, runtime);
        }
        catch (EntryPointNotFoundException ex)
        {
            throw new InvalidOperationException("The loaded Sharpite native adapter does not support the requested WebView2 configuration. " +
                "Rebuild or deploy the adapter that matches the Sharpite package.", ex);
        }
    }

    internal static string ProfileDirectory(string profile, bool singleSignOn)
    {
        if (profile.Any(c => !char.IsAsciiLetterOrDigit(c))) throw new ArgumentException("Invalid profile key.", nameof(profile));
        var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create);
        if (root.Length == 0) throw new DirectoryNotFoundException("The local application data directory is unavailable.");
        return Directory.CreateDirectory(Path.Combine(root, "Sharpite", ProfileName(profile, singleSignOn))).FullName;
    }

    internal static string ProfileName(string profile, bool singleSignOn) =>
        (singleSignOn ? "sso-" : "") + (profile.Length == 0 ? DefaultProfile() : "profile-" + profile);

    // Preserve the adapter-path hash used by existing apps, even when hosted by dotnet.exe.
    private static unsafe string DefaultProfile() // sonda-ignore: cs/unsafe-code -- The loaded adapter lends its module handle for this call.
    {
        var path = new char[32768];
        fixed (char* buffer = path)
        {
            var module = (HMODULE)Native.sp_webview_module();
            if ((nint)module == 0) throw new InvalidOperationException("The WebView2 adapter is unavailable.");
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
