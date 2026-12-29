using System.Reflection;
using System.Security.Cryptography;
using System.Text;

namespace Sharpite;

/// <summary>The desktop's preferred application appearance.</summary>
public enum SystemTheme
{
    /// <summary>No preference is available.</summary>
    Unknown = -1,
    /// <summary>Light colors.</summary>
    Light,
    /// <summary>Dark colors.</summary>
    Dark
}

/// <summary>Local diagnostic details for the application's own error handler.</summary>
/// <param name="Source">Subsystem reporting the error.</param>
/// <param name="Message">Description, which can include application data.</param>
/// <param name="WindowName">Affected window if known.</param>
/// <param name="Exception">Managed exception if available.</param>
public sealed record AppError(string Source, string Message, string? WindowName = null, Exception? Exception = null);

public sealed partial class SharpiteBuilder
{
    internal string[] Arguments = [];
    internal string[] StartupArguments { get; private set; } = [];
    internal string AppId = Assembly.GetEntryAssembly()?.GetName().Name ?? AppDomain.CurrentDomain.FriendlyName;
    internal string? DisplayName, AppVersion, IconPath;
    internal bool CaptureErrors;
    internal int RecoveryLimit;
    internal TimeSpan ShutdownLimit = Timeout.InfiniteTimeSpan;

    /// <summary>Sets the stable application ID, display name and optional version returned by the desktop API.</summary>
    /// <remarks>Use the same ID across upgrades. The version defaults to the entry assembly version.</remarks>
    public SharpiteBuilder Identity(string id, string name, string? version = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (id.Length > 128 || !char.IsAsciiLetterOrDigit(id[0]) ||
            id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or '_')))
            throw new ArgumentException("Use an application ID such as org.example.notes.", nameof(id));
        DisplayName = DesktopInput.Text(name);
        AppVersion = version is null ? null : DesktopInput.Text(version);
        AppId = id;
        return this;
    }

    /// <summary>Sets the fixed arguments for this app's desktop login startup entry.</summary>
    /// <param name="arguments">Separate launch arguments in their original order.</param>
    /// <returns>This builder.</returns>
    /// <remarks>Enable startup separately to install or update the entry. Existing process arguments are never copied into it.</remarks>
    public SharpiteBuilder WithStartupArguments(params string[] arguments)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        var copy = arguments.ToArray();
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        foreach (var argument in copy)
        {
            if (argument is null || argument.Contains('\0'))
                throw new ArgumentException("Startup arguments must be nonnull strings without NUL characters.", nameof(arguments));
            try { encoding.GetByteCount(argument); }
            catch (EncoderFallbackException ex)
            {
                throw new ArgumentException("Startup arguments must contain well-formed Unicode.", nameof(arguments), ex);
            }
        }
        StartupArguments = copy;
        return this;
    }

    /// <summary>Overrides the window and default tray icon at runtime. Use ICO on Windows and PNG elsewhere.</summary>
    public SharpiteBuilder Icon(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        IconPath = Path.GetFullPath(path, AppContext.BaseDirectory);
        return this;
    }

    /// <summary>Report local script errors and unhandled rejections outside development mode as well.</summary>
    public SharpiteBuilder CaptureFrontendErrors(bool enabled = true) { CaptureErrors = enabled; return this; }

    /// <summary>Limit how long disposal waits for background work. By default disposal waits for all scopes.</summary>
    /// <remarks>On timeout an error is reported. Ownership stays with the cleanup task until all scopes have stopped.</remarks>
    public SharpiteBuilder ShutdownTimeout(TimeSpan timeout)
    {
        if (timeout != Timeout.InfiniteTimeSpan && (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > uint.MaxValue - 1))
            throw new ArgumentOutOfRangeException(nameof(timeout));
        ShutdownLimit = timeout;
        return this;
    }

    /// <summary>Recreate a crashed webview from its window definition up to the given number of times per window name.</summary>
    public SharpiteBuilder RecoverWebViews(int maxRestarts = 1)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(maxRestarts);
        RecoveryLimit = maxRestarts;
        return this;
    }
}

public sealed partial class SharpiteApp
{
    private readonly Dictionary<string, int> recoveries = new(StringComparer.Ordinal);
    private readonly HashSet<int> restarting = [];

