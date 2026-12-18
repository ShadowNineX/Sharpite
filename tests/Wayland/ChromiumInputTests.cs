using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the actual sandboxed Wayland helper with no X server.</summary>
public sealed class ChromiumInputTests
{
    /// <summary>A click in logical coordinates must focus the field and deliver the complete IM commit.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ClickAndCommitReachPage(int scale)
    {
        Assert.Null(Environment.GetEnvironmentVariable("DISPLAY"));
        string path = Environment.GetEnvironmentVariable("SHARPITE_TEST_BROWSER")
            ?? throw new InvalidOperationException("Run eng/test-wayland.sh after publishing the Chromium demo.");
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            KillOnParentExit = true,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        start.Environment["SHARPITE_CEF_WAYLAND"] = "1";
        start.Environment["SHARPITE_CEF_CACHE"] = Directory.CreateTempSubdirectory("sharpite-input-").FullName;
        using var browser = Process.Start(start)!;
        var cancellation = TestContext.Current.CancellationToken;
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var interaction = Task.Run(() => Interact(browser, scale, ready), cancellation);
            // Propagate browser failures even if the page never became ready.
            await Task.WhenAny(ready.Task, interaction).WaitAsync(TimeSpan.FromSeconds(30), cancellation);
            await interaction.WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            await browser.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            Assert.Equal(0, browser.ExitCode);
        }
        finally
        {
            if (!browser.HasExited) browser.Kill(entireProcessTree: true);
        }
    }

    private static void Interact(Process browser, int scale, TaskCompletionSource pageReady)
    {
        using var writer = new BinaryWriter(browser.StandardInput.BaseStream);
        using var reader = new BinaryReader(browser.StandardOutput.BaseStream);
        void Send(BrowserCommand command, string text, int number = 0, string data = "") =>
            new BrowserPacket(command, 1, number, text, Encoding.UTF8.GetBytes(data)).Write(writer);

        const string url = "https://sharpite.localhost/";
        const string page = """
            <!doctype html><meta charset="utf-8">
            <input style="position:fixed;left:96px;top:56px;width:80px;height:32px"
                   onfocus="__sharpitePost('focused')"
                   oninput="if (this.value === 'Å界') __sharpitePost('typed')">
            """;
        Send(BrowserCommand.Open, JsonSerializer.Serialize(new
        {
            parent = "1", width = 320, height = 180, scale, url, profile = "", remote = false, origins = new[] { url }
        }));
        bool ready = false, painted = false, clicked = false, focused = false, typed = false;
        while (true)
        {
            var packet = BrowserPacket.Read(reader);
            switch (packet.Command)
            {
                case BrowserCommand.Asset:
                    bool root = packet.Text == url;
                    Send(BrowserCommand.Asset, root ? "text/html" : "", packet.Number, root ? page : "");
                    break;
                case BrowserCommand.Ready:
                    ready = packet.Text == url;
                    break;
                case BrowserCommand.Paint:
                    painted |= packet.Number == 320 * scale;
                    break;
                case BrowserCommand.Message when packet.Text == "focused":
                    Assert.True(clicked);
                    Assert.False(focused);
                    focused = true;
                    Send(BrowserCommand.Input, "10 Å界");
                    break;
                case BrowserCommand.Message:
                    Assert.True(focused);
                    Assert.Equal("typed", packet.Text);
                    typed = true;
                    Send(BrowserCommand.Close, "");
                    break;
                case BrowserCommand.Close:
                    Assert.True(typed);
                    return;
                case BrowserCommand.Fatal or BrowserCommand.Lost or BrowserCommand.Failed or BrowserCommand.Provisional:
                    throw new InvalidOperationException(packet.Text);
            }
            if (!ready || !painted || clicked) continue;
            pageReady.SetResult();
            clicked = true;
            Send(BrowserCommand.Input, "8 0 0 0 1 0");
            Send(BrowserCommand.Input, "2 120 70 0 0 1");
            Send(BrowserCommand.Input, "3 120 70 16 0 1");
        }
    }
}
