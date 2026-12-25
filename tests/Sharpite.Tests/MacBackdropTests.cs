using Xunit;

namespace Sharpite.Tests;

/// <summary>Checks macOS backdrop configuration independently of the host platform.</summary>
public sealed class MacBackdropTests
{
    /// <summary>Material selection is opt-in and does not change the backdrop or transparency.</summary>
    [Fact]
    public void MaterialSelectionPreservesOtherOptions()
    {
        var options = new WindowOptions("test");
        Assert.Same(options, options.MacTranslucentMaterial(MacBackdropMaterial.Sidebar));
        Assert.Equal(MacBackdropMaterial.Sidebar, options.MacMaterial);
        Assert.Equal(WindowBackdrop.None, options.Surface);
        Assert.False(options.Transparent);
        options.Backdrop(WindowBackdrop.Blur);
        Assert.True(options.Transparent);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MacTranslucentMaterial((MacBackdropMaterial)8));
        Assert.Equal(MacBackdropMaterial.Sidebar, options.MacMaterial);
    }
}
