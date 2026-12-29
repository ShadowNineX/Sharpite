using System.Runtime.InteropServices;
using System.Text.Json;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks trusted About metadata, compatibility and platform presentation.</summary>
public sealed class AboutMetadataTests
{
    /// <summary>Configured items keep the five-column menu wire and the old default role.</summary>
    [Fact]
    public void ConfiguredAboutPreservesDefaultWireAndCallbacks()
    {
        int ordinaryCalls = 0, roles = 0;
        var metadata = new AboutMetadata { Name = "Private name" };
        var menu = new MenuBuilder().ApplicationRole(ApplicationMenuRole.About).About(metadata, "About project")
            .Item("Ordinary", () => ordinaryCalls++);
        Assert.Equal("0\t80\t0\t\tAbout\n0\t336\t0\t\tAbout project\n0\t0\t0\t\tOrdinary",
            menu.SerializeLabels(false, nativeApplicationRoles: true));
        Assert.Equal("0\t0\t0\t\tAbout\n0\t0\t0\t\tAbout project\n0\t0\t0\t\tOrdinary",
            menu.SerializeLabels(false, windowsApplicationRoles: true));
        Assert.Equal("0\t16\t0\t\tAbout\n0\t16\t0\t\tAbout project\n0\t0\t0\t\tOrdinary", menu.SerializeLabels(false));

        AboutMetadata? selected = null;
        for (int index = 0; index < 3; index++)
            menu.Click(index, null!, windowsRole: _ => roles++, configuredAbout: item => selected = item);
        Assert.Equal(Native.Windows || Native.GtkAboutAvailable ? 1 : 0, roles);
        Assert.Equal(1, ordinaryCalls);
        Assert.Equal(Native.Windows || OperatingSystem.IsMacOS() || Native.GtkAboutAvailable ? "Private name" : null,
            selected?.Name);
    }

    /// <summary>Menu items own their metadata and do not render markup or embed metadata into the menu string.</summary>
    [Fact]
    public void SnapshotCopiesAuthorsAndIconAndNormalizesLineBreaks()
    {
        string[] authors = ["Áda", "保羅"];
        var icon = new DesktopImage(1, 1, [1, 2, 3, 4]);
        var input = new AboutMetadata { Authors = authors, Icon = icon, Credits = "First\r\n<Second>" };
        var copy = input.Snapshot();
        authors[0] = "Changed";
        Assert.True(MemoryMarshal.TryGetArray(icon.Rgba, out var original));
        original.Array![original.Offset] = 9;
        Assert.Equal(new[] { "Áda", "保羅" }, copy.Authors);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, copy.Icon!.Rgba.ToArray());
        Assert.Equal("First\n<Second>", copy.Credits);
    }

    /// <summary>Malformed Unicode, embedded NULs and unsupported or credentialed website URLs are rejected.</summary>
    [Fact]
    public void RejectsInvalidMetadataAtMenuConstruction()
    {
        var menu = new MenuBuilder();
        Assert.Throws<ArgumentException>(() => menu.About(new() { Name = "Text\0Hidden" }));
        Assert.Throws<ArgumentException>(() => menu.About(new() { Credits = "\uD800" }));
        Assert.Throws<ArgumentException>(() => menu.About(new() { Website = new Uri("/relative", UriKind.Relative) }));
        Assert.Throws<ArgumentException>(() => menu.About(new() { Website = new Uri("file:///C:/about") }));
        Assert.Throws<ArgumentException>(() => menu.About(new() { Website = new Uri("https://name:password@example.org") }));
        Assert.Empty(menu.Labels);
        Assert.NotEmpty(menu.About(new() { Name = "Valid \U0001F680" }).Labels);
    }

    /// <summary>Frontend context item metadata has no route to a configured About dialog.</summary>
    [Fact]
    public void FrontendContextItemsCannotInvokeConfiguredAbout()
    {
        using var request = JsonDocument.Parse("""[{"id":"about","label":"About","about":{"name":"Forged"}}]""");
        string? selected = null;
        var menu = MenuBuilder.FromJson(request.RootElement, item => selected = item);
        menu.Click(0, null!, configuredAbout: _ => throw new InvalidOperationException("Frontend configured About."));
        Assert.Equal("about", selected);
    }

    /// <summary>GTK enables only About and formats automatic-link fields as literal text.</summary>
    [Fact]
    public void GtkAboutEnablesOnlyAboutAndFormatsPlainDetails()
    {
        var metadata = new AboutMetadata
        {
            Name = "GTK <project> & fixtures",
            ShortVersion = "<preview>",
            Authors = ["Ada <ada@fixture.invalid>"],
            Comments = "Hello <a> & GTK",
            License = "https://inert.fixture.invalid/license",
            Website = new Uri("https://about.fixture.invalid/?x=a&y=b"),
            Credits = "One\nTwo",
        };
        var menu = new MenuBuilder().ApplicationRole(ApplicationMenuRole.About).About(metadata, "About project")
            .ApplicationRole(ApplicationMenuRole.Hide);
        Assert.Equal("0\t16\t0\t\tAbout\n0\t16\t0\t\tAbout project\n0\t16\t0\t\tHide", menu.SerializeLabels(false));
        Assert.Equal("0\t0\t0\t\tAbout\n0\t0\t0\t\tAbout project\n0\t16\t0\t\tHide",
            menu.SerializeLabels(false, gtkAboutAvailable: true));

        var info = new AppInfo("Fixture", "1.0", "linux", "x64", "11");
        Assert.Equal(("Fixture", "1.0", (string?)null), Native.GtkAboutText(info, null));
        Assert.Equal(("GTK <project> & fixtures", "1.0 (<preview>)",
            "Hello <a> & GTK\n\nAuthors: Ada <ada@fixture.invalid>\n\n" +
            "License: https://inert.fixture.invalid/license\n\nOne\nTwo"), Native.GtkAboutText(info, metadata));
    }

    /// <summary>Windows displays its own plain-text fields and uses app identity for default metadata.</summary>
    [Fact]
    public void WindowsAboutHasNativePlainTextAndKeepsDefaults()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        var app = new AppInfo("Fixture", "1.0", "windows", "x64", "11");
        Assert.Equal(("About Fixture", "Fixture", "Version 1.0"), WindowsDialogs.AboutText(app, null));
        var metadata = new AboutMetadata
        {
            Name = "Project",
            Version = "2.3.4",
            ShortVersion = "2.3",
            Authors = ["Áda", "保羅"],
            License = "MIT",
            Website = new Uri("https://example.org/project"),
            WebsiteLabel = "Project home",
            Comments = "<a>Literal comments</a>",
            Copyright = "© Project",
            Credits = "Mac only",
        };
        Assert.Equal(("About Project", "Project",
            "Version 2.3.4 (2.3)\nAuthors: Áda, 保羅\nLicense: MIT\nWebsite: Project home (https://example.org/project)" +
            "\n\n<a>Literal comments</a>\n\n© Project"), WindowsDialogs.AboutText(app, metadata));
    }
}
