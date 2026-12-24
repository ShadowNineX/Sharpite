using System.Text;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises clipboard format encoding and permissions without opening the system clipboard.</summary>
public sealed class ClipboardTests
{
    /// <summary>A transient busy clipboard is retried until the exclusive handle is acquired.</summary>
    [Fact]
    public void ClipboardOpenRecoversFromTransientContention()
    {
        int attempts = 0, waits = 0;
        Assert.Null(ClipboardOpenRetry.TryOpen(() => ++attempts switch
        {
            1 => 5, 2 => 170, _ => null
        }, () => waits++));
        Assert.Equal(3, attempts);
        Assert.Equal(2, waits);
    }

    /// <summary>A permanently unavailable clipboard does not hang the UI or retry invalid handles.</summary>
    [Theory]
    [InlineData(5, 11)]
    [InlineData(170, 11)]
    [InlineData(1400, 1)]
    [InlineData(0, 1)]
    public void ClipboardOpenHasBoundedRetries(int error, int expectedAttempts)
    {
        int attempts = 0, waits = 0;
        Assert.Equal(error, ClipboardOpenRetry.TryOpen(() => { attempts++; return error; }, () => waits++));
        Assert.Equal(expectedAttempts, attempts);
        Assert.Equal(expectedAttempts - 1, waits);
    }

    /// <summary>Image permissions are independent of text and apply only to local pages with a bridge.</summary>
    [Fact]
    public async Task ImageClipboardRequiresItsOwnGrants()
    {
        await using var app = SharpiteApp.CreateBuilder().Build();
        await Check(new WindowOptions("text").AllowDesktop(DesktopAccess.ClipboardRead | DesktopAccess.ClipboardWrite), false, false);
        await Check(new WindowOptions("read").AllowClipboardImageRead(), true, false);
        await Check(new WindowOptions("write").AllowClipboardImageWrite(), false, true);
        await Check(new WindowOptions("remote").AllowClipboardImageRead().AllowClipboardImageWrite()
            .Navigate("https://example.org"), false, false);

        async Task Check(WindowOptions options, bool read, bool write)
        {
            var window = new Window(app, 1, options, null, null);
            var document = new Document(app.Services, app.Exports, null, "doc", _ => { }, _ => { }, owner: window);
            try
            {
                Assert.Equal(read, window.ResolveDesktop("desktop:clipboard.readImage", document)?.InvokeStream is not null);
                Assert.Equal(write, window.ResolveDesktop("desktop:clipboard.beginImageWrite", document) is not null);
                Assert.Equal(write, window.ResolveDesktop("desktop:clipboard.writeImageChunk", document)?.InvokeInput is not null);
                Assert.Equal(write, window.ResolveDesktop("desktop:clipboard.abortImageWrite", document) is not null);
            }
            finally { await document.EndAsync(); }
        }
    }

    /// <summary>A clipboard image snapshots the pixels and rejects mismatched or overflowing dimensions.</summary>
    [Fact]
    public void ImagesValidateDimensionsAndSnapshotPixels()
    {
        byte[] source = [51, 82, 144, 233];
        var image = new ClipboardImage(1, 1, source);
        source[0] = 0;
        Assert.Equal(51, image.Rgba.Span[0]);
        Assert.Throws<ArgumentException>(() => new ClipboardImage(1, 2, source));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipboardImage(int.MaxValue, int.MaxValue, source));
        Assert.Equal(33_177_600, ClipboardImage.ByteCount(3840, 2160));
    }

    /// <summary>Staged writes assemble strictly ordered pixels and complete only once.</summary>
    [Fact]
    public void ClipboardImageUploadsRequireExactOrderedChunks()
    {
        using var upload = new ClipboardImageUpload(2, 1, TimeProvider.System);
        Assert.Throws<ArgumentException>(() => upload.Append(4, [1, 2, 3, 4]));
        Assert.Null(upload.Append(0, [1, 2, 3, 4]));
        Assert.Throws<ArgumentException>(() => upload.Append(4, [5, 6, 7, 8, 9]));
        var image = Assert.IsType<ClipboardImage>(upload.Append(4, [5, 6, 7, 8]));
        Assert.Equal(2, image.Width);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, image.Rgba.ToArray());
        Assert.False(upload.Active);
        Assert.Throws<ArgumentException>(() => upload.Append(0, [1]));
    }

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
