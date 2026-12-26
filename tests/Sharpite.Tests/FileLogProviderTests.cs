using Microsoft.Extensions.Logging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks independently configured local log destinations.</summary>
public sealed class FileLogProviderTests
{
    /// <summary>Custom text formatting uses local timestamps and isolates formatter failures.</summary>
    [Fact]
    public void TextFormatterIsScopedAndFailuresDoNotStopTheWriter()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-file-log-").FullName;
        try
        {
            var file = Path.Combine(directory, "app.log");
            var options = new FileLogOptions
            {
                Format = FileLogFormat.Text,
                TimeZone = FileLogTimeZone.Local,
                TextFormatter = record => record.Message == "bad" ? throw new InvalidOperationException("private") :
                    $"{record.Timestamp:zzz}|{record.Category}|{record.Message}|{record.Fields["Value"]}"
            };
            using (var provider = new FileLogProvider(file, options))
            {
                var logger = provider.CreateLogger("example");
                logger.LogInformation("bad");
                logger.LogInformation("line\n{Value}", "value");
            }
            var line = Assert.Single(File.ReadAllLines(file));
            var offset = DateTimeOffset.UtcNow.ToLocalTime().ToString("zzz");
            Assert.Equal($"{offset}|example|line\\nvalue|value", line);
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>KeepOne bounds the active file without creating numbered archives.</summary>
    [Fact]
    public void KeepOneRotatesWithoutArchives()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-file-log-").FullName;
        try
        {
            var file = Path.Combine(directory, "app.log");
            using (var provider = new FileLogProvider(file, new FileLogOptions
                { Format = FileLogFormat.Text, Rotation = FileLogRotation.KeepOne, MaxBytes = 4096 }))
            {
                var logger = provider.CreateLogger("test");
                for (int i = 0; i < 20; i++) logger.LogWarning("{Index} {Text}", i, new string('x', 500));
            }
            Assert.InRange(new FileInfo(file).Length, 1, 4096);
            Assert.False(File.Exists(file + ".1"));
            Assert.Contains("19 ", File.ReadAllText(file));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>Existing default-literal calls remain unambiguous and configured options are validated.</summary>
    [Fact]
    public void ConfigurationPreservesExistingOverload()
    {
        var builder = SharpiteApp.CreateBuilder();
        builder.AddLogFile("legacy.jsonl", default);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddConfiguredLogFile("app.log", new() { Archives = 33 }));
        Assert.Throws<ArgumentException>(() => builder.AddConfiguredLogFile("app.log", new() { TextFormatter = _ => "x" }));
    }
}
