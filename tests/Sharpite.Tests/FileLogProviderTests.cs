using Microsoft.Extensions.Logging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks independently configured local log destinations.</summary>
public sealed class FileLogProviderTests
{
    /// <summary>Filters one destination before opening or rotating files and keeps the writer alive after filter failures.</summary>
    [Fact]
    public void FilterIsIndependentAndRunsBeforeOpeningOrRotating()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-file-log-").FullName;
        try
        {
            var file = Path.Combine(directory, "selected.log");
            var all = Path.Combine(directory, "all.log");
            File.WriteAllText(file, "previous\n");
            var options = new FileLogOptions
            {
                Format = FileLogFormat.Text,
                OpenStrategy = FileLogOpenStrategy.Rotate,
                Filter = entry => entry.Message == "bad filter" ? throw new InvalidOperationException("private") :
                    entry.Category == "included" && entry.Fields.ContainsKey("Project"),
                TextFormatter = entry => entry.Message
            };
            using (var provider = new FileLogProvider(file, options))
            {
                var logger = provider.CreateLogger("included");
                logger.LogWarning("no field");
                logger.LogWarning("bad filter");
            }
            Assert.Equal("previous\n", File.ReadAllText(file));
            Assert.False(File.Exists(file + ".lock"));
            Assert.False(File.Exists(file + ".1"));

            using (var selected = new FileLogProvider(file, options))
            using (var unfiltered = new FileLogProvider(all, options with { Filter = null }))
            {
                foreach (var provider in new[] { selected, unfiltered })
                {
                    provider.CreateLogger("excluded").LogWarning("Exclude {Project}", "first");
                    provider.CreateLogger("included").LogWarning("bad filter");
                    provider.CreateLogger("included").LogWarning("Keep {Project}", "second");
                }
            }
            Assert.Equal("previous\n", File.ReadAllText(file + ".1"));
            Assert.Equal(["Keep second"], File.ReadAllLines(file));
            Assert.Equal(["Exclude first", "bad filter", "Keep second"], File.ReadAllLines(all));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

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

    /// <summary>Opening a new session keeps the previous active file only when configured.</summary>
    [Theory]
    [InlineData(FileLogOpenStrategy.Append, FileLogRotation.Numbered, 1, "nonempty")]
    [InlineData(FileLogOpenStrategy.Rotate, FileLogRotation.Numbered, 1, "nonempty")]
    [InlineData(FileLogOpenStrategy.Rotate, FileLogRotation.Numbered, 0, "nonempty")]
    [InlineData(FileLogOpenStrategy.Rotate, FileLogRotation.KeepOne, 1, "nonempty")]
    [InlineData(FileLogOpenStrategy.Rotate, FileLogRotation.Numbered, 1, "empty")]
    [InlineData(FileLogOpenStrategy.Rotate, FileLogRotation.Numbered, 1, "missing")]
    public void OpenStrategyAppliesOnlyOnFirstAcceptedWrite(FileLogOpenStrategy strategy,
        FileLogRotation rotation, int archives, string previous)
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-file-log-").FullName;
        try
        {
            var file = Path.Combine(directory, "app.log");
            if (previous != "missing") File.WriteAllText(file, previous == "empty" ? "" : "previous\n");
            var options = new FileLogOptions
            {
                Format = FileLogFormat.Text,
                OpenStrategy = strategy,
                Rotation = rotation,
                Archives = archives,
                MaxBytes = 4096,
                TextFormatter = entry => entry.Message
            };
            using (var provider = new FileLogProvider(file, options))
                provider.CreateLogger("test").LogWarning("{Text}", new string('x', 4096));
            Assert.False(File.Exists(file + ".1"));
            if (previous == "nonempty") Assert.Equal("previous\n", File.ReadAllText(file));
            else if (previous == "empty") Assert.Empty(File.ReadAllText(file));
            else Assert.False(File.Exists(file));

            using (var provider = new FileLogProvider(file, options))
            {
                var logger = provider.CreateLogger("test");
                logger.LogWarning("first");
                logger.LogWarning("second");
            }
            var appendsPrevious = strategy == FileLogOpenStrategy.Append && previous == "nonempty";
            Assert.Equal(appendsPrevious ? ["previous", "first", "second"] : new[] { "first", "second" },
                File.ReadAllLines(file));
            var archivesPrevious = strategy == FileLogOpenStrategy.Rotate && previous == "nonempty" &&
                rotation == FileLogRotation.Numbered && archives > 0;
            if (archivesPrevious) Assert.Equal("previous\n", File.ReadAllText(file + ".1"));
            else Assert.False(File.Exists(file + ".1"));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>KeepAll preserves every rotated file across startup and size-based rotations.</summary>
    [Fact]
    public void KeepAllRetainsEveryArchive()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-file-log-").FullName;
        try
        {
            var file = Path.Combine(directory, "app.log");
            File.WriteAllText(file, "previous\n");
            var options = new FileLogOptions
            {
                Format = FileLogFormat.Text,
                OpenStrategy = FileLogOpenStrategy.Rotate,
                Rotation = FileLogRotation.KeepAll,
                Archives = 0,
                MaxBytes = 4096,
                TextFormatter = entry => entry.Message
            };
            using (var provider = new FileLogProvider(file, options))
            {
                var logger = provider.CreateLogger("test");
                logger.LogWarning("{Text}", new string('a', 2500));
                logger.LogWarning("{Text}", new string('b', 2500));
                logger.LogWarning("end");
            }
            var archives = Directory.EnumerateFiles(directory)
                .Where(path => path.StartsWith(file + ".", StringComparison.Ordinal) && path != file + ".lock")
                .Select(File.ReadAllText);
            Assert.Equal(new[] { new string('a', 2500) + "\n", "previous\n" }, archives.Order(StringComparer.Ordinal));
            Assert.Equal(new[] { new string('b', 2500), "end" }, File.ReadAllLines(file));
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
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.AddConfiguredLogFile("app.log",
            new() { OpenStrategy = (FileLogOpenStrategy)99 }));
        Assert.Throws<ArgumentException>(() => builder.AddConfiguredLogFile("app.log", new() { TextFormatter = _ => "x" }));
    }
}