    /// <summary>Occurs on desktop appearance changes.</summary>
    public event Action<SystemTheme>? ThemeChanged;
    /// <summary>Reports callback, frontend, host and webview failures locally. No report is uploaded.</summary>
    public event Action<AppError>? Error;
    /// <summary>Cancelled on shutdown so hosted work can finish before the service provider is disposed.</summary>
    public CancellationToken Stopping => stopped.Token;
    /// <summary>Reads the current desktop color preference.</summary>
    public Task<SystemTheme> GetThemeAsync() => OnUiAsync(() => (SystemTheme)Native.sp_theme());

    internal static string StorageKey(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];

    private void OnUnhandledException(object sender, UnhandledExceptionEventArgs args)
    {
        if (args.ExceptionObject is Exception error) Report(new("unhandled", error.Message, Exception: error));
    }

    internal void Report(AppError error)
    {
        Console.Error.WriteLine($"Sharpite {error.Source} ({error.WindowName ?? "app"}): {error.Message}");
        try { Error?.Invoke(error); }
        catch (Exception ex) { Console.Error.WriteLine($"Sharpite error handler failed ({ex.GetType().Name})."); }
    }

    internal bool FrontendDiagnostics => builder.CaptureErrors || Diagnostics.Enabled || assets?.DevelopmentRoot is not null;

    internal void RestoreMainWindow()
    {
        if (!quitting && !macActivationProhibited) EnsureMainWindow(Create).Show();
    }

    internal Window EnsureMainWindow(Func<WindowOptions, Window> create) =>
        TryGetWindow("main", out var existing) ? existing : create(builder.Definitions["main"]);

    internal bool CanRecover(string name)
    {
        var count = recoveries.GetValueOrDefault(name);
        if (count >= builder.RecoveryLimit) return false;
        recoveries[name] = count + 1;
        return true;
    }

    private void RendererLost(Window window, string diagnostic)
    {
        if (quitting || restarting.Contains(window.Id)) return;
        Report(new("webview", diagnostic, window.Name));
        window.EndDocument();
        if (!CanRecover(window.Name))
        {
            Environment.ExitCode = 1;
            ForceQuit();
            return;
        }
        restarting.Add(window.Id);
        Post(() => Native.sp_close(window.Id));
    }

    private void Recreate(WindowOptions options)
    {
        if (quitting || TryGetWindow(options.Name, out _)) return;
        try { Create(options); }
        catch (Exception ex)
        {
            Report(new("recovery", ex.Message, options.Name, ex));
            Environment.ExitCode = 1;
            ForceQuit();
        }
    }

    private void Broadcast(string eventName, object data)
    {
        foreach (var window in windows.Values) window.DesktopEvent(eventName, data);
    }

    /// <summary>Checks whether this installation is registered for the current user's desktop login.</summary>
    public Task<bool> IsStartupEnabledAsync() => OnUiAsync(() => Startup(-1));

    /// <summary>Enables or disables this installation's per-user desktop login startup entry.</summary>
    /// <remarks>Use a stable Windows apphost, Linux apphost or AppImage, or installed macOS app bundle.
    /// The entry uses the arguments set by <see cref="SharpiteBuilder.WithStartupArguments"/>.</remarks>
    public Task<bool> SetStartupEnabledAsync(bool enabled) => OnUiAsync(() => Startup(enabled ? 1 : 0));

    internal bool Startup(int mode)
    {
        if (OperatingSystem.IsLinux())
        {
            if (developmentRestart is not null || assets?.DevelopmentRoot is not null)
                throw new PlatformNotSupportedException("Startup requires an installed Linux apphost or AppImage.");
            var executable = GetAppImageLaunch()?.Path ?? Environment.ProcessPath;
            return LinuxStartup.Set(Info.Id, Info.Name, executable, mode, builder.StartupArguments);
        }
        if (OperatingSystem.IsMacOS())
        {
            if (developmentRestart is not null || assets?.DevelopmentRoot is not null)
                throw new PlatformNotSupportedException("Startup requires an installed macOS app bundle.");
            return MacStartup.Set(Info.Id, Environment.ProcessPath, mode, builder.StartupArguments);
        }
        if (!OperatingSystem.IsWindowsVersionAtLeast(10) || Folder(Environment.SpecialFolder.Startup) is not { } folder ||
            Environment.ProcessPath is not { } target ||
            string.Equals(Path.GetFileName(target), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
            throw new PlatformNotSupportedException("Startup requires a Windows apphost.");
        var path = Path.Combine(folder, $"Sharpite-{StorageKey(Info.Id)}.lnk");
        return WindowsShell.Startup(path, target, mode, builder.StartupArguments);
    }
}
