using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Storage.Packaging.Appx;

namespace Sharpite;

[SupportedOSPlatform("windows10.0")]
internal static unsafe class WindowsAppRuntime // sonda-ignore: cs/unsafe-code -- CsWin32 uses raw pointers for process-owned dependency IDs.
{
    private static readonly object gate = new();
    private static bool loaded;

    internal static bool EnsureLoaded()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22000))
            return false;
        var architecture = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.X86 => PackageDependencyProcessorArchitectures.PackageDependencyProcessorArchitectures_X86,
            Architecture.X64 => PackageDependencyProcessorArchitectures.PackageDependencyProcessorArchitectures_X64,
            Architecture.Arm64 => PackageDependencyProcessorArchitectures.PackageDependencyProcessorArchitectures_Arm64,
            _ => PackageDependencyProcessorArchitectures.PackageDependencyProcessorArchitectures_None
        };
        if (architecture == PackageDependencyProcessorArchitectures.PackageDependencyProcessorArchitectures_None) return false;
        lock (gate)
        {
            if (loaded) return true;
            PWSTR id = default;
            bool created = false;
            try
            {
                PACKAGE_VERSION version = default;
                version.Major = 2;
                const string family = "Microsoft.WindowsAppRuntime.2_8wekyb3d8bbwe";
                fixed (char* familyName = family)
                {
                    if (PInvoke.TryCreatePackageDependency(default, familyName, version,
                        architecture,
                        PackageDependencyLifetimeKind.PackageDependencyLifetimeKind_Process, default,
                        CreatePackageDependencyOptions.CreatePackageDependencyOptions_None, &id).Value < 0)
                        return false;
                }
                created = true;
                PACKAGEDEPENDENCY_CONTEXT context = default;
                if (PInvoke.AddPackageDependency(id, 0, AddPackageDependencyOptions.AddPackageDependencyOptions_None,
                    &context, null).Value < 0 || context.IsNull)
                    return false;
                // XAML can retain framework objects until exit, so the process-scoped
                // graph reference must remain active for the lifetime of the process.
                loaded = true;
                return true;
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or ExternalException)
            {
                return false;
            }
            finally
            {
                if (id.Value != null)
                {
                    try
                    {
                        if (created && !loaded) PInvoke.DeletePackageDependency(id);
                    }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
                    finally { PInvoke.HeapFree(PInvoke.GetProcessHeap(), 0, id.Value); }
                }
            }
        }
    }
}
