using Flow.Launcher.Plugin.Explorer;
using Flow.Launcher.Plugin.Explorer.Search.DirectoryInfo;
using Flow.Launcher.Plugin.Explorer.Search.Everything;
using Flow.Launcher.Plugin.Explorer.Search.WindowsIndex;
using NUnit.Framework;

namespace Flow.Launcher.Test.Plugins;

public class EverythingUpdateServiceTest
{
    [TestCase("Version: 1.5.0.1423b", true, "1.5.0.1423b")]
    [TestCase("  Version : 1.4.1.1032  ", true, "1.4.1.1032")]
    [TestCase("版本: 1.5.0.1423b", true, "1.5.0.1423b")]
    [TestCase("Found Everything [voidtools.Everything]", false, "")]
    public void TryParseWingetVersion_ParsesVersionLines(string output, bool expectedSuccess, string expectedVersion)
    {
        var success = EverythingUpdateService.TryParseWingetVersion(output, out var version);

        Assert.That(success, Is.EqualTo(expectedSuccess));
        Assert.That(version, Is.EqualTo(expectedVersion));
    }

    [TestCase("1.5.0.1423b", "1.4.1.1032", 1)]
    [TestCase("1.5.0.1423b", "1.5.0.1409a", 1)]
    [TestCase("1.5.0.1423", "1.5.0.1423b", 1)]
    [TestCase("1.5.0.1423b", "1.5.0.1423a", 1)]
    [TestCase("1.5.0.1423b", "1.5.0.1423b", 0)]
    [TestCase("1.4.1.1030", "1.4.1.1032", -1)]
    public void CompareVersions_OrdersReleaseBetaAndAlphaProperly(string left, string right, int expectedSign)
    {
        var comparison = EverythingUpdateService.CompareVersions(left, right);

        Assert.That(System.Math.Sign(comparison), Is.EqualTo(expectedSign));
    }

    [Test]
    public void ResolveTargetPackageId_RespectsEverything15SettingAndVersion()
    {
        var betaSettings = new Settings { EnableEverything15Support = true };
        var betaService = new EverythingUpdateService(betaSettings);
        Assert.That(betaService.ResolveTargetPackageId("1.4.1.1030"), Is.EqualTo(EverythingUpdateService.WingetBeta15PackageId));

        var defaultSettings = new Settings { EnableEverything15Support = false };
        var defaultService = new EverythingUpdateService(defaultSettings);
        Assert.That(defaultService.ResolveTargetPackageId("1.4.1.1032"), Is.EqualTo(EverythingUpdateService.WingetStable14PackageId));
        Assert.That(defaultService.ResolveTargetPackageId("1.5.0.1409a"), Is.EqualTo(EverythingUpdateService.WingetAlpha15PackageId));
        Assert.That(defaultService.ResolveTargetPackageId("1.5.0.1423b"), Is.EqualTo(EverythingUpdateService.WingetBeta15PackageId));
    }

    [Test]
    public void QueryConstructor_EscapesSingleQuotesInDirectoryConstraints()
    {
        var topLevel = QueryConstructor.TopLevelDirectoryConstraint(@"C:\Users\O'Reilly\Docs");
        var recursive = QueryConstructor.RecursiveDirectoryConstraint(@"C:\Users\O'Reilly\Docs");

        Assert.Multiple(() =>
        {
            Assert.That(topLevel, Is.EqualTo(@"directory='file:C:\Users\O''Reilly\Docs'"));
            Assert.That(recursive, Is.EqualTo(@"scope='file:C:\Users\O''Reilly\Docs'"));
        });
    }

    [Test]
    public void DirectoryInfoSearch_ConstructSearchCriteria_StripsFilterTokensContainingColons()
    {
        var criteria = DirectoryInfoSearch.ConstructSearchCriteria(@"C:\docs\report ext:pdf");

        Assert.That(criteria, Is.EqualTo("report*"));
    }
}
