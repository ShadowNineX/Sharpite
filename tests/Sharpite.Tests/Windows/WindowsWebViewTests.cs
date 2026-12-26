using System.Buffers.Binary;
using System.Reflection.PortableExecutable;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32.UI.Shell;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Qualifies Windows WebView2 runtime configuration.</summary>
public sealed class WindowsWebViewTests
{
    /// <summary>Check the native SDK layouts after the AnyCPU assembly is loaded by a specific host.</summary>
    [Fact]
    public void NativeLayoutsMatchWindowsSdk()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10)) return;
        Assert.Equal(IntPtr.Size == 4 ? 956 : 976, Unsafe.SizeOf<NOTIFYICONDATAW>());
        Assert.Equal(IntPtr.Size == 4 ? 28 : 40, Unsafe.SizeOf<NOTIFYICONIDENTIFIER>());
        Assert.Equal(IntPtr.Size == 4 ? 32 : 40, Unsafe.SizeOf<NativeAssetStream>());
        Assert.Equal(8, Marshal.OffsetOf<NativeAssetStream>(nameof(NativeAssetStream.Length)));
        Assert.Equal(16, Marshal.OffsetOf<NativeAssetStream>(nameof(NativeAssetStream.Read)));
    }

    /// <summary>Returning to the default mode cannot reuse a profile from account-enabled browsing.</summary>
    [Fact]
    public void SingleSignOnSeparatesBrowserProfilesAndPreservesLegacyNames()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        Assert.Equal("profile-demo", WindowsWebView.ProfileName("demo", false));
        Assert.Equal("sso-profile-demo", WindowsWebView.ProfileName("demo", true));
        var original = WindowsWebView.ProfileName("", false);
        Assert.NotEmpty(original);
        Assert.Equal("sso-" + original, WindowsWebView.ProfileName("", true));
    }

    /// <summary>A selected runtime must contain a browser executable for the app's architecture.</summary>
    [Fact]
    [SupportedOSPlatform("windows10.0.14393")]
    public void FixedRuntimeRequiresAnExecutableForTheProcessArchitecture()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var fixture = Directory.CreateTempSubdirectory("sharpite-webview2-test-");
        try
        {
            var runtime = Path.Combine(fixture.FullName, "webview2");
            var executable = Path.Combine(runtime, "msedgewebview2.exe");
            var missing = Assert.Throws<InvalidOperationException>(
                () => WindowsWebView.ResolveFixedRuntime(fixture.FullName, "webview2"));
            Assert.Contains("Deploy the complete Fixed Version runtime", missing.Message, StringComparison.Ordinal);

            Directory.CreateDirectory(runtime);
            File.WriteAllText(executable, "Not a PE executable");
            Assert.Throws<InvalidOperationException>(() => WindowsWebView.ResolveFixedRuntime(fixture.FullName, "webview2"));

            var imageBytes = File.ReadAllBytes(Environment.ProcessPath!);
            File.WriteAllBytes(executable, imageBytes);
            Assert.Equal(runtime, WindowsWebView.ResolveFixedRuntime(fixture.FullName, "webview2"));

            using var image = new PEReader(new MemoryStream(imageBytes, writable: false));
            var otherArchitecture = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? Machine.Amd64 : Machine.Arm64;
            BinaryPrimitives.WriteUInt16LittleEndian(imageBytes.AsSpan(image.PEHeaders.CoffHeaderStartOffset), (ushort)otherArchitecture);
            File.WriteAllBytes(executable, imageBytes);
            var mismatch = Assert.Throws<InvalidOperationException>(
                () => WindowsWebView.ResolveFixedRuntime(fixture.FullName, "webview2"));
            Assert.Contains("match the application's x86, x64 or ARM64 architecture", mismatch.Message, StringComparison.Ordinal);
        }
        finally { fixture.Delete(recursive: true); }
    }
}
