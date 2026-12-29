using Xunit;

namespace Sharpite.Tests;

/// <summary>Exercises the named opener's registration and window grants without launching applications.</summary>
public sealed class NamedDesktopOpenerTests
{
    internal static string ApplicationPath => Path.Combine(Path.GetTempPath(), "sharpite-named-opener-missing-" +
        Guid.NewGuid().ToString("N") + (OperatingSystem.IsWindows() ? ".exe" : OperatingSystem.IsMacOS() ? ".app" : ".desktop"));

    /// <summary>Registrations bind a case-sensitive name to a local application and are fixed at build time.</summary>
    [Fact]
    public async Task RegistrationValidatesLocalApplicationAndIsSnapshottedByName()
    {
        var builder = SharpiteApp.CreateBuilder();
        var application = ApplicationPath;
        Assert.Throws<ArgumentException>(() => builder.RegisterOpener("invalid/name", application));
        Assert.Throws<ArgumentException>(() => builder.RegisterOpener("viewer", Path.GetFileName(application)));
        Assert.Throws<ArgumentException>(() => builder.RegisterOpener("viewer", Path.ChangeExtension(application, ".txt")));
        builder.RegisterOpener("viewer", application);
        Assert.Throws<ArgumentException>(() => builder.RegisterOpener("viewer", ApplicationPath));
        await using var app = builder.Build();
        builder.RegisterOpener("Viewer", ApplicationPath);
        var (name, registered) = Assert.Single(app.OpenerHandlers);
        Assert.Equal("viewer", name);
        Assert.Equal(DesktopOpener.ConfiguredPath(DesktopOpener.Normalize(application)), registered.ApplicationPath);
        Assert.False(app.OpenerHandlers.ContainsKey("Viewer"));
        Assert.False(registered.IsAvailable());
        Assert.Throws<ArgumentException>(() => { _ = app.OpenExternalUriWithAsync("https://example.invalid/", "Viewer"); });
    }

    /// <summary>Named path grants respect handler names, descendants and independent exclusions.</summary>
    [Fact]
    public void PathRulesKeepHandlersAndDefaultGrantsSeparate()
    {
        var root = Path.Combine(Path.GetTempPath(), "sharpite-named-opener-missing-" + Guid.NewGuid().ToString("N"));
        var child = Path.Combine(root, "docs");
        var target = Path.Combine(child, "shared.txt");
        var options = new WindowOptions("test").AllowOpenerPath(root, OpenerAccess.Open, includeDescendants: true)
            .AllowOpenerPathWith("viewer", root, includeDescendants: true)
            .DenyOpenerPathWith("viewer", child, includeDescendants: true)
            .AllowOpenerPathWith("editor", target);
        Assert.Throws<OpenerAccessException>(() => Authorize("viewer", target));
        Assert.Null(Authorize("editor", target));
        Assert.Null(Authorize("viewer", Path.Combine(root, "docs-other", "shared.txt")));
        Assert.Throws<OpenerAccessException>(() => Authorize("editor", child));
        Assert.Throws<OpenerAccessException>(() => Authorize("other", target));

        string? Authorize(string handler, string path) =>
            DesktopOpener.Authorize(path, OpenerAccess.Open, options.SnapshotNamedOpenerPathRules(handler));
    }

