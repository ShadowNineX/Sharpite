using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises clipboard format encoding and permissions without opening the system clipboard.</summary>
public sealed class ClipboardTests
{
    /// <summary>New clipboard formats have independent grants restricted to local windows.</summary>
    [Fact]
    public async Task ClipboardFormatGrantsAreIndependent()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        await Check(new WindowOptions("html").AllowClipboardHtml(), html: true, sensitive: false, plain: false);
        await Check(new WindowOptions("sensitive").AllowSensitiveClipboardText(), html: false, sensitive: true, plain: false);
        await Check(new WindowOptions("plain").AllowDesktop(DesktopAccess.ClipboardWrite), html: false, sensitive: false, plain: true);
        await Check(new WindowOptions("remote").AllowClipboardHtml().AllowSensitiveClipboardText()
            .Navigate("https://example.org"), html: false, sensitive: false, plain: false);

        async Task Check(WindowOptions options, bool html, bool sensitive, bool plain)
        {
            var window = new Window(app, 1, options, null, null);
            var document = new Document(app.Services, app.Exports, null, "doc", _ => { }, _ => { }, owner: window);
            Assert.Equal(html, window.ResolveDesktop("desktop:clipboard.writeHtml", document) is not null);
            Assert.Equal(sensitive, window.ResolveDesktop("desktop:clipboard.writeSensitiveText", document) is not null);
            Assert.Equal(plain, window.ResolveDesktop("desktop:clipboard.writeText", document) is not null);
            Assert.Equal(plain, window.ResolveDesktop("desktop:clipboard.clear", document) is not null);
            Assert.Null(window.ResolveDesktop("desktop:clipboard.readText", document));
            await document.EndAsync();
        }
    }

    /// <summary>Windows rich paste consumers receive offsets in UTF-8 bytes for multilingual content.</summary>
    [Theory]
    [InlineData("<strong>Δ🌱</strong>")]
    [InlineData("")]
    public void HtmlClipboardOffsetsCountUtf8Bytes(string fragment)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(5, 1, 2600)) return;
        var buffer = WindowsClipboard.EncodeHtml(fragment);
        var lines = Encoding.UTF8.GetString(buffer).Split("\r\n");
        var startHtml = Offset("StartHTML", 1);
        var endHtml = Offset("EndHTML", 2);
        var startFragment = Offset("StartFragment", 3);
        var endFragment = Offset("EndFragment", 4);
        Assert.Equal(buffer.Length - 1, endHtml);
        Assert.Equal(0, buffer[endHtml]);
        Assert.Equal(fragment, Encoding.UTF8.GetString(buffer[startFragment..endFragment]));
        Assert.Equal($"<html><body><!--StartFragment-->{fragment}<!--EndFragment--></body></html>",
            Encoding.UTF8.GetString(buffer[startHtml..endHtml]));

        int Offset(string name, int index)
        {
            Assert.StartsWith(name + ":", lines[index]);
            return int.Parse(lines[index].AsSpan(name.Length + 1), System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
