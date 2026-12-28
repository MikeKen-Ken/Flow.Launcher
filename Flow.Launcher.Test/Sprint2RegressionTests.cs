using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.Hotkey;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Views;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.Storage;
using Flow.Launcher.ViewModel;
using Moq;
using NUnit.Framework;
using ExplorerSettings = Flow.Launcher.Plugin.Explorer.Settings;

namespace Flow.Launcher.Test;

[TestFixture]
public class Sprint2RegressionTests
{
    #region Multi-Monitor Negative-Coord & DPI Positioning

    [Test]
    public void MainWindow_ComputeAdjustedPositionForResolutionChange_PreservesNegativeCoordsAndScalesDpi()
    {
        // 1. Secondary monitor to the left of primary (VirtualScreenLeft = -1920):
        //    must preserve negative Left coordinate rather than clamping to 0.
        var (preservedLeft, preservedTop) = MainWindow.ComputeAdjustedPositionForResolutionChange(
            previousLeft: -1200,
            previousTop: 280,
            previousScreenWidth: 3840,
            previousScreenHeight: 1080,
            previousDpiX: 96,
            previousDpiY: 96,
            screenLeft: -1920,
            screenTop: 0,
            screenWidth: 3840,
            screenHeight: 1080,
            currentDpiX: 96,
            currentDpiY: 96,
            windowWidth: 800,
            windowHeight: 500);

        // 2. 150% DPI change (96 -> 144) + resolution change while preserving negative bounds:
        var (scaledLeft, scaledTop) = MainWindow.ComputeAdjustedPositionForResolutionChange(
            previousLeft: -960,
            previousTop: 200,
            previousScreenWidth: 3840,
            previousScreenHeight: 1080,
            previousDpiX: 96,
            previousDpiY: 96,
            screenLeft: -2560,
            screenTop: 0,
            screenWidth: 5120,
            screenHeight: 1440,
            currentDpiX: 144,
            currentDpiY: 144,
            windowWidth: 800,
            windowHeight: 500);

        // 3. Overflow on negative virtual top/left clamps cleanly to [screenLeft, screenLeft + screenWidth - windowWidth].
        var (clampedLeft, clampedTop) = MainWindow.ComputeAdjustedPositionForResolutionChange(
            previousLeft: 5000,
            previousTop: 5000,
            previousScreenWidth: 3840,
            previousScreenHeight: 1080,
            previousDpiX: 96,
            previousDpiY: 96,
            screenLeft: -1920,
            screenTop: -120,
            screenWidth: 3840,
            screenHeight: 1200,
            currentDpiX: 96,
            currentDpiY: 96,
            windowWidth: 800,
            windowHeight: 500);

        Assert.Multiple(() =>
        {
            Assert.That(preservedLeft, Is.EqualTo(-1200).Within(0.01));
            Assert.That(preservedTop, Is.EqualTo(280).Within(0.01));

            Assert.That(scaledLeft, Is.EqualTo(-1920).Within(0.01));
            Assert.That(scaledTop, Is.EqualTo(400).Within(0.01));

            Assert.That(clampedLeft, Is.EqualTo(1120).Within(0.01));
            Assert.That(clampedTop, Is.EqualTo(580).Within(0.01));
        });
    }

