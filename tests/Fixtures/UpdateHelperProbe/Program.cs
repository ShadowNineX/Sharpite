using System.Diagnostics;
using System.Globalization;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

return Run(args);

static int Run(string[] args)
{
    const string appId = "org.sharpite.updateprobe";
    const string version = "2.0.0";
    if (args is not [var scenario, var stage] || scenario is not ("mismatch" or "bad-ready" or "success")) return 2;
    try
    {
        var image = Environment.ProcessPath ?? throw new InvalidOperationException("Missing process image.");
        var handoff = Environment.GetEnvironmentVariable("SHARPITE_WINDOWS_UPDATE_READY");
        if (handoff is not null)
        {
            Environment.SetEnvironmentVariable("SHARPITE_WINDOWS_UPDATE_READY", null);
            File.WriteAllText(Path.Combine(stage, "replacement-started"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            using var pipe = new NamedPipeClientStream(".", "sharpite-win-" + handoff, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(5000);
            var bytes = Encoding.UTF8.GetBytes(scenario == "bad-ready" ? "not-ready" : $"{appId}\n{version}");
            pipe.Write(bytes);
            pipe.Flush();
            if (scenario == "bad-ready")
            {
                Thread.Sleep(TimeSpan.FromSeconds(30));
                File.WriteAllText(Path.Combine(stage, "replacement-escaped"), "not stopped");
                return 3;
            }
            var timer = Stopwatch.StartNew();
            while (!File.Exists(Path.Combine(stage, "result.json")) && timer.Elapsed < TimeSpan.FromSeconds(20)) Thread.Sleep(20);
            File.WriteAllText(Path.Combine(stage, "replacement-exited"), "done");
            return 0;
        }
        var initial = Path.Combine(stage, "initial-started");
        if (File.Exists(initial))
        {
            using var restored = File.OpenHandle(image, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (!Native.GetFileInformationByHandle(restored, out var recovered)) throw new System.ComponentModel.Win32Exception();
            File.WriteAllText(Path.Combine(stage, "restored-identity"), IdentityText(recovered));
            File.WriteAllText(Path.Combine(stage, "original-restarted"), Environment.ProcessId.ToString(CultureInfo.InvariantCulture));
            return 0;
        }
        File.WriteAllText(initial, "started");
        using var file = File.OpenHandle(image, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (!Native.GetFileInformationByHandle(file, out var identity)) throw new System.ComponentModel.Win32Exception();
        File.WriteAllText(Path.Combine(stage, "original-identity"), IdentityText(identity));
        var fileId = ((ulong)identity.FileIndexHigh << 32) | identity.FileIndexLow;
        var write = ((ulong)identity.LastWriteHigh << 32) | identity.LastWriteLow;
        var size = ((ulong)identity.SizeHigh << 32) | identity.SizeLow;
        var hash = scenario == "mismatch" ? new string('0', 64) : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(Path.Combine(stage, "package.exe"))));
        using var self = Process.GetCurrentProcess();
        var start = new ProcessStartInfo(Path.Combine(stage, "sharpite_update.exe")) { UseShellExecute = false, WorkingDirectory = stage };
        foreach (var value in new[] { "portable", self.Id.ToString(CultureInfo.InvariantCulture), self.StartTime.ToUniversalTime().ToFileTimeUtc().ToString(CultureInfo.InvariantCulture),
                     hash, Path.GetFileName(stage)[".sharpite-win-update-".Length..], image, Path.GetDirectoryName(image)!, appId, version,
                     identity.Volume.ToString(CultureInfo.InvariantCulture), fileId.ToString(CultureInfo.InvariantCulture), write.ToString(CultureInfo.InvariantCulture), size.ToString(CultureInfo.InvariantCulture), scenario, stage })
            start.ArgumentList.Add(value);
        using var helper = Process.Start(start) ?? throw new InvalidOperationException("Could not start helper.");
        File.WriteAllText(Path.Combine(stage, "helper-pid"), helper.Id.ToString(CultureInfo.InvariantCulture));
        var ready = Stopwatch.StartNew();
        while (!File.Exists(Path.Combine(stage, "ready")))
        {
            if (helper.HasExited) throw new InvalidOperationException("Helper exited before accepting the handoff.");
            if (ready.Elapsed > TimeSpan.FromSeconds(15)) throw new TimeoutException("Helper did not accept the handoff.");
            Thread.Sleep(20);
        }
        using (File.Create(Path.Combine(stage, "apply"))) { }
        return 0;
    }
    catch (Exception exception)
    {
        File.WriteAllText(Path.Combine(stage, "probe-error.txt"), exception.ToString());
        return 1;
    }
}

static string IdentityText(FileIdentity value) => FormattableString.Invariant(
    $"{value.Volume}:{value.FileIndexHigh}:{value.FileIndexLow}:{value.LastWriteHigh}:{value.LastWriteLow}:{value.SizeHigh}:{value.SizeLow}");

internal static partial class Native
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool GetFileInformationByHandle(SafeFileHandle file, out FileIdentity info);
}

[StructLayout(LayoutKind.Sequential)]
internal struct FileIdentity
{
    internal uint Attributes;
    internal uint CreationLow, CreationHigh;
    internal uint AccessLow, AccessHigh;
    internal uint LastWriteLow, LastWriteHigh;
    internal uint Volume, SizeHigh, SizeLow, Links, FileIndexHigh, FileIndexLow;
}