    /// <summary>A final path check uses frozen rules and requires the original physical result.</summary>
    [Fact]
    public void RecheckRejectsMissingOrChangedPhysicalPath()
    {
        var fixture = Directory.CreateTempSubdirectory("sharpite-named-opener-");
        try
        {
            var target = Path.Combine(fixture.FullName, "note.txt");
            File.WriteAllText(target, "fixture");
            var options = new WindowOptions("test").AllowOpenerPathWith("viewer", fixture.FullName, includeDescendants: true);
            var rules = options.SnapshotNamedOpenerPathRules("viewer");
            var authorized = Assert.IsType<string>(DesktopOpener.Authorize(target, OpenerAccess.Open, rules));

            options.DenyOpenerPathWith("viewer", target);
            DesktopOpenerHandler.RecheckPath(target, authorized, rules);
            Assert.Throws<OpenerAccessException>(() =>
                DesktopOpenerHandler.RecheckPath(target, authorized, options.SnapshotNamedOpenerPathRules("viewer")));
            Assert.Throws<OpenerAccessException>(() => DesktopOpenerHandler.RecheckPath(target, authorized + ".other", rules));
            File.Delete(target);
            Assert.Throws<OpenerAccessException>(() => DesktopOpenerHandler.RecheckPath(target, authorized, rules));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Named URL grants respect handler names, disallow unsafe URLs and apply explicit exclusions.</summary>
    [Fact]
    public void UrlRulesMatchByHandlerAndGiveDeniesPrecedence()
    {
        const string root = "https://example.invalid/docs";
        const string nested = root + "/private/read";
        var options = new WindowOptions("test").AllowOpenerUrl(root, includeDescendants: true)
            .AllowOpenerUrlWith("viewer", root, includeDescendants: true)
            .DenyOpenerUrlWith("viewer", root + "/private", includeDescendants: true)
            .AllowOpenerUrlWith("viewer", nested)
            .AllowOpenerUrlWith("editor", nested);
        Assert.Equal(root + "/public?lang=en", options.AuthorizeNamedOpenerUrl("viewer", root + "/public?lang=en").AbsoluteUri);
        Assert.Equal(nested, options.AuthorizeNamedOpenerUrl("editor", nested).AbsoluteUri);
        Assert.Throws<OpenerAccessException>(() => options.AuthorizeNamedOpenerUrl("viewer", nested));
        Assert.Throws<OpenerAccessException>(() => options.AuthorizeNamedOpenerUrl("viewer", root + "-elsewhere"));
        Assert.Throws<OpenerAccessException>(() => options.AuthorizeNamedOpenerUrl("editor", nested + "?draft=1"));
        Assert.Throws<OpenerAccessException>(() => options.AuthorizeNamedOpenerUrl("other", nested));
        Assert.Throws<ArgumentException>(() => options.AuthorizeNamedOpenerUrl("viewer", "file:///test.txt"));
    }

    /// <summary>Default, unknown and deny-only scopes do not expose the named routes.</summary>
    [Fact]
    public async Task NamedRoutesRequireIndependentLocalWindowGrants()
    {
        const string pathRoute = "desktop:opener.openPathWith";
        const string urlRoute = "desktop:opener.openUrlWith";
        const string url = "https://example.invalid/docs";
        await using var app = SharpiteApp.CreateBuilder().RegisterOpener("viewer", ApplicationPath).Build();
        var namedOwner = new Window(app, 1, new WindowOptions("named").AllowOpenerUrlWith("viewer", url), null, null);
        var defaultOwner = new Window(app, 2, new WindowOptions("default").AllowOpenerUrl(url)
            .AllowOpenerPath(Path.GetTempPath(), OpenerAccess.Open, includeDescendants: true), null, null);
        var unregisteredOwner = new Window(app, 3, new WindowOptions("unregistered").AllowOpenerUrlWith("Viewer", url), null, null);
        var denyOnlyOwner = new Window(app, 4, new WindowOptions("deny-only").DenyOpenerUrlWith("viewer", url), null, null);
        var document = new Document(app.Services, app.Exports, null, "test", _ => { }, _ => { }, owner: namedOwner);
        try
        {
            Assert.Null(namedOwner.ResolveDesktop(pathRoute, document));
            Assert.Null(defaultOwner.ResolveDesktop(pathRoute, document));
            Assert.Null(defaultOwner.ResolveDesktop(urlRoute, document));
            Assert.Null(unregisteredOwner.ResolveDesktop(urlRoute, document));
            Assert.Null(denyOnlyOwner.ResolveDesktop(urlRoute, document));
            Assert.IsType<Export>(namedOwner.ResolveDesktop(urlRoute, document));
        }
        finally { await document.EndAsync(); }
    }
}
