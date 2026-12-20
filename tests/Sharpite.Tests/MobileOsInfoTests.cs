using System.Globalization;
using System.Runtime.InteropServices;
using Xunit;

namespace Sharpite.Tests;

/// <summary>Verifies the public shape and independent grants of mobile operating system information.</summary>
public sealed class MobileOsInfoTests
{
    /// <summary>Mobile OS details use the supplied native release and current culture.</summary>
    [Theory]
    [InlineData("android", "17")]
    [InlineData("ios", "27.2")]
    public void InfoReportsPlatformReleaseAndCurrentLocale(string platform, string release)
    {
        var previous = CultureInfo.CurrentCulture;
        var service = new MobileOsInfo(MobileOsInfoAccess.Info, platform, release);
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-CA");

            var info = service.GetInfo();

            Assert.Equal(platform, info.Platform);
            Assert.Equal(release, info.Version);
            Assert.Equal("unix", info.Family);
            Assert.Equal(RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant(), info.Architecture);
            Assert.Equal("fr-CA", info.Locale);
            Assert.Equal("\n", info.NewLine);
            Assert.Equal("", info.ExecutableExtension);

            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            Assert.Null(service.GetInfo().Locale);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    /// <summary>An unavailable native release has a stable sentinel.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" ")]
    public void MissingPlatformVersionIsUnknown(string? release) =>
        Assert.Equal("unknown", new MobileOsInfo(MobileOsInfoAccess.Info, "android", release).GetInfo().Version);

    /// <summary>The app can grant either operation without enabling the other.</summary>
    [Fact]
    public void InfoAndHostNameRequireIndependentGrants()
    {
        var info = new MobileOsInfo(MobileOsInfoAccess.Info, "android", "17");
        var hostName = new MobileOsInfo(MobileOsInfoAccess.HostName, "android", "17");
        var neither = new MobileOsInfo(MobileOsInfoAccess.None, "android", "17");
        var both = new MobileOsInfo(MobileOsInfoAccess.All, "android", "17");
        var systemHostName = OsInfo.GetHostName();
        // Keep the machine name out of test output even when these checks fail.
        var hostOnlyMatches = string.Equals(systemHostName, hostName.GetHostName(), StringComparison.Ordinal);
        var bothMatch = string.Equals(systemHostName, both.GetHostName(), StringComparison.Ordinal);

        Assert.Equal("android", info.GetInfo().Platform);
        Assert.Throws<MobileOsInfoDeniedException>(() => info.GetHostName());
        Assert.Throws<MobileOsInfoDeniedException>(() => hostName.GetInfo());
        Assert.True(hostOnlyMatches);
        Assert.Throws<MobileOsInfoDeniedException>(() => neither.GetInfo());
        Assert.Throws<MobileOsInfoDeniedException>(() => neither.GetHostName());
        Assert.Equal("android", both.GetInfo().Platform);
        Assert.True(bothMatch);
    }
}