    [Test]
    public void SettingWindow_ClampWindowBoundsAndIsPositionValidInDip_HandleNegativeCoordsAnd150PercentDpi()
    {
        // Virtual desktop spanning negative left monitor (-1920, -120) + primary (3840x1200)
        var (inBoundsTop, inBoundsLeft) = SettingWindow.ClampWindowBounds(
            top: 100,
            left: -1400,
            virtualScreenTop: -120,
            virtualScreenLeft: -1920,
            virtualScreenHeight: 1200,
            virtualScreenWidth: 3840,
            windowHeight: 650,
            windowWidth: 900);

        var (maxClampedTop, maxClampedLeft) = SettingWindow.ClampWindowBounds(
            top: 5000,
            left: 5000,
            virtualScreenTop: -120,
            virtualScreenLeft: -1920,
            virtualScreenHeight: 1200,
            virtualScreenWidth: 3840,
            windowHeight: 650,
            windowWidth: 900);

        var (minClampedTop, minClampedLeft) = SettingWindow.ClampWindowBounds(
            top: -5000,
            left: -5000,
            virtualScreenTop: -120,
            virtualScreenLeft: -1920,
            virtualScreenHeight: 1200,
            virtualScreenWidth: 3840,
            windowHeight: 650,
            windowWidth: 900);

        // Two 2880x1620 physical monitors at 150% DPI => DIP areas [-1920, 0)x[0, 1080) and [0, 1920)x[0, 1080)
        Rect[] monitorsInPixels =
        [
            new Rect(-2880, 0, 2880, 1620),
            new Rect(0, 0, 2880, 1620)
        ];
        static Point PixelsToDip150(double x, double y) => new(x / 1.5, y / 1.5);

        Assert.Multiple(() =>
        {
            Assert.That(inBoundsTop, Is.EqualTo(100));
            Assert.That(inBoundsLeft, Is.EqualTo(-1400));

            Assert.That(maxClampedTop, Is.EqualTo(430));
            Assert.That(maxClampedLeft, Is.EqualTo(1020));

            Assert.That(minClampedTop, Is.EqualTo(-120));
            Assert.That(minClampedLeft, Is.EqualTo(-1920));

            Assert.That(SettingWindow.IsPositionValidInDip(300, -1200, monitorsInPixels, PixelsToDip150), Is.True,
                "Negative DIP coordinate on left secondary monitor at 150% DPI must be valid.");
            Assert.That(SettingWindow.IsPositionValidInDip(300, -2200, monitorsInPixels, PixelsToDip150), Is.False,
                "Out-of-bounds negative coordinate beyond DIP working area must be rejected.");
            Assert.That(SettingWindow.IsPositionValidInDip(900, 1800, monitorsInPixels, PixelsToDip150), Is.True,
                "Valid primary monitor DIP coordinate at 150% DPI must be valid.");
            Assert.That(SettingWindow.IsPositionValidInDip(900, 2000, monitorsInPixels, PixelsToDip150), Is.False,
                "Physical pixel coordinate outside 150% DPI DIP bounds must be rejected.");
        });
    }

    #endregion

    #region JsonRPCPluginBase ExecuteFlowLauncherAPI Positive Allowlist

