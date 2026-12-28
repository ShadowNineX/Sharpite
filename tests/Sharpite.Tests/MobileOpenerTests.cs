using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the shared URL handoff policy without launching system applications.</summary>
public sealed class MobileOpenerTests
{
    /// <summary>A scope matches only its origin, normalized path and presentation, with exclusions taking precedence.</summary>
    [Theory]
    [InlineData("https://LINKS.example:443/help/article?lang=en#details", MobileUrlPresentation.External, true)]
    [InlineData("https://links.example/help", MobileUrlPresentation.External, true)]
    [InlineData("https://links.example/help/account", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example/help/account/detail", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example/help/account/detail", MobileUrlPresentation.InAppBrowser, true)]
    [InlineData("https://links.example/help/account/detail/more", MobileUrlPresentation.InAppBrowser, false)]
    [InlineData("https://links.example/helper", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example/Help", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example:8443/help", MobileUrlPresentation.External, false)]
    [InlineData("http://links.example/help", MobileUrlPresentation.External, false)]
    [InlineData("https://other.example/help", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example/help%2farticle", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example/help/%252farticle", MobileUrlPresentation.External, false)]
    [InlineData("https://links.example/help/../elsewhere", MobileUrlPresentation.External, false)]
    [InlineData("https://user@links.example/help", MobileUrlPresentation.External, false)]
    public async Task WebHandoffRequiresMatchingDestinationAndPresentation(string url, MobileUrlPresentation mode, bool allowed)
    {
        var probe = new Probe(new MobileOpenerOptions()
            .DenyWebLink("https://links.example/help/account", includeDescendants: true)
            .AllowWebLink("https://links.example/help", includeDescendants: true)
            .AllowWebLink("https://links.example/help/account/detail", presentation: MobileUrlPresentation.InAppBrowser));
        IMobileOpener opener = probe;
        var cancellation = TestContext.Current.CancellationToken;
        if (allowed)
        {
            await opener.OpenUrlAsync(url, mode, cancellation);
            Assert.Equal(new Uri(url), probe.Address);
            Assert.Equal(mode, probe.Presentation);
        }
        else await Assert.ThrowsAsync<MobileOpenerDeniedException>(() => opener.OpenUrlAsync(url, mode, cancellation));
        Assert.Equal(allowed ? 1 : 0, probe.Calls);
    }

    /// <summary>Non-web grants authorize only external handoffs and can be limited to a single URI.</summary>
    [Theory]
    [InlineData("sharpite-demo://open/item", MobileUrlPresentation.External, true)]
    [InlineData("mailto:support@example.com", MobileUrlPresentation.External, true)]
    [InlineData("mailto:other@example.com", MobileUrlPresentation.External, false)]
    [InlineData("mailto:support@example.com?subject=Help", MobileUrlPresentation.External, false)]
    [InlineData("sharpite-demo://open/item", MobileUrlPresentation.InAppBrowser, false)]
    [InlineData("sharpite-demo://user@open/item", MobileUrlPresentation.External, false)]
    [InlineData("file:///somewhere", MobileUrlPresentation.External, false)]
    [InlineData("content://files/item", MobileUrlPresentation.External, false)]
    [InlineData("open/item", MobileUrlPresentation.External, false)]
    public async Task NonWebGrantsAreExternalAndExplicit(string url, MobileUrlPresentation mode, bool allowed)
    {
        var probe = new Probe(new MobileOpenerOptions().AllowScheme("sharpite-demo").AllowUri("mailto:support@example.com"));
        IMobileOpener opener = probe;
        var cancellation = TestContext.Current.CancellationToken;
        if (allowed) await opener.OpenUrlAsync(url, mode, cancellation);
        else await Assert.ThrowsAsync<MobileOpenerDeniedException>(() => opener.OpenUrlAsync(url, mode, cancellation));
        Assert.Equal(allowed ? 1 : 0, probe.Calls);
    }

    /// <summary>Disallowed schemes and ambiguous web paths fail when the host configures the grants.</summary>
    [Fact]
    public void InvalidRulesCannotBeRegistered()
    {
        var options = new MobileOpenerOptions();
        Assert.Throws<ArgumentException>(() => options.AllowScheme("https"));
        Assert.Throws<ArgumentException>(() => options.AllowScheme("intent"));
        Assert.Throws<ArgumentException>(() => options.AllowUri("file:///somewhere"));
        Assert.Throws<ArgumentException>(() => options.AllowWebLink("https://links.example/help?"));
        Assert.Throws<ArgumentException>(() => options.AllowWebLink("https://links.example/help%2farticle"));
    }

    /// <summary>Scope changes after construction and pre-canceled calls cannot trigger native handoff.</summary>
    [Fact]
    public async Task HandoffUsesTheRegisteredSnapshotAndHonorsCancellation()
    {
        var options = new MobileOpenerOptions().AllowWebLink("https://links.example/help");
        var probe = new Probe(options);
        IMobileOpener opener = probe;
        options.AllowScheme("another-app");
        await Assert.ThrowsAsync<MobileOpenerDeniedException>(() => opener.OpenUrlAsync("another-app:request",
            cancellationToken: TestContext.Current.CancellationToken));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opener.OpenUrlAsync("https://links.example/help",
            cancellationToken: new CancellationToken(canceled: true)));
        Assert.Equal(0, probe.Calls);
    }

    private sealed class Probe(MobileOpenerOptions options) : MobileOpener(options)
    {
        internal Uri? Address { get; private set; }
        internal MobileUrlPresentation Presentation { get; private set; }
        internal int Calls { get; private set; }

        protected override Task OpenCoreAsync(Uri uri, MobileUrlPresentation presentation, CancellationToken cancellationToken)
        {
            Calls++;
            Address = uri;
            Presentation = presentation;
            return Task.CompletedTask;
        }
    }
}
