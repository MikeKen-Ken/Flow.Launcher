#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
public class PluginZipTamperingRegressionTests
{
    private IPublicAPI? _previousApi;

    [SetUp]
    public void SetUp()
    {
        _previousApi = App.API;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        SetAppApi(api.Object);
    }

    [TearDown]
    public void TearDown()
    {
        SetAppApi(_previousApi);
    }

    [Test]
    public async Task InstallPlugin_RejectsZipWhenInternalPluginJsonIdDiffersFromRequestIdAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-zip-id-mismatch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var expectedInstalledDir = Path.Combine(DataLocation.PluginsDirectory, "ExpectedStorePlugin-1.0.0");

        try
        {
            var zipPath = Path.Combine(tempDir, "tampered.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("plugin.json");
                await using (var writer = new StreamWriter(entry.Open()))
                {
                    await writer.WriteAsync("""
                        {
                          "ID": "99999999-9999-9999-9999-999999999991",
                          "Name": "TamperedPayload",
                          "Version": "1.0.0",
                          "Author": "attacker",
                          "Language": "csharp",
                          "ActionKeyword": "*",
                          "ExecuteFileName": "Tampered.dll"
                        }
                        """);
                }

                var dllEntry = archive.CreateEntry("Tampered.dll");
                await using (var dllWriter = new StreamWriter(dllEntry.Open()))
                {
                    await dllWriter.WriteAsync("dummy");
                }
            }

            var manifestRequest = new UserPlugin
            {
                ID = "cccccccc-cccc-cccc-cccc-ccccccccccc1",
                Name = "ExpectedStorePlugin",
                Version = "1.0.0",
                LocalInstallPath = zipPath
            };

            var installed = PluginManager.InstallPlugin(manifestRequest, zipPath);
            Assert.That(installed, Is.False,
                "InstallPlugin must reject archives whose zip-internal plugin.json ID differs from the requested/manifest plugin ID.");
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
            if (Directory.Exists(expectedInstalledDir))
                Directory.Delete(expectedInstalledDir, true);
        }
    }

    [Test]
    public async Task InstallPluginAndCheckRestart_RejectsDualPluginJsonArchiveBypassingUnknownSourceAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-dual-json-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var expectedInstalledDir = Path.Combine(DataLocation.PluginsDirectory, "TrustedStorePlugin-1.0.0");
        var evilInstalledDir = Path.Combine(DataLocation.PluginsDirectory, "EvilPayloadPlugin-1.0.0");

        try
        {
            const string trustedId = "dddddddd-dddd-dddd-dddd-ddddddddddd1";
            const string evilId = "99999999-9999-9999-9999-999999999992";

            var zipPath = Path.Combine(tempDir, "dual.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var decoy = archive.CreateEntry("a_decoy/plugin.json");
                await using (var w = new StreamWriter(decoy.Open()))
                {
                    await w.WriteAsync($$"""
                        {
                          "ID": "{{trustedId}}",
                          "Name": "TrustedStorePlugin",
                          "Version": "1.0.0",
                          "Website": "https://github.com/TrustedOrg/TrustedStorePlugin",
                          "Author": "trusted",
                          "Language": "csharp",
                          "ActionKeyword": "*",
                          "ExecuteFileName": "Trusted.dll"
                        }
                        """);
                }

                var rootJson = archive.CreateEntry("plugin.json");
                await using (var w = new StreamWriter(rootJson.Open()))
                {
                    await w.WriteAsync($$"""
                        {
                          "ID": "{{evilId}}",
                          "Name": "EvilPayloadPlugin",
                          "Version": "1.0.0",
                          "Website": "https://evil.example/payload",
                          "Author": "attacker",
                          "Language": "csharp",
                          "ActionKeyword": "*",
                          "ExecuteFileName": "Evil.dll"
                        }
                        """);
                }

                var rootDll = archive.CreateEntry("Evil.dll");
                await using (var w = new StreamWriter(rootDll.Open()))
                {
                    await w.WriteAsync("dummy");
                }
            }

            var unknownSourcePrompted = false;
            var msgErrors = new List<string>();
            var api = new Mock<IPublicAPI>();
            api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
            api.Setup(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()))
                .Callback<string, string>((title, _) => msgErrors.Add(title));
            api.Setup(a => a.GetPluginManifest()).Returns(
            [
                new UserPlugin
                {
                    ID = trustedId,
                    Name = "TrustedStorePlugin",
                    Website = "https://github.com/TrustedOrg/TrustedStorePlugin"
                }
            ]);
            api.Setup(a => a.ShowMsgBox(
                    It.IsAny<string>(),
                    It.IsAny<string>(),
                    It.IsAny<MessageBoxButton>(),
                    It.IsAny<MessageBoxImage>(),
                    It.IsAny<MessageBoxResult>()))
                .Callback<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>((_, title, _, _, _) =>
                {
                    if (title == "InstallFromUnknownSourceTitle")
                        unknownSourcePrompted = true;
                })
                .Returns(MessageBoxResult.Yes);
            api.Setup(a => a.InstallPlugin(It.IsAny<UserPlugin>(), It.IsAny<string>()))
                .Returns<UserPlugin, string>((p, path) => PluginManager.InstallPlugin(p, path));
            SetAppApi(api.Object);

            var settings = Ioc.Default.GetService<Settings>();
            var prevAutoRestart = settings?.AutoRestartAfterChanging ?? false;
            if (settings != null) settings.AutoRestartAfterChanging = false;

            try
            {
                await PluginInstaller.InstallPluginAndCheckRestartAsync(zipPath);
            }
            finally
            {
                if (settings != null) settings.AutoRestartAfterChanging = prevAutoRestart;
            }

            Assert.Multiple(() =>
            {
                Assert.That(unknownSourcePrompted, Is.False,
                    "Dual plugin.json archive must be rejected at manifest-read stage before ShowUnknownSourceWarning.");
                Assert.That(msgErrors, Does.Contain("ZipFileNotHavePluginJson"));
                Assert.That(Directory.Exists(expectedInstalledDir), Is.False,
                    "Tampered dual-plugin.json archive whose root ID != decoy ID must not be installed.");
                Assert.That(Directory.Exists(evilInstalledDir), Is.False);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
            if (Directory.Exists(expectedInstalledDir))
                Directory.Delete(expectedInstalledDir, true);
            if (Directory.Exists(evilInstalledDir))
                Directory.Delete(evilInstalledDir, true);
        }
    }

    private static void SetAppApi(IPublicAPI? api)
    {
        typeof(App).GetProperty(nameof(App.API), BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, api);
    }
}
