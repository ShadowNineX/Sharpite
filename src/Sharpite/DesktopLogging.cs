using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Sharpite;

internal sealed record FrontendLogOptions(string? File, int? Line, Dictionary<string, string>? KeyValues);
internal sealed record DesktopLogEntry(DateTimeOffset Timestamp, string Level, string Category,
    int EventId, string? EventName, string Message, IReadOnlyDictionary<string, string?> Fields);

internal abstract class DesktopLogProvider(LogLevel minimum) : ILoggerProvider
{
    internal const int MessageLimit = 8192;
    internal const int FieldsLimit = 24;
    internal const int ValueLimit = 1024;

    protected virtual bool Available => true;
    protected abstract void Publish(DesktopLogEntry entry);

    public ILogger CreateLogger(string categoryName) => new SinkLogger(this, categoryName);
    public abstract void Dispose();

    private bool IsEnabled(LogLevel level) => level >= minimum && level < LogLevel.None && Available;

    private sealed class SinkLogger(DesktopLogProvider provider, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => provider.IsEnabled(logLevel);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            var message = Bound(formatter(state, exception), MessageLimit);
            var fields = new Dictionary<string, string?>(StringComparer.Ordinal);
            if (state is IEnumerable<KeyValuePair<string, object?>> properties)
            {
                foreach (var (key, value) in properties.Take(FieldsLimit + 1))
                {
                    if (key is null or "{OriginalFormat}" || fields.Count == FieldsLimit) continue;
                    if (value is null or string || value.GetType().IsPrimitive || value is decimal)
                        fields.TryAdd(Bound(key, 128), value is null ? null : Bound(Convert.ToString(value, CultureInfo.InvariantCulture)!, ValueLimit));
                }
            }
            provider.Publish(new(DateTimeOffset.UtcNow, Name(logLevel), Bound(category, 256), eventId.Id,
                eventId.Name is null ? null : Bound(eventId.Name, 128), message, fields));
        }
    }

    private static string Bound(string value, int limit)
    {
        if (value.Length <= limit) return value;
        if (char.IsHighSurrogate(value[limit - 1])) limit--;
        return value[..limit];
    }

    private static string Name(LogLevel level) => level switch
    {
        LogLevel.Trace => "trace",
        LogLevel.Debug => "debug",
        LogLevel.Information => "info",
        LogLevel.Warning => "warn",
        LogLevel.Error => "error",
        LogLevel.Critical => "critical",
        _ => throw new ArgumentOutOfRangeException(nameof(level))
    };
}
