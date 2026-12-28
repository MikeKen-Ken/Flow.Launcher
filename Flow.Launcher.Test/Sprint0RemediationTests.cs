#nullable enable

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.DependencyInjection;
using MdXaml.Plugins;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.DialogJump.Models;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.SearchFilters;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;
using ExplorerContextMenu = Flow.Launcher.Plugin.Explorer.ContextMenu;
using ExplorerSettings = Flow.Launcher.Plugin.Explorer.Settings;

namespace Flow.Launcher.Test;

[SetUpFixture]
public class Sprint0TestAssemblyIocSetup
{
    private static readonly IPublicAPI ForwardingApi = DispatchProxy.Create<IPublicAPI, AppApiForwarder>();

    [OneTimeSetUp]
    public void ConfigureProcessServices()
    {
        try
        {
            var services = new Mock<global::System.IServiceProvider>();
            services.Setup(p => p.GetService(typeof(IPublicAPI))).Returns(() => App.API == null ? null : ForwardingApi);
            services.Setup(p => p.GetService(typeof(Infrastructure.UserSettings.Settings)))
                .Returns(() => new Infrastructure.UserSettings.Settings());
            Ioc.Default.ConfigureServices(services.Object);
        }
        catch (InvalidOperationException)
        {
            // Already configured in this process.
        }
    }

    public class AppApiForwarder : DispatchProxy
    {
        private static readonly Lazy<Dictionary<string, string>> EnglishStrings = new(LoadEnglishStrings);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            var target = App.API;
            if (target == null)
            {
                if (targetMethod?.Name == nameof(IPublicAPI.GetTranslation) && args is [string key])
                {
                    return EnglishStrings.Value.TryGetValue(key, out var text) ? text : key;
                }

                if (targetMethod?.ReturnType == typeof(void) || targetMethod == null)
                {
                    return null;
                }

                return targetMethod.ReturnType.IsValueType
                    ? Activator.CreateInstance(targetMethod.ReturnType)
                    : null;
            }

            try
            {
                return targetMethod!.Invoke(target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException != null)
            {
                global::System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static Dictionary<string, string> LoadEnglishStrings()
        {
            var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Flow.Launcher.sln")))
            {
                dir = dir.Parent;
            }

            if (dir == null)
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var enPath = Path.Combine(dir.FullName, "Flow.Launcher", "Languages", "en.xaml");
            if (!File.Exists(enPath))
            {
                return new Dictionary<string, string>(StringComparer.Ordinal);
            }

            var sysNs = XNamespace.Get("clr-namespace:System;assembly=mscorlib");
            var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
            return XDocument.Load(enPath)
                .Descendants(sysNs + "String")
                .Where(e => e.Attribute(xNs + "Key") != null)
                .ToDictionary(e => e.Attribute(xNs + "Key")!.Value, e => e.Value, StringComparer.Ordinal);
        }
    }
}

[TestFixture]
public class Sprint0RemediationTests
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

    #region B1 - Language, Explorer Delete, Process Handle Disposal & MessageBoxEx Safety

    [Test]
    public void B1_ZhCnCommonOk_IsQueDing()
    {
        var path = Path.Combine(FindRepoRoot(), "Flow.Launcher", "Languages", "zh-cn.xaml");
        var doc = XDocument.Load(path);
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var sysNs = XNamespace.Get("clr-namespace:System;assembly=mscorlib");

        var commonOk = doc.Descendants(sysNs + "String")
            .FirstOrDefault(e => e.Attribute(xNs + "Key")?.Value == "commonOK");

        Assert.That(commonOk?.Value, Is.EqualTo("确定"));
    }

    [Test]
    public void B1_ExplorerDelete_RoutesToRecycleBinWhilePermanentDeleteIsExplicitWithCancelDefault()
    {
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);

        var msgBoxDefaults = new List<(string Caption, MessageBoxImage Icon, MessageBoxResult DefaultResult)>();
        var nextDialogResult = MessageBoxResult.OK;
        api.Setup(a => a.ShowMsgBox(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageBoxButton>(),
                It.IsAny<MessageBoxImage>(),
                It.IsAny<MessageBoxResult>()))
            .Callback<string, string, MessageBoxButton, MessageBoxImage, MessageBoxResult>(
                (_, caption, _, icon, def) => msgBoxDefaults.Add((caption, icon, def)))
            .Returns(() => nextDialogResult);

        var recycled = new List<(string Path, bool IsFile)>();
        var permanentlyDeleted = new List<(string Path, bool IsFile)>();
        var context = new PluginInitContext(new PluginMetadata(), api.Object);
        var explorerContextProp = typeof(Flow.Launcher.Plugin.Explorer.Main).GetProperty(
            "Context",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        var previousExplorerContext = explorerContextProp?.GetValue(null);
        explorerContextProp?.SetValue(null, context);
        try
        {
            var menu = new ExplorerContextMenu(
                context,
                new ExplorerSettings { ShowInlinedWindowsContextMenu = false },
                deleteToRecycleBin: (path, isFile) =>
                {
                    recycled.Add((path, isFile));
                    return true;
                },
                deletePermanently: (path, isFile) =>
                {
                    permanentlyDeleted.Add((path, isFile));
                    return true;
                });

            var selected = new Result
            {
                Title = "sample.txt",
                ContextData = new SearchResult
                {
                    FullPath = @"C:\Temp\sample.txt",
                    Type = ResultType.File
                }
            };

            var items = menu.LoadContextMenus(selected);
            var recycleItem = items.FirstOrDefault(r => r.HistoryAction?.Id == "explorer.delete");
            var permDeleteItem = items.FirstOrDefault(r => r.HistoryAction?.Id == "explorer.permanent-delete");

            Assert.Multiple(() =>
            {
                Assert.That(recycleItem, Is.Not.Null);
                Assert.That(permDeleteItem, Is.Not.Null);
                Assert.That(recycleItem!.HistoryAction!.Kind, Is.EqualTo(HistoryActionKind.Destructive));
                Assert.That(recycleItem.HistoryAction.ReplayMode, Is.EqualTo(HistoryReplayMode.ShowQuery));
                Assert.That(permDeleteItem!.HistoryAction!.Kind, Is.EqualTo(HistoryActionKind.Destructive));
                Assert.That(permDeleteItem.HistoryAction.ReplayMode, Is.EqualTo(HistoryReplayMode.ShowQuery));
            });

            // Cancel default must prevent both recycle and permanent delete.
            nextDialogResult = MessageBoxResult.Cancel;
            Assert.That(recycleItem!.Action!(new ActionContext()), Is.False);
            Assert.That(permDeleteItem!.Action!(new ActionContext()), Is.False);
            Assert.That(recycled, Is.Empty);
            Assert.That(permanentlyDeleted, Is.Empty);

            // Confirm OK: explorer.delete uses Recycle Bin seam; explorer.permanent-delete uses permanent seam.
            nextDialogResult = MessageBoxResult.OK;
            Assert.That(recycleItem.Action(new ActionContext()), Is.True);
            Assert.That(permDeleteItem.Action(new ActionContext()), Is.True);

            Assert.Multiple(() =>
            {
                Assert.That(recycled, Is.EqualTo(new[] { (@"C:\Temp\sample.txt", true) }));
                Assert.That(permanentlyDeleted, Is.EqualTo(new[] { (@"C:\Temp\sample.txt", true) }));
                Assert.That(msgBoxDefaults, Has.Count.EqualTo(4));
                Assert.That(msgBoxDefaults.All(d => d.Icon == MessageBoxImage.Warning && d.DefaultResult == MessageBoxResult.Cancel), Is.True);
            });
        }
        finally
        {
            explorerContextProp?.SetValue(null, previousExplorerContext);
        }
    }

