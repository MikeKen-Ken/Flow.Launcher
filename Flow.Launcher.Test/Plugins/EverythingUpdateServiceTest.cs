using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
        Assert.Multiple(() =>
        {
            Assert.That(betaService.ResolveTargetPackageId("1.4.1.1030"), Is.EqualTo(EverythingUpdateService.WingetBeta15PackageId));
            Assert.That(betaService.ResolveTargetPackageId("1.5.0.1409a"), Is.EqualTo(EverythingUpdateService.WingetAlpha15PackageId));
            Assert.That(betaService.ResolveTargetPackageId("1.5.0.1423b"), Is.EqualTo(EverythingUpdateService.WingetBeta15PackageId));
            Assert.That(betaService.ResolveTargetPackageId(""), Is.EqualTo(EverythingUpdateService.WingetBeta15PackageId));
        });

        var defaultSettings = new Settings { EnableEverything15Support = false };
        var defaultService = new EverythingUpdateService(defaultSettings);
        Assert.Multiple(() =>
        {
            Assert.That(defaultService.ResolveTargetPackageId("1.4.1.1032"), Is.EqualTo(EverythingUpdateService.WingetStable14PackageId));
            Assert.That(defaultService.ResolveTargetPackageId("1.5.0.1409a"), Is.EqualTo(EverythingUpdateService.WingetAlpha15PackageId));
            Assert.That(defaultService.ResolveTargetPackageId("1.5.0.1423b"), Is.EqualTo(EverythingUpdateService.WingetBeta15PackageId));
        });
    }

    [TestCase(new[] { 0 }, 1, false)]
    [TestCase(new[] { 0, 1 }, 1, true)]
    [TestCase(new[] { 0, 2 }, 1, false)]
    [TestCase(new int[0], 1, false)]
    public void HasRunningInteractiveProcess_IgnoresSessionZeroService(int[] sessionIds, int currentSessionId, bool expected)
    {
        Assert.That(EverythingUpdateService.HasRunningInteractiveProcess(sessionIds, currentSessionId), Is.EqualTo(expected));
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

    [TestCase(@"C:\Users\Alice\AppData\Local\Microsoft\WindowsApps\winget.exe", true)]
    [TestCase(@"C:\Users\Alice\AppData\Local\Microsoft\WindowsApps\SubDir\winget.exe", false)]
    [TestCase(@"C:\Users\Alice\AppData\Local\Microsoft\WindowsApps\a\b\winget.exe", false)]
    [TestCase(@"C:\Program Files\WindowsApps\Microsoft.DesktopAppInstaller_1.0_x64\winget.exe", true)]
    [TestCase(@"C:\Windows\System32\winget.exe", true)]
    [TestCase(@"C:\Users\Alice\Downloads\winget.exe", false)]
    [TestCase(@"C:\Users\Alice\AppData\Local\Microsoft\WindowsAppsFake\winget.exe", false)]
    [TestCase(@"C:\Temp\winget.exe", false)]
    [TestCase(@"C:\Windows\System32\cmd.exe", false)]
    public void IsTrustedWingetPath_AllowsOnlyTrustedSystemLocations(string candidate, bool expected)
    {
        var trusted = EverythingUpdateService.IsTrustedWingetPath(
            candidate,
            localAppData: @"C:\Users\Alice\AppData\Local",
            programFiles: @"C:\Program Files",
            systemDir: @"C:\Windows\System32");

        Assert.That(trusted, Is.EqualTo(expected));
    }

    [TestCase("1.5.0.1409", "1.5.0.1409a", "1.5.0.1409a")]
    [TestCase("1.5.0.1423", "1.5.0.1423b", "1.5.0.1423b")]
    [TestCase("1.5.0.1423", "1.5.0.1423", "1.5.0.1423")]
    [TestCase("1.4.1.1032", "1.4.1.1032", "1.4.1.1032")]
    [TestCase("1.4.1.1032", "1.5.0.1423b", "1.4.1.1032")]
    [TestCase("", "1.5.0.1423b", "1.5.0.1423b")]
    public void SelectPreferredInstalledVersion_PreservesAlphaBetaSuffixFromProductVersion(
        string fileVersion,
        string productVersion,
        string expected)
    {
        Assert.That(
            EverythingUpdateService.SelectPreferredInstalledVersion(fileVersion, productVersion),
            Is.EqualTo(expected));
    }

    [TestCase(EverythingUpdateService.WingetStable14PackageId, true)]
    [TestCase(EverythingUpdateService.WingetBeta15PackageId, true)]
    [TestCase(EverythingUpdateService.WingetAlpha15PackageId, true)]
    [TestCase("evil.ArbitraryPackage", false)]
    [TestCase("voidtools.Everything --force", false)]
    public void IsUpgradePackageIdAllowed_AllowsOnlyKnownVoidtoolsPackages(string packageId, bool expected)
    {
        Assert.That(EverythingUpdateService.IsUpgradePackageIdAllowed(packageId), Is.EqualTo(expected));
    }

    [Test]
    public void RunWingetCommandAsync_WhenProcessHangs_ThrowsTimeoutExceptionAndKillsProcess()
    {
        var cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var sw = Stopwatch.StartNew();

        var ex = Assert.ThrowsAsync<TimeoutException>(async () =>
            await EverythingUpdateService.RunWingetCommandAsync(
                cmdPath,
                "/c ping -n 30 127.0.0.1 >nul",
                CancellationToken.None,
                TimeSpan.FromMilliseconds(200)));

        sw.Stop();
        Assert.Multiple(() =>
        {
            Assert.That(ex, Is.Not.Null);
            Assert.That(sw.ElapsedMilliseconds, Is.LessThan(3000));
        });
    }

    [Test]
    public void RunWingetCommandAsync_WhenCallerTokenCancelled_ThrowsOperationCanceledException()
    {
        var cmdPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        var sw = Stopwatch.StartNew();

        Assert.CatchAsync<OperationCanceledException>(async () =>
            await EverythingUpdateService.RunWingetCommandAsync(
                cmdPath,
                "/c ping -n 30 127.0.0.1 >nul",
                cts.Token,
                TimeSpan.FromSeconds(30)));

        sw.Stop();
        Assert.That(sw.ElapsedMilliseconds, Is.LessThan(3000));
    }
}
