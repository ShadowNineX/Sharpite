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
        if (!OperatingSystem.IsLinux()) throw new PlatformNotSupportedException("This probe requires Linux and Wayland.");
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
        var step = "the page and painted input field";
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var interaction = Task.Run(() => Interact(browser, scale, ready, value => Volatile.Write(ref step, value)), cancellation);
            // Propagate browser failures even if the page never became ready.
            await Task.WhenAny(ready.Task, interaction).WaitAsync(TimeSpan.FromSeconds(30), cancellation);
            await interaction.WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            Volatile.Write(ref step, "browser shutdown");
            await browser.WaitForExitAsync(cancellation).WaitAsync(TimeSpan.FromSeconds(15), cancellation);
            Assert.Equal(0, browser.ExitCode);
        }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"Wayland {scale}× timed out waiting for {Volatile.Read(ref step)}.", error);
        }
        finally
        {
            if (!browser.HasExited) browser.Kill(entireProcessTree: true);
        }
    }

    /// <summary>A correctly sized blank frame can arrive before Chromium paints the actual click target.</summary>
    [Fact]
    public void WaitsForTheFieldAtTheScaledClickPosition()
    {
        var pixels = new byte[16];
        var tile = new BrowserPacket(BrowserCommand.Paint, 1, 640, "360 239 139 2 2", pixels);
        Assert.False(FieldPainted(tile, 2));
        pixels[12] = pixels[14] = pixels[15] = 255;
        Assert.True(FieldPainted(tile, 2));
        Assert.False(FieldPainted(tile with { Text = "360 240 140 2 2" }, 2));
        Assert.False(FieldPainted(tile with { Text = "360 0 0 2 2" }, 2));
        Assert.False(FieldPainted(tile, 1));
    }

    private static bool FieldPainted(BrowserPacket packet, int scale)
    {
        if (packet.Number != 320 * scale) return false;
        // Paint packets contain tightly packed BGRA tiles in physical pixels.
        var tile = Array.ConvertAll(packet.Text.Split(' '), int.Parse);
        Assert.Equal(5, tile.Length);
        int x = 120 * scale - tile[1], y = 70 * scale - tile[2];
        if (tile[0] != 180 * scale || x < 0 || y < 0 || x >= tile[3] || y >= tile[4]) return false;
        int offset = (y * tile[3] + x) * 4;
        return packet.Data.AsSpan(offset, 4).SequenceEqual((ReadOnlySpan<byte>)[255, 0, 255, 255]);
    }

    private static void Interact(Process browser, int scale, TaskCompletionSource pageReady, Action<string> waitingFor)
    {
        using var writer = new BinaryWriter(browser.StandardInput.BaseStream);
        using var reader = new BinaryReader(browser.StandardOutput.BaseStream);
        void Send(BrowserCommand command, string text, int number = 0, string data = "") =>
            new BrowserPacket(command, 1, number, text, Encoding.UTF8.GetBytes(data)).Write(writer);

        const string url = "https://sharpite.localhost/";
        const string page = """
            <!doctype html><meta charset="utf-8">
            <input style="position:fixed;left:96px;top:56px;width:80px;height:32px;background:#ff00ff"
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
                    painted = painted || FieldPainted(packet, scale);
                    break;
                case BrowserCommand.Message when packet.Text == "focused":
                    Assert.True(clicked);
                    Assert.False(focused);
                    focused = true;
                    waitingFor("the Unicode input event");
                    Send(BrowserCommand.Input, "10 Å界");
                    break;
                case BrowserCommand.Message:
                    Assert.True(focused);
                    Assert.Equal("typed", packet.Text);
                    typed = true;
                    waitingFor("the window close acknowledgement");
                    Send(BrowserCommand.Close, "");
                    break;
                case BrowserCommand.Close:
                    Assert.True(typed);
                    return;
                case BrowserCommand.Fatal or BrowserCommand.Lost or BrowserCommand.Failed or BrowserCommand.Provisional:
                    throw new InvalidOperationException(packet.Text);
            }
            if (!ready || !painted || clicked) continue;
            waitingFor("the click to focus the field");
            pageReady.SetResult();
            clicked = true;
            Send(BrowserCommand.Input, "8 0 0 0 1 0");
            Send(BrowserCommand.Input, "2 120 70 0 0 1");
            Send(BrowserCommand.Input, "3 120 70 16 0 1");
        }
    }
}
