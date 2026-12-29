using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Sharpite;

/// <summary>Encoding of individual local file log records.</summary>
public enum FileLogFormat
{
    /// <summary>One JSON object per line.</summary>
    JsonLines,
    /// <summary>One human-readable text record per line.</summary>
    Text
}

/// <summary>Timestamp zone for a local file destination.</summary>
public enum FileLogTimeZone
{
    /// <summary>Use UTC.</summary>
    Utc,
    /// <summary>Use the system local time zone.</summary>
    Local
}

/// <summary>Behavior when a local log reaches its size limit.</summary>
public enum FileLogRotation
{
    /// <summary>Retain the configured number of numbered archives.</summary>
    Numbered,
    /// <summary>Discard the previous active file without creating an archive.</summary>
    KeepOne,
    /// <summary>Archive each previous file and leave retention to the application or its operator.</summary>
    KeepAll
}

/// <summary>Behavior when a local log is opened for a new session.</summary>
public enum FileLogOpenStrategy
{
    /// <summary>Append to the previous session's log.</summary>
    Append,
    /// <summary>Start a new log and apply the rotation policy to a nonempty previous log.</summary>
    Rotate
}

/// <summary>A snapshot passed to a trusted local file filter or formatter.</summary>
/// <param name="Timestamp">The timestamp in the destination's selected time zone.</param>
/// <param name="Level">The log level.</param>
/// <param name="Category">The logger category.</param>
/// <param name="EventId">The event ID.</param>
/// <param name="EventName">The optional event name.</param>
/// <param name="Message">The formatted message.</param>
/// <param name="Fields">The bounded structured fields.</param>
public sealed record FileLogRecord(DateTimeOffset Timestamp, string Level, string Category,
    int EventId, string? EventName, string Message, IReadOnlyDictionary<string, string?> Fields);

/// <summary>Configures one bounded local file log destination.</summary>
public sealed record FileLogOptions
{
    /// <summary>Minimum accepted log level.</summary>
    public LogLevel Minimum { get; init; } = LogLevel.Information;
    /// <summary>Maximum active file size in bytes, at least 4096.</summary>
    public long MaxBytes { get; init; } = 4 * 1024 * 1024;
    /// <summary>Number of numbered archives to retain, from zero to 32.</summary>
    public int Archives { get; init; } = 3;
    /// <summary>Record encoding; defaults to JSON Lines.</summary>
    public FileLogFormat Format { get; init; } = FileLogFormat.JsonLines;
    /// <summary>Timestamp zone; defaults to UTC.</summary>
    public FileLogTimeZone TimeZone { get; init; } = FileLogTimeZone.Utc;
    /// <summary>Rotation policy; defaults to numbered archives.</summary>
    public FileLogRotation Rotation { get; init; } = FileLogRotation.Numbered;
    /// <summary>How to open the existing log on the first write; defaults to append.</summary>
    public FileLogOpenStrategy OpenStrategy { get; init; } = FileLogOpenStrategy.Append;
    /// <summary>Optional trusted filter evaluated before a record is formatted or written to this destination.</summary>
    public Func<FileLogRecord, bool>? Filter { get; init; }
    /// <summary>Optional trusted formatter for text records. Newlines are escaped.</summary>
    public Func<FileLogRecord, string>? TextFormatter { get; init; }

    internal void Validate()
    {
        if (!Enum.IsDefined(Minimum)) throw new ArgumentOutOfRangeException(nameof(Minimum));
        if (MaxBytes < 4096) throw new ArgumentOutOfRangeException(nameof(MaxBytes));
        if (Archives is < 0 or > 32) throw new ArgumentOutOfRangeException(nameof(Archives));
        if (!Enum.IsDefined(Format)) throw new ArgumentOutOfRangeException(nameof(Format));
        if (!Enum.IsDefined(TimeZone)) throw new ArgumentOutOfRangeException(nameof(TimeZone));
        if (!Enum.IsDefined(Rotation)) throw new ArgumentOutOfRangeException(nameof(Rotation));
        if (!Enum.IsDefined(OpenStrategy)) throw new ArgumentOutOfRangeException(nameof(OpenStrategy));
        if (TextFormatter is not null && Format != FileLogFormat.Text)
            throw new ArgumentException("A custom formatter requires text format.", nameof(TextFormatter));
    }
}

public sealed partial class SharpiteBuilder
{
    /// <summary>Adds a local file log destination with explicit formatting and rotation options.</summary>
    /// <param name="path">A file path, relative to the application directory when not absolute.</param>
    /// <param name="options">Options for this destination.</param>
    /// <returns>This builder.</returns>
    public SharpiteBuilder AddConfiguredLogFile(string path, FileLogOptions options)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(options);
        options.Validate();
        var fullPath = Path.GetFullPath(path, AppContext.BaseDirectory);
        if (Path.GetFileName(fullPath).Length == 0) throw new ArgumentException("Supply a log file name.", nameof(path));
        Services.AddSingleton<ILoggerProvider>(_ => new FileLogProvider(fullPath, options));
        return this;
    }
}
