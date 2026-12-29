using System.CommandLine;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite.Cli;

internal static class InstallerInspection
{
    private static readonly Guid DnsNamespace = new("6ba7b810-9dad-11d1-80b4-00c04fd430c8");

    internal static Command Create()
    {
        var manifest = new Option<string>("--manifest") { Description = "Read the configured UpgradeCode from this Windows manifest." };
        var productName = new Option<string>("--tauri-product-name") { Description = "Calculate Tauri's default code for this original productName." };
        var upgradeCode = new Command("wix-upgrade-code", "Print a configured MSI UpgradeCode or compare Tauri's default.") { manifest, productName };
        upgradeCode.Validators.Add(result =>
        {
            if ((result.GetValue(manifest) is null) == (result.GetValue(productName) is null))
                result.AddError("Specify exactly one of --manifest and --tauri-product-name.");
        });
        upgradeCode.SetAction(result =>
        {
            var code = result.GetValue(manifest) is { } path
                ? WindowsInstallerFiles.RequireMsiUpgradeCode(WindowsInstallerFiles.ReadManifest(path))
                : TauriDefaultUpgradeCode(result.GetRequiredValue(productName));
            Console.WriteLine(code.ToString("D"));
            return 0;
        });
        return new Command("inspect", "Inspect packaging metadata.") { upgradeCode };
    }

    internal static Guid TauriDefaultUpgradeCode(string productName)
    {
        if (string.IsNullOrWhiteSpace(productName)) throw new ArgumentException("Specify the original Tauri productName.");

        var name = productName + ".exe.app.x64";
        var input = new byte[16 + Encoding.UTF8.GetByteCount(name)];
        DnsNamespace.TryWriteBytes(input, bigEndian: true, out _);
        Encoding.UTF8.GetBytes(name, input.AsSpan(16));
        var digest = SHA1.HashData(input); // sonda-ignore: cs/weak-hash -- UUIDv5 requires SHA-1 for this public package identifier.
        digest[6] = (byte)((digest[6] & 0x0f) | 0x50);
        digest[8] = (byte)((digest[8] & 0x3f) | 0x80);
        return new Guid(digest.AsSpan(0, 16), bigEndian: true);
    }
}