    [Test]
    public void JsonRPCPluginBase_ExecuteFlowLauncherAPI_EnforcesPositiveAllowlistAndBlocksDangerousMethods()
    {
        var apiMock = new Mock<IPublicAPI>(MockBehavior.Strict);
        apiMock.Setup(a => a.ShowMsg("AllowTitle", "AllowSub", string.Empty));
        apiMock.Setup(a => a.ChangeQuery("hello", false));
        apiMock.Setup(a => a.FuzzySearch("fl", "Flow Launcher"))
            .Returns(new MatchResult(true, SearchPrecisionScore.Regular));
        apiMock.Setup(a => a.LogWarn(nameof(JsonRPCPluginBase), It.Is<string>(s => s.Contains("Blocked disallowed IPublicAPI method call")), It.IsAny<string>()));

        var plugin = new TestJsonRpcPlugin(new PluginInitContext
        {
            API = apiMock.Object,
            CurrentPluginMetadata = new PluginMetadata { ID = "test-rpc", Name = "TestJsonRpc" }
        });

        // 1. Allowlisted safe methods pass through.
        plugin.InvokeApi(nameof(IPublicAPI.ShowMsg), ["AllowTitle", "AllowSub", string.Empty]);
        plugin.InvokeApi(nameof(IPublicAPI.ChangeQuery), ["hello", false]);
        plugin.InvokeApi(nameof(IPublicAPI.FuzzySearch), ["fl", "Flow Launcher"]);

        apiMock.Verify(a => a.ShowMsg("AllowTitle", "AllowSub", string.Empty), Times.Once);
        apiMock.Verify(a => a.ChangeQuery("hello", false), Times.Once);
        apiMock.Verify(a => a.FuzzySearch("fl", "Flow Launcher"), Times.Once);

        // 2. High-risk / unlisted IPublicAPI methods must be blocked and logged.
        var blockedCalls = new (string Method, object[] Args)[]
        {
            (nameof(IPublicAPI.ShellRun), ["cmd.exe", "cmd.exe"]),
            (nameof(IPublicAPI.OpenUrl), ["https://example.com"]),
            (nameof(IPublicAPI.OpenWebUrl), [new Uri("https://example.com")]),
            (nameof(IPublicAPI.OpenAppUri), ["ms-settings:"]),
            (nameof(IPublicAPI.OpenDirectory), [@"C:\Windows"]),
            (nameof(IPublicAPI.UninstallPluginAsync), [new PluginMetadata { ID = "x" }, false]),
            ("InstallPluginAsync", [new UserPlugin { ID = "x" }, CancellationToken.None]),
            (nameof(IPublicAPI.InstallPlugin), [new UserPlugin { ID = "x" }, @"C:\x.zip"]),
            (nameof(IPublicAPI.UpdatePluginAsync), [new PluginMetadata { ID = "x" }, new UserPlugin { ID = "x" }, @"C:\x.zip"]),
            (nameof(IPublicAPI.RestartApp), Array.Empty<object>()),
            (nameof(IPublicAPI.ReloadAllPluginData), Array.Empty<object>()),
            (nameof(IPublicAPI.SaveAppAllSettings), Array.Empty<object>()),
            ("NonExistentMethod", Array.Empty<object>())
        };

        foreach (var (method, args) in blockedCalls)
        {
            plugin.InvokeApi(method, args);
        }

        apiMock.Verify(
            a => a.LogWarn(
                nameof(JsonRPCPluginBase),
                It.Is<string>(msg => msg.Contains("Blocked disallowed IPublicAPI method call")),
                It.IsAny<string>()),
            Times.Exactly(blockedCalls.Length));
        apiMock.VerifyNoOtherCalls();
    }

    private sealed class TestJsonRpcPlugin : JsonRPCPluginBase
    {
        public TestJsonRpcPlugin(PluginInitContext context)
        {
            Context = context;
        }

        public void InvokeApi(string method, object[] parameters) => ExecuteFlowLauncherAPI(method, parameters);

        public override List<Result> LoadContextMenus(Result selectedResult) => [];
        protected override Task<bool> ExecuteResultAsync(JsonRPCResult result) => Task.FromResult(true);
        public override Task<List<Result>> QueryAsync(Query query, CancellationToken token) => Task.FromResult(new List<Result>());
    }

    #endregion

    #region Explorer PreviewPanel Adaptive Media, 64KB Text Preview & Loading State

    [Test]
    public async Task PreviewPanel_SyncLoadingState_AdaptiveMediaSizing_And64KbUtf8TextPreviewAsync()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-preview-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var pngFile = Path.Combine(tempDir, "photo.png");
        var codeFile = Path.Combine(tempDir, "sample.cs");
        var jsonFile = Path.Combine(tempDir, "config.json");
        var mdFile = Path.Combine(tempDir, "readme.md");
        var largeUtf8File = Path.Combine(tempDir, "large.txt");
        var binaryTxtFile = Path.Combine(tempDir, "binary.txt");
        var exeFile = Path.Combine(tempDir, "app.exe");

