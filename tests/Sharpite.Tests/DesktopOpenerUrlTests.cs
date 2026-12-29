using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks that external URL handoff stays within the configured desktop opener scope.</summary>
public sealed class DesktopOpenerUrlTests
{
    /// <summary>A matching descendant rule preserves the exact destination and a denial takes precedence.</summary>
    [Theory]
    [InlineData("https", 443)]
    [InlineData("sharpite-test", 8177)]
    public void AllowsOnlyTheConfiguredAuthorityAndPath(string scheme, int port)
    {
        var origin = $"{scheme}://fixture.example:{port}";
        var options = new WindowOptions("open").AllowOpenerUrl(origin + "/manual", includeDescendants: true)
            .DenyOpenerUrl(origin + "/manual/private", includeDescendants: true);
        var rules = options.OpenerUrlRules.ToArray();
        var allowed = origin + "/manual/page%20two?value=keep#anchor";
        Assert.Equal(new Uri(allowed).AbsoluteUri, DesktopOpenerUrl.Authorize(allowed, rules).AbsoluteUri);
        foreach (var target in new[]
        {
            origin + "/manual/private/notes?changed=1", origin + "/manual-sibling",
            origin + "/manual/../outside", $"{scheme}://other.example{port}/manual/page",
            $"{scheme}://fixture.example:9000/manual/page"
        }) Assert.Throws<OpenerAccessException>(() => DesktopOpenerUrl.Authorize(target, rules));
    }

    /// <summary>Exact opaque URIs include the complete destination and have no descendant form.</summary>
    [Fact]
    public void ExactUriIncludesItsQueryAndFragment()
    {
        const string mail = "mailto:team@example.com?subject=Status%20update";
        const string custom = "sharpite-test://fixture.example/one?x=3#tab";
        var options = new WindowOptions("open").AllowOpenerUrl(mail).AllowOpenerUrl(custom);
        var rules = options.OpenerUrlRules.ToArray();
        Assert.Equal(mail, DesktopOpenerUrl.Authorize(mail, rules).AbsoluteUri);
        Assert.Equal(custom, DesktopOpenerUrl.Authorize(custom, rules).AbsoluteUri);
        Assert.Throws<OpenerAccessException>(() => DesktopOpenerUrl.Authorize(custom.Replace("#tab", "#other"), rules));
        Assert.Throws<OpenerAccessException>(() => DesktopOpenerUrl.Authorize("mailto:other@example.com?subject=Status%20update", rules));
        Assert.Throws<ArgumentException>(() => options.AllowOpenerUrl(mail, includeDescendants: true));
        Assert.Throws<ArgumentException>(() => options.AllowOpenerUrl(custom, includeDescendants: true));
        Assert.Empty(options.OpenerRules);
        Assert.Empty(new WindowOptions("ordinary").OpenerUrlRules);
    }

    /// <summary>File, script and ambiguous-hierarchy input are excluded by validation.</summary>
    [Theory]
    [InlineData("file:///tmp/fixture.txt")]
    [InlineData("javascript:example()")]
    [InlineData("data:text/plain,example")]
    [InlineData("sharpite://localhost/file")]
    [InlineData("https://user:password@fixture.example/manual")]
    [InlineData("https://fixture.example/manual/a%2fb")]
    [InlineData("fixture-test://fixture.example/manual//other")]
    [InlineData("relative/path")]
    public void RefusesInvalidOrInternalTargets(string url) =>
        Assert.Throws<ArgumentException>(() => new WindowOptions("open").AllowOpenerUrl(url));
}
