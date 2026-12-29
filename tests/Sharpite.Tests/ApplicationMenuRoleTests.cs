using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks trusted application menu roles and their compatibility wire format.</summary>
public sealed class ApplicationMenuRoleTests
{
    /// <summary>Roles add no new wire columns and retain a disabled marker for older adapters.</summary>
    [Theory]
    [InlineData(ApplicationMenuRole.About, "About", 80)]
    [InlineData(ApplicationMenuRole.Hide, "Hide", 144)]
    [InlineData(ApplicationMenuRole.HideOthers, "Hide Others", 208)]
    [InlineData(ApplicationMenuRole.ShowAll, "Show All", 272)]
    public void RolesSerializeWithAnInertFallback(ApplicationMenuRole role, string label, int macFlags)
    {
        var menu = new MenuBuilder().ApplicationRole(role);
        Assert.Equal($"0\t16\t0\t\t{label}", menu.SerializeLabels(nativeSectionHeaders: false));
        Assert.Equal($"0\t{macFlags}\t0\t\t{label}",
            menu.SerializeLabels(nativeSectionHeaders: false, nativeApplicationRoles: true));
    }

    /// <summary>A native role can be renamed while adjacent managed callbacks keep their positions.</summary>
    [Fact]
    public void RoleUpdatesPreserveBoundariesAndCommandIndexes()
    {
        int clicks = 0;
        var menu = new MenuBuilder().Submenu("App", items => items
            .ApplicationRole(ApplicationMenuRole.About, "About the app").Id("about")
            .Item("Open", () => clicks++));
        var updated = menu.Updated("about", "About this app", null, null);
        Assert.Contains("1\t80\t0\t\tAbout this app",
            updated.SerializeLabels(nativeSectionHeaders: false, nativeApplicationRoles: true));
        Assert.Throws<InvalidOperationException>(() => updated.Updated("about", null, true, null));
        Assert.Throws<InvalidOperationException>(() => updated.Updated("about", null, false, null));
        Assert.Throws<InvalidOperationException>(() => updated.Updated("about", null, null, true));

        updated.Click(1, null!);
        Assert.Equal(0, clicks);
        updated.Click(2, null!);
        Assert.Equal(1, clicks);
    }

    /// <summary>The role and label validation reject out-of-range values and invalid wire text.</summary>
    [Fact]
    public void InvalidRolesAndLabelsAreRejected()
    {
        var menu = new MenuBuilder();
        Assert.Throws<ArgumentOutOfRangeException>(() => menu.ApplicationRole((ApplicationMenuRole)0));
        Assert.Throws<ArgumentException>(() => menu.ApplicationRole(ApplicationMenuRole.About, " "));
        Assert.Throws<ArgumentException>(() => menu.ApplicationRole(ApplicationMenuRole.About, "Invalid\tTitle"));
    }
}