        try
        {
            File.WriteAllBytes(pngFile, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
            File.WriteAllText(codeFile, "public class Demo { int Value => 42; }", new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            File.WriteAllText(jsonFile, "{\"name\":\"flow\",\"ok\":true}", Encoding.UTF8);
            File.WriteAllText(mdFile, "# Heading\n\nBody text", Encoding.UTF8);
            File.WriteAllBytes(exeFile, [0x4D, 0x5A]);

            // Create > 64 KB multi-byte UTF-8 file (each '中' is 3 bytes in UTF-8, testing boundary trimming)
            var largeContent = new string('中', 25_000); // 75,000 bytes > 65,536
            File.WriteAllText(largeUtf8File, largeContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));

            // Binary file disguised as .txt containing NUL byte
            File.WriteAllBytes(binaryTxtFile, [0x48, 0x65, 0x6C, 0x6C, 0x6F, 0x00, 0x57, 0x6F, 0x72, 0x6C, 0x64]);

            // 1. <= 64 KB text/code/JSON/MD preview & binary NUL rejection
            var codeSnippet = await PreviewPanel.ReadTextPreviewSnippetAsync(codeFile, CancellationToken.None).ConfigureAwait(false);
            var jsonSnippet = await PreviewPanel.ReadTextPreviewSnippetAsync(jsonFile, CancellationToken.None).ConfigureAwait(false);
            var mdSnippet = await PreviewPanel.ReadTextPreviewSnippetAsync(mdFile, CancellationToken.None).ConfigureAwait(false);
            var largeSnippet = await PreviewPanel.ReadTextPreviewSnippetAsync(largeUtf8File, CancellationToken.None).ConfigureAwait(false);
            var binarySnippet = await PreviewPanel.ReadTextPreviewSnippetAsync(binaryTxtFile, CancellationToken.None).ConfigureAwait(false);

            Assert.Multiple(() =>
            {
                Assert.That(codeSnippet, Is.EqualTo("public class Demo { int Value => 42; }"), "UTF-8 BOM must be stripped cleanly.");
                Assert.That(jsonSnippet, Is.EqualTo("{\"name\":\"flow\",\"ok\":true}"));
                Assert.That(mdSnippet, Is.EqualTo("# Heading\n\nBody text"));
                Assert.That(largeSnippet, Is.Not.Null);
                Assert.That(largeSnippet!, Does.EndWith("\n…"));
                Assert.That(largeSnippet!, Does.Not.Contain("\uFFFD"), "64KB UTF-8 truncation must not split a multi-byte character.");
                var bodyOnly = largeSnippet![..^2];
                Assert.That(Encoding.UTF8.GetByteCount(bodyOnly), Is.LessThanOrEqualTo(PreviewPanel.MaxTextPreviewBytes));
                Assert.That(binarySnippet, Is.Null, "Files containing NUL bytes must be rejected from text preview.");
            });

            // 2. Synchronous loading state & adaptive media Image sizing via WPF Dispatcher
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var settings = new ExplorerSettings();
                var panel = new PreviewPanel(settings, pngFile, ResultType.File);
                var hostWindow = new Window
                {
                    Width = 400,
                    Height = 400,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    Content = panel
                };

                try
                {
                    hostWindow.Show();
                    hostWindow.UpdateLayout();

                    // Synchronous initial state immediately after Bind (before 50ms debounce fires)
                    var expectedLoading = PreviewPanel.GetLoadingText();
                    var previewImg = FindFirstVisualChild<Image>(panel, static img => img.StretchDirection == StretchDirection.DownOnly);

                    Assert.Multiple(() =>
                    {
                        Assert.That(panel.FileSize, Is.EqualTo(expectedLoading),
                            "Initial synchronous FileSize must show localized loading state instead of flashing Unknown.");
                        Assert.That(panel.IsMediaPreview, Is.True);
                        Assert.That(previewImg, Is.Not.Null);
                        Assert.That(previewImg!.MaxWidth, Is.EqualTo(double.PositiveInfinity),
                            "Media preview Image must expand adaptively to container width (not locked to 96px).");
                        Assert.That(previewImg.MaxHeight, Is.EqualTo(280));
                        Assert.That(previewImg.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Stretch));
                    });

                    // Re-bind to non-media executable -> reverts to 96x96 centered icon
                    var nonMediaPanel = new PreviewPanel(settings, exeFile, ResultType.File);
                    hostWindow.Content = nonMediaPanel;
                    hostWindow.UpdateLayout();
                    var nonMediaImg = FindFirstVisualChild<Image>(nonMediaPanel, static img => img.StretchDirection == StretchDirection.DownOnly);

                    Assert.Multiple(() =>
                    {
                        Assert.That(nonMediaPanel.IsMediaPreview, Is.False);
                        Assert.That(nonMediaImg, Is.Not.Null);
                        Assert.That(nonMediaImg!.MaxWidth, Is.EqualTo(96));
                        Assert.That(nonMediaImg.MaxHeight, Is.EqualTo(96));
                        Assert.That(nonMediaImg.HorizontalAlignment, Is.EqualTo(HorizontalAlignment.Center));
                    });

                    nonMediaPanel.Unbind();
                    panel.Unbind();
                }
                finally
                {
                    PreviewPanel.ResetHostForTests();
                    hostWindow.Close();
                }
            });
