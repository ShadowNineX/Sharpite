using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the platform-independent URL and activation policy.</summary>
public sealed class MobileDeepLinkTests
{
    /// <summary>A web grant covers only the configured origin and path scope.</summary>
    [Theory]
    [InlineData("https://links.example/open", true)]
    [InlineData("https://links.example/open/item?source=test#details", true)]
    [InlineData("https://LINKS.example:443/open/item", true)]
    [InlineData("https://links.example/open-ended", false)]
    [InlineData("https://links.example/Open", false)]
    [InlineData("https://links.example/open%2fitem", false)]
    [InlineData("https://links.example:8443/open", false)]
    [InlineData("https://other.example/open", false)]
    [InlineData("http://links.example/open", false)]
    [InlineData("https://links.example/other", false)]
    [InlineData("https://links.example/exact", true)]
    [InlineData("https://links.example/exact/child", false)]
    public void WebRoutesMatchOnlyTheirConfiguredScope(string url, bool accepted)
    {
        var links = new MobileDeepLinks(new MobileDeepLinkOptions()
            .AllowWebLink("https://links.example/open", includeDescendants: true)
            .AllowWebLink("https://links.example/exact"));
        Assert.Equal(accepted, links.Accept(url) is not null);
    }

    /// <summary>Caller input only changes the snapshot when an allowed absolute URL arrives.</summary>
    [Fact]
    public void StateKeepsLatestLinkAndSequenceAcrossRecreation()
    {
        var options = new MobileDeepLinkOptions().AllowScheme("sharpite-demo");
        var links = new MobileDeepLinks(options);
        Assert.Null(links.GetCurrent());
        var first = links.Accept("sharpite-demo://open/first?label=Two%20Words#details");
        Assert.Equal(new MobileDeepLinkOpened("sharpite-demo://open/first?label=Two%20Words#details", 1), first);
        Assert.Null(links.Accept("unregistered://open/ignored"));
        Assert.Null(links.Accept("open/relative"));
        Assert.Equal(first, links.GetCurrent());
        var second = links.Accept("sharpite-demo://open/next");
        Assert.Equal(new MobileDeepLinkOpened("sharpite-demo://open/next", 2), second);

        var recreated = new MobileDeepLinks(options);
        var delivered = new List<MobileDeepLinkOpened>();
        recreated.Opened += delivered.Add;
        recreated.Restore(second!.Url, second.Sequence);
        Assert.Equal(second, recreated.GetCurrent());
        Assert.Empty(delivered);
        var next = recreated.Accept("sharpite-demo://open/again");
        Assert.NotNull(next);
        recreated.Notify(next);
        Assert.Equal(new MobileDeepLinkOpened("sharpite-demo://open/again", 3), Assert.Single(delivered));
    }

    /// <summary>A saved URL is rechecked against the current configuration before it can be returned.</summary>
    [Fact]
    public void RestoreRechecksScope()
    {
        var options = new MobileDeepLinkOptions().AllowScheme("current-demo");
        var links = new MobileDeepLinks(options);
        options.AllowScheme("previous-demo");
        links.Restore("previous-demo://open/item", 3);
        Assert.Null(links.GetCurrent());
        Assert.Equal(1, links.Accept("current-demo://open/item")?.Sequence);
    }
}