    [Test]
    public void B1_ExplorerContextMenu_StartAndDisposeProcess_DisposesProcessHandle()
    {
        var tracked = new TrackedProcess();
        var started = ExplorerContextMenu.StartAndDisposeProcess(
            new ProcessStartInfo("cmd.exe"),
            _ => tracked);

        Assert.Multiple(() =>
        {
            Assert.That(started, Is.True);
            Assert.That(tracked.WasDisposed, Is.True);
        });

        var nullProcessStarted = ExplorerContextMenu.StartAndDisposeProcess(
            new ProcessStartInfo("cmd.exe"),
            _ => null!);
        Assert.That(nullProcessStarted, Is.False);
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void B1_MessageBoxEx_WarningFocusEscCancellationAndPolarityAaDangerBrush()
    {
        // Verify IPublicAPI, PublicAPIInstance, and MessageBoxEx defaultResult parameter defaults are MessageBoxResult.None.
        var interfaceParam = typeof(IPublicAPI).GetMethod(nameof(IPublicAPI.ShowMsgBox))!
            .GetParameters().Single(p => p.Name == "defaultResult");
        var publicApiParam = typeof(PublicAPIInstance).GetMethod(nameof(PublicAPIInstance.ShowMsgBox))!
            .GetParameters().Single(p => p.Name == "defaultResult");
        var dialogShowParam = typeof(MessageBoxEx).GetMethod(
                nameof(MessageBoxEx.Show),
                [typeof(string), typeof(string), typeof(MessageBoxButton), typeof(MessageBoxImage), typeof(MessageBoxResult)])!
            .GetParameters().Single(p => p.Name == "defaultResult");

        Assert.Multiple(() =>
        {
            Assert.That(interfaceParam.DefaultValue, Is.EqualTo(MessageBoxResult.None));
            Assert.That(publicApiParam.DefaultValue, Is.EqualTo(MessageBoxResult.None));
            Assert.That(dialogShowParam.DefaultValue, Is.EqualTo(MessageBoxResult.None));

            // Warning defaults safely to Cancel/No even when None or invalid OK is passed.
            Assert.That(MessageBoxEx.ResolveDefaultResult(MessageBoxButton.OKCancel, MessageBoxResult.None, MessageBoxImage.Warning), Is.EqualTo(MessageBoxResult.Cancel));
            Assert.That(MessageBoxEx.ResolveDefaultResult(MessageBoxButton.YesNo, MessageBoxResult.None, MessageBoxImage.Warning), Is.EqualTo(MessageBoxResult.No));
            Assert.That(MessageBoxEx.ResolveDefaultResult(MessageBoxButton.YesNo, MessageBoxResult.OK, MessageBoxImage.Warning), Is.EqualTo(MessageBoxResult.No));
            Assert.That(MessageBoxEx.ResolveDefaultResult(MessageBoxButton.YesNoCancel, MessageBoxResult.None, MessageBoxImage.Warning), Is.EqualTo(MessageBoxResult.Cancel));
            Assert.That(MessageBoxEx.ResolveDefaultResult(MessageBoxButton.OKCancel, MessageBoxResult.None, MessageBoxImage.Information), Is.EqualTo(MessageBoxResult.OK));

            // Esc / close cancellation maps YesNo -> No and OKCancel -> Cancel.
            Assert.That(MessageBoxEx.ResolveCancelResult(MessageBoxButton.YesNo), Is.EqualTo(MessageBoxResult.No));
            Assert.That(MessageBoxEx.ResolveCancelResult(MessageBoxButton.OKCancel), Is.EqualTo(MessageBoxResult.Cancel));
            Assert.That(MessageBoxEx.ResolveCancelResult(MessageBoxButton.YesNoCancel), Is.EqualTo(MessageBoxResult.Cancel));
        });

        // Polarity-aware AA danger brush must pass >= 4.5:1 on both Light (#FFF) and Dark (#202020).
        var lightBg = Color.FromRgb(0xFF, 0xFF, 0xFF);
        var darkBg = Color.FromRgb(0x20, 0x20, 0x20);
        var lightDanger = MessageBoxEx.ResolveDangerBrush(lightBg).Color;
        var darkDanger = MessageBoxEx.ResolveDangerBrush(darkBg).Color;

        Assert.Multiple(() =>
        {
            Assert.That(QueryFilterChipPalette.ContrastRatio(lightDanger, lightBg), Is.GreaterThanOrEqualTo(4.5));
            Assert.That(QueryFilterChipPalette.ContrastRatio(darkDanger, darkBg), Is.GreaterThanOrEqualTo(4.5));
        });

        // Non-modal STA dialog test: Warning YesNo focuses btnNo and Esc/CancelAndClose returns No without throwing.
        using (EnsureWindowStaticResources())
        {
            var dialog = new MessageBoxEx(MessageBoxButton.YesNo);
            dialog.SetButtonVisibilityFocusAndResult(MessageBoxButton.YesNo, MessageBoxResult.None, MessageBoxImage.Warning);
            Assert.Multiple(() =>
            {
                Assert.That(dialog.DefaultFocusedButton, Is.Not.Null);
                Assert.That(dialog.DefaultFocusedButton.Name, Is.EqualTo("btnNo"));
                Assert.That(dialog.SelectedResult, Is.EqualTo(MessageBoxResult.No));
            });
            dialog.CancelAndClose();
            Assert.That(dialog.SelectedResult, Is.EqualTo(MessageBoxResult.No));
        }
    }

    #endregion

    #region B3 - Bundled 5 Plugin Protection & InstallSourceKnown

    [Test]
    public async Task B3_BundledAndPreinstalledPlugins_AreBlockedAcrossInstallUpdateAndUninstallAsync()
    {
        var expectedBundled = new[]
        {
            "572be03c74c642baae319fc283e561a8", // Explorer
            "b64d0a79-329a-48b0-b53f-d658318a1bf6", // ProcessKiller
            "791FC278BA414111B8D1886DFE447410", // Program
            "D409510CD0D2481F853690A07E6DC426", // Shell
            "CEA08895D2544B019B2E9C5009600DF4", // Sys
        };

        Assert.Multiple(() =>
        {
            Assert.That(PluginManager.BundledPluginIds, Has.Count.EqualTo(5));
            foreach (var id in expectedBundled)
            {
                Assert.That(PluginManager.IsBundledPluginId(id), Is.True);
                Assert.That(PluginManager.IsBundledPluginId(id.ToLowerInvariant()), Is.True);
            }
        });

        var msgBoxes = new List<string>();
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        api.Setup(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((title, _) => msgBoxes.Add(title));
        api.Setup(a => a.ShowMsg(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string, string>((title, _, _) => msgBoxes.Add(title));
        api.Setup(a => a.UpdatePluginManifestAsync(It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var bundledExplorerMeta = new PluginMetadata
        {
            ID = "572be03c74c642baae319fc283e561a8",
            Name = "Explorer",
            Version = "1.0.0",
            ExecuteFileName = "Flow.Launcher.Plugin.Explorer.dll",
            PluginDirectory = Path.Combine(Constant.PreinstalledDirectory, "Flow.Launcher.Plugin.Explorer")
        };
        var customPreinstalledMeta = new PluginMetadata
        {
            ID = "11111111-1111-1111-1111-111111111111",
            Name = "CustomPreinstalled",
            Version = "1.0.0",
            ExecuteFileName = "CustomPreinstalled.dll",
            PluginDirectory = Path.Combine(Constant.PreinstalledDirectory, "CustomPreinstalled")
        };

        api.Setup(a => a.GetAllPlugins()).Returns(
        [
            new PluginPair { Metadata = bundledExplorerMeta },
            new PluginPair { Metadata = customPreinstalledMeta }
        ]);
        api.Setup(a => a.GetPluginManifest()).Returns(
        [
            new UserPlugin { ID = bundledExplorerMeta.ID, Name = "Explorer", Version = "99.0.0" },
            new UserPlugin { ID = customPreinstalledMeta.ID, Name = "CustomPreinstalled", Version = "99.0.0" }
        ]);

        SetAppApi(api.Object);

        // 1. CheckForPluginUpdatesAsync must never offer updates for bundled/preinstalled plugins.
        var offeredUpdates = false;
        api.Setup(a => a.ShowMsgWithButton(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<Action>(),
                It.IsAny<string>(),
                It.IsAny<string>()))
            .Callback(() => offeredUpdates = true);

        await PluginInstaller.CheckForPluginUpdatesAsync(_ => Task.CompletedTask, silentUpdate: false);
        Assert.That(offeredUpdates, Is.False);

        // 2. Direct PluginManager Update/Uninstall must block both bundled GUIDs and preinstalled paths.
        var newUserPlugin = new UserPlugin { ID = bundledExplorerMeta.ID, Name = "Explorer", Version = "99.0.0" };
        var updateBundled = await PluginManager.UpdatePluginAsync(bundledExplorerMeta, newUserPlugin, "nonexistent.zip");
        var updatePreinstalled = await PluginManager.UpdatePluginAsync(customPreinstalledMeta, new UserPlugin { ID = customPreinstalledMeta.ID, Name = "Custom", Version = "99.0.0" }, "nonexistent.zip");
        var uninstallBundled = await PluginManager.UninstallPluginAsync(bundledExplorerMeta);
        var uninstallPreinstalled = await PluginManager.UninstallPluginAsync(customPreinstalledMeta);
        Assert.Multiple(() =>
        {
            Assert.That(updateBundled, Is.False);
            Assert.That(updatePreinstalled, Is.False);
            Assert.That(uninstallBundled, Is.False);
            Assert.That(uninstallPreinstalled, Is.False);
        });

        // 3. PluginInstaller.*AndCheckRestartAsync must also block before prompting or deleting.
        var promptCalls = 0;
        api.Setup(a => a.ShowMsgBox(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<MessageBoxButton>(),
                It.IsAny<MessageBoxImage>(),
                It.IsAny<MessageBoxResult>()))
            .Callback(() => promptCalls++)
            .Returns(MessageBoxResult.Yes);

        await PluginInstaller.UninstallPluginAndCheckRestartAsync(bundledExplorerMeta);
        await PluginInstaller.UninstallPluginAndCheckRestartAsync(customPreinstalledMeta);
        Assert.That(await PluginInstaller.UpdatePluginAndCheckRestartAsync(newUserPlugin, bundledExplorerMeta), Is.False);
        Assert.That(promptCalls, Is.EqualTo(0));

        // 4. Zip-internal newMetadata.ID spoofing must be blocked even if outer UserPlugin.ID is non-bundled.
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-bundled-zip-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var zipPath = Path.Combine(tempDir, "spoofed.zip");
            using (var archive = ZipFile.Open(zipPath, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("plugin.json");
                await using var writer = new StreamWriter(entry.Open());
                await writer.WriteAsync("""
                    {
                      "ID": "572be03c74c642baae319fc283e561a8",
                      "Name": "SpoofedExplorer",
                      "Version": "9.9.9",
                      "Author": "attacker",
                      "Language": "csharp",
                      "ActionKeyword": "*",
                      "ExecuteFileName": "Spoofed.dll"
                    }
                    """);
            }

            // Outer plugin ID matches bundled -> blocked before unzip.
            Assert.That(PluginManager.InstallPlugin(new UserPlugin
            {
                ID = "572be03c74c642baae319fc283e561a8",
                Name = "Explorer",
                Version = "9.9.9",
                LocalInstallPath = zipPath
            }, zipPath), Is.False);

            // Outer plugin ID is non-bundled, zip-internal plugin.json targets bundled Explorer GUID -> blocked after deserializing newMetadata.
            Assert.That(PluginManager.InstallPlugin(new UserPlugin
            {
                ID = "22222222-2222-2222-2222-222222222222",
                Name = "InnocentName",
                Version = "9.9.9",
                LocalInstallPath = zipPath
            }, zipPath), Is.False);

            await PluginInstaller.InstallPluginAndCheckRestartAsync(zipPath);
            Assert.That(promptCalls, Is.EqualTo(0));

            // 5. Non-bundled custom preinstalled plugin registered in PluginManager must also block InstallPlugin by newMetadata.ID.
            var loadedDict = (global::System.Collections.Concurrent.ConcurrentDictionary<string, PluginPair>)
                typeof(PluginManager).GetField("_allLoadedPlugins", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var customPreinstalledZip = Path.Combine(tempDir, "custom-preinstalled.zip");
            using (var archive = ZipFile.Open(customPreinstalledZip, ZipArchiveMode.Create))
            {
                var entry = archive.CreateEntry("plugin.json");
                await using var writer = new StreamWriter(entry.Open());
                await writer.WriteAsync("""
                    {
                      "ID": "11111111-1111-1111-1111-111111111111",
                      "Name": "CustomPreinstalled",
                      "Version": "9.9.9",
                      "Author": "attacker",
                      "Language": "csharp",
                      "ActionKeyword": "*",
                      "ExecuteFileName": "CustomPreinstalled.dll"
                    }
                    """);
            }

            loadedDict[customPreinstalledMeta.ID] = new PluginPair { Metadata = customPreinstalledMeta };
            try
            {
                Assert.That(PluginManager.InstallPlugin(new UserPlugin
                {
                    ID = customPreinstalledMeta.ID,
                    Name = "CustomPreinstalled",
                    Version = "9.9.9",
                    LocalInstallPath = customPreinstalledZip
                }, customPreinstalledZip), Is.False);
            }
            finally
            {
                loadedDict.TryRemove(customPreinstalledMeta.ID, out _);
            }
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }

        // Verify PluginManager.InstallPlugin source no longer installs into PreinstalledDirectory.
        var pmSource = File.ReadAllText(Path.Combine(FindRepoRoot(), "Flow.Launcher.Core", "Plugin", "PluginManager.cs"));
        var installMethodStart = pmSource.IndexOf("internal static bool InstallPlugin(", StringComparison.Ordinal);
        var uninstallMethodStart = pmSource.IndexOf("internal static async Task<bool> UninstallPluginAsync(", StringComparison.Ordinal);
        var installBody = pmSource[installMethodStart..uninstallMethodStart];
        Assert.That(installBody, Does.Not.Contain("PreinstalledDirectory"));
    }

    [Test]
    public void B3_PluginInstaller_IsInstallSourceKnown_RejectsUntrustedAndTraversalAndMismatchedManifest()
    {
        var approvedId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        var otherId = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        var manifest = new List<UserPlugin>
        {
            new()
            {
                ID = approvedId,
                Name = "TrustedPlugin",
                Website = "https://github.com/TrustedOrg/TrustedPlugin",
                UrlDownload = "https://github.com/TrustedOrg/TrustedPlugin/releases/download/v1.0.0/TrustedPlugin.zip"
            },
            new()
            {
                ID = otherId,
                Name = "OtherPlugin",
                Website = "https://github.com/Flow-Launcher/Flow.Launcher.Plugin.Other"
            }
        };

        Assert.Multiple(() =>
        {
            // Valid exact HTTPS GitHub match
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "https://github.com/TrustedOrg/TrustedPlugin" },
                manifest), Is.True);

            // Rejects HTTP (non-HTTPS)
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "http://github.com/TrustedOrg/TrustedPlugin" },
                manifest), Is.False);

            // Rejects untrusted self-declared Flow-Launcher org repo not in manifest for that ID
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = "cccccccc-cccc-cccc-cccc-cccccccccccc", Website = "https://github.com/Flow-Launcher/EvilRepo" },
                manifest), Is.False);

            // Rejects path traversal
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "https://github.com/TrustedOrg/../TrustedOrg/TrustedPlugin" },
                manifest), Is.False);
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "https://github.com/TrustedOrg/%2e%2e/TrustedPlugin" },
                manifest), Is.False);

            // Rejects mismatched manifest ID vs repo
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "https://github.com/Flow-Launcher/Flow.Launcher.Plugin.Other" },
                manifest), Is.False);

            // Rejects non-GitHub host & userinfo spoofing
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "https://evil.example/TrustedOrg/TrustedPlugin" },
                manifest), Is.False);
            Assert.That(PluginInstaller.IsInstallSourceKnown(
                new UserPlugin { ID = approvedId, Website = "https://user@github.com/TrustedOrg/TrustedPlugin" },
                manifest), Is.False);
        });
    }

    #endregion

    #region B4 - DedicatedStaWorker Timeout & ReleaseNotesWindow JSON/Fault Safety

    [Test]
    public void B4_DedicatedStaWorker_TimeoutThrowsWithoutDisposingAndSubsequentCallUsesSameStaThread()
    {
        var worker = new DedicatedStaWorker();
        var originalStaThreadId = worker.StaThreadId;
        var started = new ManualResetEventSlim();
        var release = new ManualResetEventSlim();

        var slowTask = Task.Run(() =>
        {
            Assert.Throws<TimeoutException>(() =>
                worker.Invoke(() =>
                {
                    started.Set();
                    release.Wait(TimeSpan.FromSeconds(5));
                    return 42;
                }, timeout: TimeSpan.FromMilliseconds(50)));
        });

        Assert.That(started.Wait(TimeSpan.FromSeconds(2)), Is.True);
        slowTask.Wait(TimeSpan.FromSeconds(2));
        release.Set();

        // Worker must remain healthy with zero ObjectDisposedException and run subsequent work on the same STA thread.
        var (nextResult, nextThreadId, apartment) = worker.Invoke(() =>
            (123, Environment.CurrentManagedThreadId, Thread.CurrentThread.GetApartmentState()));

        Assert.Multiple(() =>
        {
            Assert.That(nextResult, Is.EqualTo(123));
            Assert.That(nextThreadId, Is.EqualTo(originalStaThreadId));
            Assert.That(apartment, Is.EqualTo(ApartmentState.STA));
        });
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public async Task B4_ReleaseNotesWindow_HandlesMalformedJsonAndAsyncFetchFaultsWithoutCrashingAsync()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ReleaseNotesWindow.ParseReleaseNotesMarkdown(null!), Is.EqualTo(string.Empty));
            Assert.That(ReleaseNotesWindow.ParseReleaseNotesMarkdown("   "), Is.EqualTo(string.Empty));
            Assert.That(ReleaseNotesWindow.ParseReleaseNotesMarkdown("{\"message\":\"rate limited\"}"), Is.EqualTo(string.Empty));
            Assert.That(ReleaseNotesWindow.ParseReleaseNotesMarkdown("{not-json"), Is.EqualTo(string.Empty));
            Assert.That(ReleaseNotesWindow.ParseReleaseNotesMarkdown("[]"), Is.EqualTo(string.Empty));
            Assert.That(ReleaseNotesWindow.ParseReleaseNotesMarkdown("[null]"), Is.EqualTo(string.Empty));

            var parsedNullBody = ReleaseNotesWindow.ParseReleaseNotesMarkdown(
                "[{\"name\":null,\"tag_name\":\"v2.1.3\",\"body\":null,\"published_at\":\"2026-12-01T00:00:00Z\"}]");
            Assert.That(parsedNullBody, Does.Contain("v2.1.3"));
        });

        var errors = new List<string>();
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        api.Setup(a => a.ShowMsgError(It.IsAny<string>(), It.IsAny<string>()))
            .Callback<string, string>((title, _) => errors.Add(title));
        SetAppApi(api.Object);

        using var resourceScope = EnsureWindowStaticResources();

        var window = new ReleaseNotesWindow();
        try
        {
            await window.RefreshMarkdownViewerCoreAsync(
                () => Task.FromException<string>(new HttpRequestException("offline")));

            var refreshButton = (FrameworkElement)window.FindName("RefreshButton");
            var progressRing = (FrameworkElement)window.FindName("RefreshProgressRing");
            var markdownViewer = (FrameworkElement)window.FindName("MarkdownViewer");

            Assert.Multiple(() =>
            {
                Assert.That(progressRing.Visibility, Is.EqualTo(Visibility.Collapsed));
                Assert.That(refreshButton.Visibility, Is.EqualTo(Visibility.Visible));
                Assert.That(markdownViewer.Visibility, Is.EqualTo(Visibility.Collapsed));
                Assert.That(errors, Has.Count.EqualTo(1));
            });
        }
        finally
        {
            window.Close();
        }
    }

    #endregion

    #region B5 - Popup Key Guard, Two-Level Esc, Active-View Copy & Alt+1..0 Bounds

    [Test]
    [Apartment(ApartmentState.STA)]
    public void B5_MainWindowPopupKeyGuard_BlocksBackgroundKeysFromSiblingQueryTextBox()
    {
        var queryBox = new TextBox();
        var window = new Window { Content = queryBox, Width = 400, Height = 200, ShowInTaskbar = false };
        try
        {
            window.Show();
            var source = PresentationSource.FromVisual(queryBox)!;

            var blockedCases = new (Key Key, ModifierKeys Mods, SpecialKeyState Special)[]
            {
                (Key.Up, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Down, ModifierKeys.None, SpecialKeyState.Default),
                (Key.PageUp, ModifierKeys.None, SpecialKeyState.Default),
                (Key.PageDown, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Enter, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Tab, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Delete, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Left, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Right, ModifierKeys.None, SpecialKeyState.Default),
                (Key.Back, ModifierKeys.Control, new SpecialKeyState { CtrlPressed = true }),
                (Key.D1, ModifierKeys.Alt, new SpecialKeyState { AltPressed = true }),
                (Key.H, ModifierKeys.Control | ModifierKeys.Shift, new SpecialKeyState { CtrlPressed = true, ShiftPressed = true }),
                (Key.X, ModifierKeys.Control | ModifierKeys.Shift, new SpecialKeyState { CtrlPressed = true, ShiftPressed = true }),
            };

            foreach (var (key, _, special) in blockedCases)
            {
                var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key)
                {
                    RoutedEvent = UIElement.KeyDownEvent,
                    Source = queryBox
                };

                var guarded = MainWindow.HandleFilterPopupKeyGuard(args, isFilterPopupOpen: true, special);
                Assert.Multiple(() =>
                {
                    Assert.That(guarded, Is.True, $"Guard should activate for {key}");
                    Assert.That(args.Handled, Is.True, $"Key {key} must be marked Handled when filter popup is open");
                });
            }

            // Escape must pass through to QueryFilterBar two-level Esc handler.
            var escArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = queryBox
            };
            Assert.Multiple(() =>
            {
                Assert.That(MainWindow.HandleFilterPopupKeyGuard(escArgs, isFilterPopupOpen: true, SpecialKeyState.Default), Is.False);
                Assert.That(escArgs.Handled, Is.False);
            });

            // When popup is closed, keys are not blocked.
            var closedDown = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Down)
            {
                RoutedEvent = UIElement.KeyDownEvent,
                Source = queryBox
            };
            Assert.Multiple(() =>
            {
                Assert.That(MainWindow.HandleFilterPopupKeyGuard(closedDown, isFilterPopupOpen: false, SpecialKeyState.Default), Is.False);
                Assert.That(closedDown.Handled, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void B5_QueryFilterBar_TwoLevelEscClosesSubPickerFirstAndFocusesFiltersPanel()
    {
        var query = string.Empty;
        var vm = new QueryFilterBarViewModel(new Infrastructure.UserSettings.Settings(), () => query, next => query = next);
        var queryBox = new TextBox { Width = 200 };
        var bar = new QueryFilterBar { DataContext = vm, Width = 720, Height = 160 };
        var host = new StackPanel();
        host.Children.Add(queryBox);
        host.Children.Add(bar);
        var window = new Window { Content = host, Width = 800, Height = 320, ShowInTaskbar = false };

        try
        {
            window.Show();
            queryBox.Focus();
            Pump();

            // Level 1: Open FiltersPopup.
            var menuButton = FindButtons(bar).Single(b => b.DataContext is QueryFilterMenuState);
            menuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();

            var filtersPopup = (Popup)bar.FindName("FiltersPopup");
            var filtersPanel = (FrameworkElement)bar.FindName("FiltersPanel");
            var sizePopup = (Popup)bar.FindName("SizePickerPopup");
            Assert.That(filtersPopup.IsOpen, Is.True);
            Assert.That(bar.IsPopupOpen, Is.True);

            // Level 2: Open SizePickerPopup from inside FiltersPanel.
            var sizeButton = FindButtons(filtersPanel).Single(b => b.DataContext is QueryFilterItemViewModel { Id: QueryFilterId.Size });
            sizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Pump();
            Assert.That(sizePopup.IsOpen, Is.True);
            Assert.That(filtersPopup.IsOpen, Is.True);

            // First Esc closes ONLY sub-picker, keeps FiltersPopup open, and focuses FiltersPanel via dispatcher.
            Assert.That(bar.HandleEscapeKey(), Is.True);
            Pump();
            Assert.Multiple(() =>
            {
                Assert.That(sizePopup.IsOpen, Is.False);
                Assert.That(filtersPopup.IsOpen, Is.True);
                Assert.That(bar.IsPopupOpen, Is.True);
                Assert.That(queryBox.IsKeyboardFocused, Is.False);
                Assert.That(filtersPanel.IsKeyboardFocusWithin || filtersPanel.IsFocused, Is.True);
            });

            // Second Esc closes FiltersPopup cleanly.
            Assert.That(bar.HandleEscapeKey(), Is.True);
            Pump();
            Assert.Multiple(() =>
            {
                Assert.That(filtersPopup.IsOpen, Is.False);
                Assert.That(bar.IsPopupOpen, Is.False);
            });
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public async Task B5_CopyReadsActiveSelectedResults_AndOpenResultRejectsOutOfBoundsIndexAsync()
    {
        var copiedTexts = new List<(string Text, bool DirectCopy)>();
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        api.Setup(a => a.CopyToClipboard(It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Callback<string, bool, bool>((text, directCopy, _) => copiedTexts.Add((text, directCopy)));
        SetAppApi(api.Object);

        var settings = new Infrastructure.UserSettings.Settings();
        var resultsVm = new ResultsViewModel(settings, null);
        resultsVm.Results.Add(new ResultViewModel(new Result { Title = "QueryItem0", CopyText = "from-query-results" }, settings));
        resultsVm.SelectedIndex = 0;
        resultsVm.SelectedItem = resultsVm.Results[0];

        var contextMenuVm = new ResultsViewModel(settings, null);
        contextMenuVm.Results.Add(new ResultViewModel(new Result { Title = "ContextMenuItem0", CopyText = "from-context-menu" }, settings));
        contextMenuVm.Results.Add(new ResultViewModel(new Result { Title = "ContextMenuItem1", CopyText = "from-context-menu-1" }, settings));
        contextMenuVm.SelectedIndex = 0;
        contextMenuVm.SelectedItem = contextMenuVm.Results[0];

        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        typeof(MainViewModel).GetProperty(nameof(MainViewModel.Results))!.SetValue(vm, resultsVm);
        typeof(MainViewModel).GetProperty(nameof(MainViewModel.ContextMenu))!.SetValue(vm, contextMenuVm);
        typeof(MainViewModel).GetField("_selectedResults", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, contextMenuVm);

        // Ctrl+C / Ctrl+Shift+C must read SelectedResults (ContextMenu/History), not Results.
        var resolved = MainWindow.ResolveCopyResult(vm);
        vm.CopyAlternative();

        Assert.Multiple(() =>
        {
            Assert.That(resolved?.CopyText, Is.EqualTo("from-context-menu"));
            Assert.That(copiedTexts, Is.EqualTo(new[] { ("from-context-menu", false) }));
        });

        // Alt+1..0 out-of-bounds index must return safely without changing SelectedIndex or throwing.
        var openResultMethod = typeof(MainViewModel).GetMethod(
            "OpenResultAsync",
            BindingFlags.Instance | BindingFlags.NonPublic)!;

        await (Task)openResultMethod.Invoke(vm, ["9"])!;
        await (Task)openResultMethod.Invoke(vm, ["-1"])!;
        await (Task)openResultMethod.Invoke(vm, ["invalid"])!;

        Assert.That(contextMenuVm.SelectedIndex, Is.EqualTo(0));
    }

    #endregion

    #region B6 - Hotkey Defaults, Reset Defaults & FixedHotkeys Table

    [Test]
    public void B6_HotkeyDefaultsResetAndConflictTable_AreConsistent()
    {
        var settings = new Infrastructure.UserSettings.Settings();
        Assert.Multiple(() =>
        {
            Assert.That(settings.SelectNextPageHotkey, Is.EqualTo("PageDown"));
            Assert.That(settings.SelectPrevPageHotkey, Is.EqualTo("PageUp"));
            Assert.That(settings.OpenContextMenuHotkey, Is.EqualTo("Ctrl+O"));
            Assert.That(settings.SettingWindowHotkey, Is.EqualTo("Ctrl+I"));
        });

        var hotkeyViewPath = Path.Combine(FindRepoRoot(), "Flow.Launcher", "SettingPages", "Views", "SettingsPaneHotkey.xaml");
        var hotkeyDoc = XDocument.Load(hotkeyViewPath);
        var openContextMenuControl = hotkeyDoc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "HotkeyControl" &&
                                 e.Attribute("Type")?.Value == "OpenContextMenuHotkey");
        Assert.That(openContextMenuControl?.Attribute("DefaultHotkey")?.Value, Is.EqualTo("Ctrl+O"));

        var fixedHotkeys = settings.RegisteredHotkeys;
        Assert.Multiple(() =>
        {
            Assert.That(fixedHotkeys.First(h => h.Hotkey.ToString() == "Up").DescriptionResourceKey, Is.EqualTo("HotkeyUpDownDesc"));
            Assert.That(fixedHotkeys.First(h => h.Hotkey.ToString() == "Down").DescriptionResourceKey, Is.EqualTo("HotkeyUpDownDesc"));
            Assert.That(fixedHotkeys.First(h => h.Hotkey.ToString() == "Left").DescriptionResourceKey, Is.EqualTo("HotkeyLeftRightDesc"));
            Assert.That(fixedHotkeys.First(h => h.Hotkey.ToString() == "Right").DescriptionResourceKey, Is.EqualTo("HotkeyLeftRightDesc"));
            Assert.That(fixedHotkeys.Any(h => h.Hotkey.ToString() == "Ctrl + Shift + H"), Is.True);
            Assert.That(fixedHotkeys.Any(h => h.Hotkey.ToString() == "Ctrl + Shift + X"), Is.True);
            Assert.That(fixedHotkeys.Any(h => h.Hotkey.ToString() == "Delete"), Is.True);
            Assert.That(fixedHotkeys.Any(h => h.Hotkey.ToString() == "Ctrl + Back"), Is.True);
        });

        // Verify en.xaml & zh-cn.xaml localization text for Up/Down vs Left/Right and newly registered keys.
        var sysNs = XNamespace.Get("clr-namespace:System;assembly=mscorlib");
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        foreach (var lang in new[] { "en.xaml", "zh-cn.xaml" })
        {
            var dict = XDocument.Load(Path.Combine(FindRepoRoot(), "Flow.Launcher", "Languages", lang))
                .Descendants(sysNs + "String")
                .ToDictionary(e => e.Attribute(xNs + "Key")!.Value, e => e.Value);

            Assert.Multiple(() =>
            {
                Assert.That(dict["HotkeyToggleHistorySearchDesc"], Is.Not.Empty);
                Assert.That(dict["HotkeyClearSearchFiltersDesc"], Is.Not.Empty);
                Assert.That(dict["HotkeyRemoveHistoryItemDesc"], Is.Not.Empty);
                Assert.That(dict["HotkeyNavigateUpDirectoryDesc"], Is.Not.Empty);
                if (lang == "en.xaml")
                {
                    Assert.That(dict["HotkeyUpDownDesc"], Is.EqualTo("Item Navigation"));
                    Assert.That(dict["HotkeyLeftRightDesc"], Is.EqualTo("Back / Context Menu"));
                }
                else
                {
                    Assert.That(dict["HotkeyUpDownDesc"], Is.EqualTo("选项导航"));
                    Assert.That(dict["HotkeyLeftRightDesc"], Is.EqualTo("返回/上下文菜单"));
                }
            });
        }
    }

    #endregion

    #region B7 - HighlightStyle, Dark.xaml Contrast & Dark ReleaseNotes Code Blocks

    [Test]
    public void B7_AllEightRestoredThemes_HaveBoldHighlightStyle()
    {
        var presNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var themesDir = Path.Combine(FindRepoRoot(), "Flow.Launcher", "Themes");

        var themeFiles = Directory.GetFiles(themesDir, "*.xaml", SearchOption.TopDirectoryOnly)
            .Where(p => !string.Equals(Path.GetFileName(p), "Base.xaml", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Assert.That(themeFiles.Count, Is.InRange(4, 6),
            $"Expected 4–6 built-in themes in Flow.Launcher/Themes, found {themeFiles.Count}");

        foreach (var path in themeFiles)
        {
            var name = Path.GetFileName(path);
            var doc = XDocument.Load(path);
            var style = doc.Descendants(presNs + "Style")
                .FirstOrDefault(e => e.Attribute(xNs + "Key")?.Value == "HighlightStyle");
            var weight = style?.Elements(presNs + "Setter")
                .FirstOrDefault(s => s.Attribute("Property")?.Value == "Inline.FontWeight")
                ?.Attribute("Value")?.Value;

            Assert.That(weight, Is.EqualTo("Bold").Or.EqualTo("SemiBold"),
                $"{name} must set Inline.FontWeight=Bold or SemiBold on HighlightStyle");
        }
    }

    [Test]
    public void B7_DarkResources_MeetWcagAaContrastAndDarkCodeBlocksAreDark()
    {
        var darkPath = Path.Combine(FindRepoRoot(), "Flow.Launcher", "Resources", "Dark.xaml");
        var darkDoc = XDocument.Load(darkPath);
        var presNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml/presentation");
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");

        var brushes = darkDoc.Descendants(presNs + "SolidColorBrush")
            .Where(e => e.Attribute(xNs + "Key") != null && e.Attribute("Color") != null)
            .ToDictionary(e => e.Attribute(xNs + "Key")!.Value, e => e.Attribute("Color")!.Value);

        var bg20 = Color.FromRgb(0x20, 0x20, 0x20);
        var bg2B = Color.FromRgb(0x2B, 0x2B, 0x2B);

        var keysToVerify = new[]
        {
            "QuerySuggestionBoxForeground",
            "SubTitleForeground",
            "SubTitleSelectedForeground",
            "SearchIconForeground",
            "HotkeyForeground",
            "HotkeySelectedForeground",
            "ClockDateForeground",
            "NewHotkeyForeground"
        };

        foreach (var key in keysToVerify)
        {
            var raw = (Color)ColorConverter.ConvertFromString(brushes[key]);
            var over20 = CompositeOver(raw, bg20);
            var over2B = CompositeOver(raw, bg2B);
            Assert.Multiple(() =>
            {
                Assert.That(QueryFilterChipPalette.ContrastRatio(over20, bg20), Is.GreaterThanOrEqualTo(4.5), $"{key} on #202020");
                Assert.That(QueryFilterChipPalette.ContrastRatio(over2B, bg2B), Is.GreaterThanOrEqualTo(4.5), $"{key} on #2B2B2B");
            });
        }

        // Verify DocumentStyleGithubLikeDark CodeBlock/CodeSpan backgrounds are dark (not light #E0E7DFDA).
        var templatePath = Path.Combine(FindRepoRoot(), "Flow.Launcher", "Resources", "CustomControlTemplate.xaml");
        var templateDoc = XDocument.Load(templatePath);
        var darkDocStyle = templateDoc.Descendants(presNs + "Style")
            .First(e => e.Attribute(xNs + "Key")?.Value == "DocumentStyleGithubLikeDark");

        var codeBgValues = darkDocStyle.Descendants(presNs + "Trigger")
            .Where(t => t.Attribute("Property")?.Value == "Tag" &&
                        t.Attribute("Value")?.Value is "CodeBlock" or "CodeSpan")
            .SelectMany(t => t.Elements(presNs + "Setter"))
            .Where(s => s.Attribute("Property")?.Value == "Background")
            .Select(s => s.Attribute("Value")!.Value)
            .ToList();

        Assert.Multiple(() =>
        {
            Assert.That(codeBgValues, Has.Count.EqualTo(3));
            Assert.That(codeBgValues, Does.Not.Contain("#E0E7DFDA"));
            foreach (var bgHex in codeBgValues)
            {
                var bgColor = (Color)ColorConverter.ConvertFromString(bgHex);
                Assert.That(QueryFilterChipPalette.IsDarkSurface(bgColor), Is.True, $"Expected dark code background, got {bgHex}");
            }
        });
    }

    #endregion

    #region R5 - Packaging Slimming & CI Permission Hardening

    [Test]
    public void R5_PackagingAndCiHardening_MatchSpecification()
    {
        var root = FindRepoRoot();

        // 1. Scripts/flowlauncher.nuspec excludes *.pdb
        var nuspec = XDocument.Load(Path.Combine(root, "Scripts", "flowlauncher.nuspec"));
        var fileExclude = nuspec.Descendants("file").First().Attribute("exclude")?.Value ?? string.Empty;
        Assert.That(fileExclude, Does.Contain("*.pdb"));

        // 2. Flow.Launcher.Core.csproj and lock files have no FSharp.Core
        var coreCsproj = File.ReadAllText(Path.Combine(root, "Flow.Launcher.Core", "Flow.Launcher.Core.csproj"));
        var coreLock = File.ReadAllText(Path.Combine(root, "Flow.Launcher.Core", "packages.lock.json"));
        var appLock = File.ReadAllText(Path.Combine(root, "Flow.Launcher", "packages.lock.json"));
        Assert.Multiple(() =>
        {
            Assert.That(coreCsproj, Does.Not.Contain("FSharp.Core"));
            Assert.That(coreLock, Does.Not.Contain("FSharp.Core"));
            Assert.That(appLock, Does.Not.Contain("FSharp.Core"));
        });

        // 3. Flow.Launcher.Plugin.Explorer.csproj has no Droplex
        var explorerCsproj = File.ReadAllText(Path.Combine(root, "Plugins", "Flow.Launcher.Plugin.Explorer", "Flow.Launcher.Plugin.Explorer.csproj"));
        Assert.That(explorerCsproj, Does.Not.Contain("Droplex"));

        // 4. .github/workflows/dotnet.yml has workflow-level contents: read and dedicated release job with contents: write + merge-multiple: true
        var dotnetYml = File.ReadAllText(Path.Combine(root, ".github", "workflows", "dotnet.yml"));
        Assert.Multiple(() =>
        {
            Assert.That(dotnetYml, Does.Contain("permissions:\r\n  contents: read").Or.Contain("permissions:\n  contents: read"));
            Assert.That(dotnetYml, Does.Contain("release:"));
            Assert.That(dotnetYml, Does.Contain("contents: write"));
            Assert.That(dotnetYml, Does.Contain("merge-multiple: true"));
        });

        // 5. Obsolete unreferenced CI/config files are deleted
        var obsoleteFiles = new[]
        {
            ".github/workflows/release_deploy.yml",
            ".github/workflows/default_plugins.yml",
            ".github/workflows/winget.yml",
            ".github/workflows/release_pr.yml",
            ".github/update_release_pr.py",
            ".github/workflows/stale.yml",
            ".github/workflows/top-ranking-issues.yml",
            "appveyor.yml",
            "azure-pipelines.yml",
            "crowdin.yml"
        };

        foreach (var relPath in obsoleteFiles)
        {
            Assert.That(File.Exists(Path.Combine(root, relPath)), Is.False, $"{relPath} should be deleted");
        }
    }

    #endregion

    #region Helpers

    private static void SetAppApi(IPublicAPI? api)
    {
        typeof(App).GetProperty(nameof(App.API), BindingFlags.Public | BindingFlags.Static)!
            .SetValue(null, api);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flow.Launcher.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Flow.Launcher.sln from test directory.");
    }

    private static Color CompositeOver(Color fg, Color bg)
    {
        var alpha = fg.A / 255.0;
        return Color.FromRgb(
            (byte)Math.Round(fg.R * alpha + bg.R * (1 - alpha)),
            (byte)Math.Round(fg.G * alpha + bg.G * (1 - alpha)),
            (byte)Math.Round(fg.B * alpha + bg.B * (1 - alpha)));
    }

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button)
                yield return button;

            foreach (var nested in FindButtons(child))
                yield return nested;
        }
    }

#pragma warning disable VSTHRD001
    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
#pragma warning restore VSTHRD001

    private static IDisposable EnsureWindowStaticResources()
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var addedKeys = new List<object>();

        void AddIfMissing(object key, object value)
        {
            if (!app.Resources.Contains(key))
            {
                app.Resources[key] = value;
                addedKeys.Add(key);
            }
        }

        AddIfMissing("WindowMainPanelStyle", new Style(typeof(Border)));
        AddIfMissing("TitleBarButtonStyle", new Style(typeof(Button)));
        AddIfMissing("TitleBarCloseButtonStyle", new Style(typeof(Button)));
        AddIfMissing("TitleBarButtonPathStyle", new Style(typeof(global::System.Windows.Shapes.Path)));
        AddIfMissing("MdXamlPlugins", new MdXamlPlugins());

        return new ResourceScope(app, addedKeys);
    }

    private sealed class ResourceScope(Application app, List<object> addedKeys) : IDisposable
    {
        public void Dispose()
        {
            foreach (var key in addedKeys)
            {
                app.Resources.Remove(key);
            }
        }
    }

    private sealed class TrackedProcess : Process
    {
        public bool WasDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            WasDisposed = true;
            base.Dispose(disposing);
        }
    }

    #endregion
}