#pragma warning restore VSTHRD001
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, true); } catch { }
            }
        }
    }

    #endregion

    #region GlobalHotkey Conditional Hook & UserSelectedRecord Bounded Capacity

    [Test]
    public void GlobalHotkey_ConditionalHookLifecycle_OnlyInstalledWhileCallbackRegistered()
    {
        var previousHookCallback = GlobalHotkey.hookedKeyboardCallback;
        GlobalHotkey.DisposeHook();

        try
        {
            Assert.That(GlobalHotkey.IsHookInstalled, Is.False,
                "WH_KEYBOARD_LL must NOT be installed at startup when no global keyboard callback is registered.");

            var settings = new Settings();
            var mainVm = (MainViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
            var api = new PublicAPIInstance(settings, mainVm);

            Assert.That(GlobalHotkey.IsHookInstalled, Is.False,
                "Constructing PublicAPIInstance alone must not install WH_KEYBOARD_LL.");

            Func<int, int, SpecialKeyState, bool> callback = static (_, _, _) => true;
            api.RegisterGlobalKeyboardCallback(callback);

            Assert.Multiple(() =>
            {
                Assert.That(GlobalHotkey.IsHookInstalled, Is.True,
                    "RegisterGlobalKeyboardCallback must install WH_KEYBOARD_LL.");
                Assert.That(GlobalHotkey.hookedKeyboardCallback, Is.Not.Null);
            });

            api.RemoveGlobalKeyboardCallback(callback);

            Assert.Multiple(() =>
            {
                Assert.That(GlobalHotkey.IsHookInstalled, Is.False,
                    "RemoveGlobalKeyboardCallback when last handler is removed must uninstall WH_KEYBOARD_LL.");
                Assert.That(GlobalHotkey.hookedKeyboardCallback, Is.Null);
            });
        }
        finally
        {
            GlobalHotkey.DisposeHook();
            GlobalHotkey.hookedKeyboardCallback = previousHookCallback;
        }
    }

    [Test]
    public void ShellPlugin_ReplaceWinR_ConditionallyInstallsAndUninstallsGlobalHook()
    {
        var previousHookCallback = GlobalHotkey.hookedKeyboardCallback;
        var previousShellContext = Flow.Launcher.Plugin.Shell.Main.Context;
        GlobalHotkey.DisposeHook();

        var shellSettings = new Flow.Launcher.Plugin.Shell.Settings { ReplaceWinR = false };
        var appSettings = new Settings();
        var mainVm = (MainViewModel)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        var realApi = new PublicAPIInstance(appSettings, mainVm);

        var apiMock = new Mock<IPublicAPI>();
        apiMock.Setup(a => a.LoadSettingJsonStorage<Flow.Launcher.Plugin.Shell.Settings>()).Returns(shellSettings);
        apiMock.Setup(a => a.RegisterGlobalKeyboardCallback(It.IsAny<Func<int, int, SpecialKeyState, bool>>()))
            .Callback<Func<int, int, SpecialKeyState, bool>>(cb => realApi.RegisterGlobalKeyboardCallback(cb));
        apiMock.Setup(a => a.RemoveGlobalKeyboardCallback(It.IsAny<Func<int, int, SpecialKeyState, bool>>()))
            .Callback<Func<int, int, SpecialKeyState, bool>>(cb => realApi.RemoveGlobalKeyboardCallback(cb));

        var shellPlugin = new Flow.Launcher.Plugin.Shell.Main();

        try
        {
            shellPlugin.Init(new PluginInitContext
            {
                API = apiMock.Object,
                CurrentPluginMetadata = new PluginMetadata
                {
                    ID = "D409510CD0D2481F853690A07E6DC426",
                    Name = "Shell",
                    Disabled = false
                }
            });

            Assert.That(GlobalHotkey.IsHookInstalled, Is.False,
                "Shell.Init with ReplaceWinR == false must NOT install WH_KEYBOARD_LL.");

            shellSettings.ReplaceWinR = true;
            Assert.That(GlobalHotkey.IsHookInstalled, Is.True,
                "Setting Shell.Settings.ReplaceWinR = true must install WH_KEYBOARD_LL.");

            shellSettings.ReplaceWinR = false;
            Assert.That(GlobalHotkey.IsHookInstalled, Is.False,
                "Setting Shell.Settings.ReplaceWinR = false must uninstall WH_KEYBOARD_LL.");

            shellSettings.ReplaceWinR = true;
            Assert.That(GlobalHotkey.IsHookInstalled, Is.True);

            shellPlugin.Dispose();
            Assert.That(GlobalHotkey.IsHookInstalled, Is.False,
                "Disposing Shell plugin must uninstall WH_KEYBOARD_LL.");
        }
        finally
        {
            shellPlugin.Dispose();
            typeof(Flow.Launcher.Plugin.Shell.Main)
                .GetProperty(nameof(Flow.Launcher.Plugin.Shell.Main.Context), BindingFlags.Static | BindingFlags.NonPublic)!
                .SetValue(null, previousShellContext);
            GlobalHotkey.DisposeHook();
            GlobalHotkey.hookedKeyboardCallback = previousHookCallback;
        }
    }

    [Test]
    public void UserSelectedRecord_BoundedCapacity_EvictsLowFrequencyEntries()
    {
        var record = new UserSelectedRecord();

        // Seed a frequently selected item (count = 10) that must survive low-frequency eviction.
        var frequent = new Result
        {
            Title = "FrequentApp",
            SubTitle = @"C:\Apps\Frequent.exe",
            OriginQuery = new Query { ActionKeyword = string.Empty, Search = "freq" }
        };
        for (var i = 0; i < 10; i++)
        {
            record.Add(frequent);
        }

        // Insert 3,000 unique results (6,000 keys > MaxCapacity 4,096).
        for (var i = 0; i < 3000; i++)
        {
            record.Add(new Result
            {
                Title = $"UniqueItem-{i}",
                SubTitle = $@"C:\Items\item_{i}.exe",
                OriginQuery = new Query { ActionKeyword = string.Empty, Search = $"q{i}" }
            });
        }

        Assert.Multiple(() =>
        {
            Assert.That(record.recordsWithQuery.Count, Is.LessThanOrEqualTo(UserSelectedRecord.MaxCapacity),
                $"UserSelectedRecord must remain bounded at <= {UserSelectedRecord.MaxCapacity}.");
            Assert.That(record.GetSelectedCount(frequent), Is.GreaterThanOrEqualTo(60),
                "High-frequency selections must be preserved when low-frequency entries are evicted.");
        });
    }

    #endregion

    #region Theme Preloaded Sealed-Style Mutation Regression

    [Test]
    public async Task Theme_PreloadedDictionaryWithBoundWindow_ChangeThemeMutatesSealedStylesWithoutThrowingAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
        await application.Dispatcher.InvokeAsync(() =>
        {
            var savedResources = application.Resources;
            var savedWindow = application.MainWindow;
            var savedShutdownMode = application.ShutdownMode;
            var portableDirectoryExisted = Directory.Exists(DataLocation.PortableDataPath);
            Window window = null;

            try
            {
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Directory.CreateDirectory(DataLocation.PortableDataPath);

                var themesDir = Path.Combine(Constant.ProgramDirectory, "Themes");
                var basePath = Path.Combine(themesDir, "Base.xaml");
                var win11LightPath = Path.Combine(themesDir, "Win11Light.xaml");
                Assert.That(File.Exists(basePath), Is.True, $"Missing Base.xaml at {basePath}");
                Assert.That(File.Exists(win11LightPath), Is.True, $"Missing Win11Light.xaml at {win11LightPath}");

                var root = new ResourceDictionary();
                application.Resources = root;

                root.MergedDictionaries.Add(new iNKORE.UI.WPF.Modern.ThemeResources());
                root.MergedDictionaries.Add(new iNKORE.UI.WPF.Modern.Controls.XamlControlsResources());
                root.MergedDictionaries.Add(new ResourceDictionary
                {
                    Source = new Uri("pack://application:,,,/Flow.Launcher;component/Resources/Light.xaml", UriKind.Absolute)
                });
                if (application.TryFindResource("SystemAccentColorLight1Brush") == null)
                {
                    root["SystemAccentColorLight1Brush"] = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
                }
                if (application.TryFindResource("ContentControlThemeFontFamily") == null)
                {
                    root["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI");
                }

                ResourceDictionary preloadedDict;
                try
                {
                    preloadedDict = new ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/Themes/Win11Light.xaml", UriKind.Absolute)
                    };
                }
                catch
                {
                    var baseUri = new Uri(basePath, UriKind.Absolute).AbsoluteUri;
                    var xaml = File.ReadAllText(win11LightPath)
                        .Replace("pack://application:,,,/Themes/Base.xaml", baseUri, StringComparison.Ordinal);
                    preloadedDict = (ResourceDictionary)XamlReader.Parse(xaml);
                    typeof(ResourceDictionary)
                        .GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .SetValue(preloadedDict, new Uri("pack://application:,,,/Themes/Win11Light.xaml", UriKind.Absolute));
                }

                root.MergedDictionaries.Add(preloadedDict);

                // Bind a live Window and TextBox via DynamicResource so WPF seals the preloaded styles.
                var queryBox = new TextBox();
                queryBox.SetResourceReference(FrameworkElement.StyleProperty, "QueryBoxStyle");
                var rootBorder = new Border { Child = queryBox };
                rootBorder.SetResourceReference(FrameworkElement.StyleProperty, "WindowBorderStyle");

                window = new Window
                {
                    Left = -10000,
                    Top = -10000,
                    Width = 500,
                    Height = 120,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    Content = rootBorder
                };
                window.SetResourceReference(FrameworkElement.StyleProperty, "WindowStyle");
                application.MainWindow = window;

                window.Show();
                window.UpdateLayout();

                Assert.Multiple(() =>
                {
                    Assert.That(((Style)preloadedDict["QueryBoxStyle"]).IsSealed, Is.True,
                        "Live TextBox binding must seal preloaded QueryBoxStyle before ChangeTheme.");
                    Assert.That(((Style)preloadedDict["WindowStyle"]).IsSealed, Is.True,
                        "Live Window binding must seal preloaded WindowStyle before ChangeTheme.");
                });

                var settings = new Settings
                {
                    Theme = "Win11Light",
                    ColorScheme = "Light",
                    BackdropType = BackdropTypes.None,
                    UseDropShadowEffect = false
                };
                var theme = new Theme(Mock.Of<IPublicAPI>(), settings);
                theme.ResetThemeDictionaryLoadCount();

                var changed = theme.ChangeTheme("Win11Light");
                application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

                Assert.Multiple(() =>
                {
                    Assert.That(changed, Is.True,
                        "ChangeTheme(\"Win11Light\") must succeed when reusing a live sealed preloaded dictionary.");
                    Assert.That(theme.ThemeDictionaryLoadCount, Is.EqualTo(0),
                        "Preloaded built-in theme dictionary must be reused with zero extra XAML parses.");
                    Assert.That(application.Resources["MainWindowBorderStyle"], Is.InstanceOf<Style>());
                    Assert.That(application.Resources["PreviewWindowBorderStyle"], Is.InstanceOf<Style>());
                });
            }
            finally
            {
                window?.Close();
                application.Resources = savedResources;
                application.MainWindow = savedWindow;
                application.ShutdownMode = savedShutdownMode;
                if (!portableDirectoryExisted && Directory.Exists(DataLocation.PortableDataPath))
                {
                    try { Directory.Delete(DataLocation.PortableDataPath, true); } catch { }
                }
            }
        });
