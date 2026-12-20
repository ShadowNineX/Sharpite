using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sharpite;

public sealed partial class SharpiteBuilder
{
    private LogLevel? webViewLogLevel;

    /// <summary>Forwards live app logs to local windows with <see cref="DesktopAccess.LogRead"/>.</summary>
    /// <param name="minimum">The lowest severity allowed for this destination.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder ForwardLogsToWebViews(LogLevel minimum = LogLevel.Information)
    {
        if (!Enum.IsDefined(minimum)) throw new ArgumentOutOfRangeException(nameof(minimum));
        if (webViewLogLevel is null)
        {
            Services.AddSingleton(_ => new WebViewLogProvider(webViewLogLevel!.Value));
            Services.AddSingleton<ILoggerProvider>(static services => services.GetRequiredService<WebViewLogProvider>());
        }
        webViewLogLevel = minimum;
        return this;
    }

    /// <summary>Adds a rotating local JSON Lines destination to the app's logging pipeline.</summary>
    /// <param name="path">The file path. Relative paths resolve from the application directory.</param>
    /// <param name="minimum">The lowest severity allowed for this destination.</param>
    /// <param name="maxBytes">Maximum size of the active file in bytes, at least 4096.</param>
    /// <param name="archives">Number of numbered archives to retain, from zero to 32.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder AddLogFile(string path, LogLevel minimum = LogLevel.Information, long maxBytes = 4 * 1024 * 1024, int archives = 3)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!Enum.IsDefined(minimum)) throw new ArgumentOutOfRangeException(nameof(minimum));
        if (maxBytes < 4096) throw new ArgumentOutOfRangeException(nameof(maxBytes));
        if (archives is < 0 or > 32) throw new ArgumentOutOfRangeException(nameof(archives));
        var fullPath = Path.GetFullPath(path, AppContext.BaseDirectory);
        if (Path.GetFileName(fullPath).Length == 0) throw new ArgumentException("Supply a log file name.", nameof(path));
        Services.AddSingleton<ILoggerProvider>(_ => new FileLogProvider(fullPath, minimum, maxBytes, archives));
        return this;
    }
}

public sealed partial class Window
{
    internal const string FrontendLogCategory = "Sharpite.Frontend";

    private Export ResolveLog(DesktopMethod method, Document sender) =>
        new(null, true, (_, args, token) => WriteFrontendLog(method, sender, args, null, token))
        {
            InvokeOptional = (_, args, omitted, token) => WriteFrontendLog(method, sender, args, omitted, token)
        };

    private sealed class FrontendLogState(string message) : Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
    {
        internal string Message => message;
    }

    private async ValueTask<JsonElement> WriteFrontendLog(DesktopMethod method, Document sender, JsonElement args,
        string? omitted, CancellationToken token)
    {
        int count = method.SuppliedCount(args.GetArrayLength(), omitted);
        var level = method.Name switch
        {
            "log.trace" => LogLevel.Trace,
            "log.debug" => LogLevel.Debug,
            "log.info" => LogLevel.Information,
            "log.warn" => LogLevel.Warning,
            "log.error" => LogLevel.Error,
            "log.critical" => LogLevel.Critical,
            _ => throw new InvalidOperationException("Unknown frontend log level.")
        };
        var message = ValidateLogText(args[0].GetString(), DesktopLogProvider.MessageLimit);
        var state = new FrontendLogState(message) { ["Window"] = Name };
        if (count > 1)
        {
            var options = args[1].Deserialize(DesktopJson.Default.FrontendLogOptions)
                ?? throw new ArgumentException("Expected frontend log options.");
            if (options.File is { } file) state.Add("File", ValidateLogText(file, DesktopLogProvider.ValueLimit));
            if (options.Line is { } line)
            {
                ArgumentOutOfRangeException.ThrowIfNegativeOrZero(line);
                state.Add("Line", line);
            }
            if (options.KeyValues is { } values)
            {
                if (values.Count > DesktopLogProvider.FieldsLimit - 3) throw new ArgumentException("Too many frontend log fields.");
                foreach (var (name, value) in values)
                {
                    if (name.Length is < 1 or > 64 || name.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('_' or '.' or '-')) ||
                        name.Equals("File", StringComparison.OrdinalIgnoreCase) || name.Equals("Line", StringComparison.OrdinalIgnoreCase) ||
                        !state.TryAdd(name, ValidateLogText(value, DesktopLogProvider.ValueLimit)))
                        throw new ArgumentException("Invalid or reserved frontend log field.");
                }
            }
        }
        await app.DispatchAsync(() =>
        {
            token.ThrowIfCancellationRequested();
            if (document != sender || !Permits(DesktopAccess.LogWrite)) throw new OperationCanceledException();
        }).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(FrontendLogCategory);
        logger.Log(level, new EventId(0, "Frontend"), state, null, static (entry, _) => entry.Message);
        return JsonSerializer.SerializeToElement((string?)null, BridgeJson.Default.String);
    }

    private static string ValidateLogText(string? value, int max)
    {
        if (value is null || value.Length > max || value.Any(c => char.IsControl(c) && c is not ('\t' or '\r' or '\n')))
            throw new ArgumentException("Invalid frontend log text.");
        return value;
    }
}
