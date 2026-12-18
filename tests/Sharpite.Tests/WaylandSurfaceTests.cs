using Xunit;

namespace Sharpite.Tests;

/// <summary>Validates Chromium frame rectangles before passing a buffer to GTK.</summary>
public sealed class WaylandSurfaceTests
{
    /// <summary>A delayed writer retains the latest pointer position on each side of a click.</summary>
    [Fact]
    public async Task PointerBurstsPreserveInputOrder()
    {
        var commands = new ChromiumCommands();
        for (int i = 0; i < 10_000; i++)
            Assert.True(commands.TryWrite(new(BrowserCommand.Input, 1, 0, $"1 {i} 0 0 0 0", [])));
        Assert.True(commands.TryWrite(new(BrowserCommand.Input, 1, 0, "2 4 5 0 0 1", [])));
        Assert.True(commands.TryWrite(new(BrowserCommand.Input, 1, 0, "1 5 6 16 0 0", [])));
        Assert.True(commands.TryWrite(new(BrowserCommand.Input, 2, 0, "1 7 8 0 0 0", [])));
        commands.Complete();
        var sent = new List<string>();
        await foreach (var packet in commands.ReadAllAsync()) sent.Add(packet.Text);
        Assert.Equal(["1 9999 0 0 0 0", "2 4 5 0 0 1", "1 5 6 16 0 0", "1 7 8 0 0 0"], sent);
    }

    /// <summary>Input saturation still leaves capacity for control commands.</summary>
    [Fact]
    public async Task InputCannotStarveReleaseVisibilityOrClose()
    {
        var commands = new ChromiumCommands();
        Assert.True(commands.TryWrite(new(BrowserCommand.Input, 1, 0, "2 4 5 0 0 1", [])));
        for (int i = 0; i < 500; i++)
            commands.TryWrite(new(BrowserCommand.Input, 1, 0, "4 5 6 0 0 120", []));
        foreach (var text in new[] { "3 4 5 16 0 1", "8 0 0 0 1 0", "9 0 0 0 1 0", "10 你好" })
            Assert.True(commands.TryWrite(new(BrowserCommand.Input, 1, 0, text, [])));
        Assert.True(commands.TryWrite(new(BrowserCommand.Close, 1, 0, "", [])));
        commands.Complete();
        var sent = new List<string>();
        await foreach (var packet in commands.ReadAllAsync())
            if (!packet.Text.StartsWith("4 ", StringComparison.Ordinal))
                sent.Add(packet.Command == BrowserCommand.Close ? "close" : packet.Text);
        Assert.Equal(["2 4 5 0 0 1", "3 4 5 16 0 1", "8 0 0 0 1 0", "9 0 0 0 1 0", "10 你好", "close"], sent);
    }

    /// <summary>A tightly packed partial frame can reach both image edges.</summary>
    [Fact]
    public void AcceptsEdgeTile()
    {
        Assert.Equal(new WaylandSurface(320, 200, 300, 180, 20, 20),
            WaylandSurface.Parse(320, "200 300 180 20 20", 1600));
        Assert.Equal(new WaylandSurface(8192, 8192, 0, 0, 8192, 2048),
            WaylandSurface.Parse(8192, "8192 0 0 8192 2048", BrowserPacket.MaxAsset));
    }

    /// <summary>Invalid input must never cross the native boundary.</summary>
    [Theory]
    [InlineData(2, "2 0 0 2", 16)]
    [InlineData(2, "2 0 0 2 2 0", 16)]
    [InlineData(2, "2  0 2 2", 16)]
    [InlineData(2, "2 -1 0 2 2", 16)]
    [InlineData(2, "2 0 1 2 2", 16)]
    [InlineData(2, "2 2147483647 0 2 2", 16)]
    [InlineData(2, "2 0 0 2147483648 2", 16)]
    [InlineData(2, "2 0 0 0 2", 0)]
    [InlineData(2, "2 0 0 2 2", 15)]
    [InlineData(2, "2 0 0 2 2", 17)]
    [InlineData(8192, "8192 0 0 8192 4096", 134217728)]
    [InlineData(8193, "8192 0 0 1 1", 4)]
    [InlineData(int.MaxValue, "2147483647 0 0 1 1", 4)]
    public void RejectsMalformedTiles(int width, string header, int size) =>
        Assert.Throws<InvalidDataException>(() => WaylandSurface.Parse(width, header, size));

    /// <summary>Only CSS cursor names can reach GDK.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("bad/path")]
    [InlineData("text\0hidden")]
    public void RejectsInvalidCursor(string cursor) =>
        Assert.Throws<InvalidDataException>(() => WaylandSurface.Receive(new(BrowserCommand.Cursor, 1, 0, cursor, [])));
}