#pragma warning restore VSTHRD001
    }

    [Test]
    [Apartment(ApartmentState.STA)]
    public void Win32Helper_DwmSetCaptionColorNone_AppliesOnWindows11()
    {
        var window = new Window
        {
            Left = -10000,
            Top = -10000,
            Width = 200,
            Height = 80,
            WindowStyle = WindowStyle.None,
            ShowInTaskbar = false,
            ShowActivated = false
        };

        try
        {
            window.Show();
            var applied = Win32Helper.DWMSetCaptionColorNoneForWindow(window);

            if (Win32Helper.IsWindows11())
            {
                Assert.That(applied, Is.True, "Expected DWMSetCaptionColorNoneForWindow to succeed on Windows 11.");

                var hwnd = new WindowInteropHelper(window).Handle;
                var hr = DwmGetWindowAttribute(hwnd, 35, out uint captionColor, sizeof(uint));
                if (hr == 0)
                {
                    Assert.That(captionColor, Is.EqualTo(0xFFFFFFFEu),
                        $"Expected DWMWA_CAPTION_COLOR to be DWMWA_COLOR_NONE (0xFFFFFFFE), got 0x{captionColor:X8}.");
                }
                else
                {
                    TestContext.WriteLine($"DwmGetWindowAttribute(DWMWA_CAPTION_COLOR) returned HRESULT 0x{hr:X8} on this OS build; skipping readback value assertion.");
                }
            }
            else
            {
                Assert.That(applied, Is.False, "Expected DWMSetCaptionColorNoneForWindow to safely no-op on non-Windows-11.");
            }
        }
        finally
        {
            if (window.IsLoaded)
                window.Close();
        }
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out uint pvAttribute, int cbAttribute);

    #endregion

    private static T FindFirstVisualChild<T>(DependencyObject parent, Func<T, bool> predicate = null) where T : DependencyObject
    {
        if (parent == null)
            return null;

        var count = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T typed && (predicate == null || predicate(typed)))
                return typed;

            var nested = FindFirstVisualChild(child, predicate);
            if (nested != null)
                return nested;
        }

        return null;
    }

    private static Task<Application> GetApplicationAsync()
    {
        var current = Application.Current;
        if (current != null)
        {
            if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished ||
                !current.Dispatcher.Thread.IsAlive)
            {
                throw new InvalidOperationException(
                    "The existing WPF application dispatcher is unavailable. Run the tests in a fresh process.");
            }

            return Task.FromResult(current);
        }

        var ready = new TaskCompletionSource<Application>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ready.SetResult(application);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }
}
