using System.Text.Json;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks bounded delivery, independent log permissions and rotation.</summary>
public sealed class DesktopLoggingTests
{
    /// <summary>A busy subscriber receives recent logs in order and can cancel a queued delivery.</summary>
    [Fact]
    public void LiveLogDeliveryIsBoundedAndDetachable()
    {
        using var provider = new WebViewLogProvider(LogLevel.Information);
        var logger = provider.CreateLogger("Test.Service");
        var actions = new List<Action>();
        var received = new List<DesktopLogEntry>();
        using var subscription = provider.Subscribe(actions.Add, received.Add);
        logger.LogDebug("ignored");
        for (int i = 0; i < 80; i++) logger.LogInformation("Entry {Counter}", i);
        Assert.Single(actions)();
        Assert.Equal(64, received.Count);
        Assert.Equal("Entry 16", received[0].Message);
        Assert.Equal("79", received[^1].Fields["Counter"]);
        Assert.Equal("Test.Service", received[^1].Category);

        actions.Clear();
        logger.LogWarning("queued");
        subscription!.Dispose();
        Assert.Single(actions)();
        Assert.Equal(64, received.Count);
    }

    /// <summary>The file writer flushes complete records within the configured archive and size limits.</summary>
    [Fact]
    public void FileDestinationRotatesAndFlushes()
    {
        var directory = Directory.CreateTempSubdirectory("sharpite-logs-").FullName;
        try
        {
            var file = Path.Combine(directory, "app.jsonl");
            using (var provider = new FileLogProvider(file, LogLevel.Warning, maxBytes: 4096, archives: 2))
            {
                var logger = provider.CreateLogger("Test.Service");
                logger.LogInformation("filtered");
                var message = new string('x', 640);
                for (int i = 0; i < 24; i++) logger.LogWarning("Entry {Counter} {Text}", i, message);
            }
            var paths = Directory.GetFiles(directory, "app.jsonl*").Where(path => !path.EndsWith(".lock", StringComparison.Ordinal)).ToArray();
            Assert.Equal(3, paths.Length);
            Assert.All(paths, path =>
            {
                Assert.InRange(new FileInfo(path).Length, 1, 4096);
                foreach (var line in File.ReadLines(path))
                {
                    using var log = JsonDocument.Parse(line);
                    Assert.Equal("warn", log.RootElement.GetProperty("level").GetString());
                    Assert.Equal("Test.Service", log.RootElement.GetProperty("category").GetString());
                }
            });
            using var final = JsonDocument.Parse(File.ReadLines(file).Last());
            Assert.Equal("23", final.RootElement.GetProperty("fields").GetProperty("Counter").GetString());

            using (var restarted = new FileLogProvider(file, LogLevel.Warning, maxBytes: 4096, archives: 2))
                restarted.CreateLogger("Test.Service").LogWarning("App restarted");
            using var appended = JsonDocument.Parse(File.ReadLines(file).Last());
            Assert.Equal("App restarted", appended.RootElement.GetProperty("message").GetString());
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    /// <summary>A read-only window can subscribe but cannot write log entries.</summary>
    [Fact]
    public async Task LogReadDoesNotGrantWrite()
    {
        await using var app = SharpiteApp.CreateBuilder().ForwardLogsToWebViews().Build();
        var window = new Window(app, 1, new WindowOptions("test").AllowDesktop(DesktopAccess.LogRead), null, null);
        var document = new Document(app.Services, app.Exports, null, "viewer", _ => { }, _ => { }, owner: window);
        try
        {
            document.Receive(new("subscribe", DesktopMethod.LogEntry));
            Assert.True(document.Observes(DesktopMethod.LogEntry));
            Assert.Null(window.ResolveDesktop("desktop:log.info", document));
        }
        finally { await document.EndAsync(); }
    }
}
