using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using Flow.Launcher.Core.Resource;
using Flow.Launcher.Helper;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using iNKORE.UI.WPF.Modern;
using Moq;
using NUnit.Framework;

namespace Flow.Launcher.Test;

[TestFixture]
[NonParallelizable]
public class ThemePreviewTest
{
    [Test]
    [Repeat(2)]
    public async Task PreviewUsesSelectedThemeRegardlessOfPreviousBorderStyleAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001 // This test uses a WPF dispatcher, not a Visual Studio main thread.
        await application.Dispatcher.InvokeAsync(() => VerifyPreviews(application));
#pragma warning restore VSTHRD001
        Assert.That(application.Dispatcher.HasShutdownStarted, Is.False);
    }

    [Test]
    public async Task CachedThemeDictionary_ReusedAcrossShadowBlurAndRefreshWithZeroExtraParsesAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
        await application.Dispatcher.InvokeAsync(async () =>
        {
            var savedResources = application.Resources;
            var savedWindow = application.MainWindow;
            var savedShutdownMode = application.ShutdownMode;
            var directory = Path.Combine(Path.GetTempPath(), $"fl-theme-cache-{Guid.NewGuid():N}");
            var portableDirectoryExisted = Directory.Exists(DataLocation.PortableDataPath);
            Directory.CreateDirectory(directory);
            Directory.CreateDirectory(DataLocation.PortableDataPath);
            var window = new Window();

            try
            {
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                application.Resources = new ResourceDictionary();
                application.MainWindow = window;

                File.WriteAllText(Path.Combine(directory, "CacheSolid.xaml"), """
                    <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                                        xmlns:system="clr-namespace:System;assembly=mscorlib">
                        <system:Boolean x:Key="ThemeBlurEnabled">False</system:Boolean>
                        <Color x:Key="LightBG">#FFEEEEEE</Color>
                        <Color x:Key="DarkBG">#FF222222</Color>
                        <Style x:Key="WindowStyle" TargetType="Window" />
                        <Style x:Key="WindowBorderStyle" TargetType="Border">
                            <Setter Property="BorderThickness" Value="1" />
                            <Setter Property="CornerRadius" Value="6" />
                            <Setter Property="Margin" Value="8" />
                            <Setter Property="Background" Value="#FFEEEEEE" />
                        </Style>
                    </ResourceDictionary>
                    """);

                var settings = new Settings { ColorScheme = "Light", UseDropShadowEffect = false, BackdropType = BackdropTypes.None };
                var theme = new Theme(Mock.Of<IPublicAPI>(), settings);
                var directories = (List<string>)typeof(Theme)
                    .GetField("_themeDirectories", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(theme);
                directories.Insert(0, directory);

                theme.ResetThemeDictionaryLoadCount();
                Assert.That(theme.ChangeTheme("CacheSolid"), Is.True);
                application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);
                Assert.That(theme.ThemeDictionaryLoadCount, Is.EqualTo(1));

                theme.ResetThemeDictionaryLoadCount();
                await theme.RefreshFrameAsync();
                theme.AddDropShadowEffectToCurrentTheme();
                var borderWithShadow = new Border { Style = (Style)application.Resources["WindowBorderStyle"] };
                theme.AddDropShadowEffectToCurrentTheme();
                var borderWithShadowAgain = new Border { Style = (Style)application.Resources["WindowBorderStyle"] };
                theme.RemoveDropShadowEffectFromCurrentTheme();
                var borderNoShadow = new Border { Style = (Style)application.Resources["WindowBorderStyle"] };
                await theme.SetBlurForWindowAsync();

                Assert.Multiple(() =>
                {
                    Assert.That(theme.ThemeDictionaryLoadCount, Is.EqualTo(0), "Cached theme dictionary must be reused with zero disk parses.");
                    Assert.That(borderWithShadow.Margin, Is.EqualTo(new Thickness(40)));
                    Assert.That(borderWithShadowAgain.Margin, Is.EqualTo(new Thickness(40)), "Repeated shadow apply must not drift margin.");
                    Assert.That(borderNoShadow.Margin, Is.EqualTo(new Thickness(8)));
                });
            }
            finally
            {
                window.Close();
                application.Resources = savedResources;
                application.MainWindow = savedWindow;
                application.ShutdownMode = savedShutdownMode;
                if (Directory.Exists(directory)) Directory.Delete(directory, true);
                if (!portableDirectoryExisted && Directory.Exists(DataLocation.PortableDataPath))
                    Directory.Delete(DataLocation.PortableDataPath, true);
            }
        }).Task.Unwrap();
#pragma warning restore VSTHRD001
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
        // WPF permits only one Application creation per AppDomain, even after shutdown.
        // Keep its STA dispatcher alive so repeated tests can reuse the same application.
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
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    private static void VerifyPreviews(Application application)
    {
        var savedResources = application.Resources;
        var savedWindow = application.MainWindow;
        var savedShutdownMode = application.ShutdownMode;
        var directory = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var portableDirectoryExisted = Directory.Exists(DataLocation.PortableDataPath);
        Directory.CreateDirectory(directory);
        Directory.CreateDirectory(DataLocation.PortableDataPath);
        var window = new Window();

        try
        {
            application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            application.Resources = new ResourceDictionary();
            application.MainWindow = window;
            var settings = new Settings { ColorScheme = "Light" };
            var theme = new Theme(Mock.Of<IPublicAPI>(), settings);
            var directories = (List<string>)typeof(Theme)
                .GetField("_themeDirectories", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(theme);
            directories.Insert(0, directory);
            var colorize = typeof(Theme).GetMethod("ColorizeWindow", BindingFlags.Instance | BindingFlags.NonPublic);

            foreach (var name in new[] { "A", "B", "C" })
            {
                var size = name[0] - 'A' + 1;
                File.WriteAllText(Path.Combine(directory, name + ".xaml"), $$"""
                    <ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml">
                        <Color x:Key="LightBG">#40123456</Color>
                        <Color x:Key="DarkBG">#80765432</Color>
                        <Style x:Key="BaseBorder" TargetType="Border">
                            <Setter Property="Padding" Value="{{size}}" />
                        </Style>
                        <Style x:Key="WindowBorderStyle" TargetType="Border" BasedOn="{StaticResource BaseBorder}">
                            <Setter Property="BorderThickness" Value="{{size}}" />
                            <Setter Property="CornerRadius" Value="{{size * 3}}" />
                            <Setter Property="Margin" Value="{{size * 2}}" />
                            <Setter Property="BorderBrush" Value="Red" />
                            <Setter Property="Background" Value="#40123456" />
                        </Style>
                    </ResourceDictionary>
                    """);
            }

            foreach (var blur in new[] { false, true })
            foreach (var shadow in new[] { false, true })
            foreach (var scheme in new[] { "Light", "Dark" })
            {
                settings.ColorScheme = scheme;
                typeof(Theme).GetProperty(nameof(Theme.BlurEnabled)).SetValue(theme, blur);
                InstallPreviousStyle("C");
                // Includes A -> B -> A and B after A, C, and B itself.
                foreach (var name in new[] { "A", "B", "A", "C", "B", "B" })
                {
                    var previousStyle = application.Resources["WindowBorderStyle"];
                    colorize.Invoke(theme, new object[] { name, BackdropTypes.None });
                    var preview = new Border { Style = (Style)application.Resources["PreviewWindowBorderStyle"] };
                    var size = name[0] - 'A' + 1;
                    Assert.Multiple(() =>
                    {
                        Assert.That(preview.BorderThickness, Is.EqualTo(new Thickness(blur ? 1 : size)), name);
                        Assert.That(preview.CornerRadius, Is.EqualTo(new CornerRadius(blur ? 5 : size * 3)), name);
                        Assert.That(preview.Margin, Is.EqualTo(new Thickness(size * 2)), name);
                        Assert.That(preview.Padding, Is.EqualTo(new Thickness(size)), name);
                        Assert.That(((SolidColorBrush)preview.BorderBrush).Color, Is.EqualTo(Colors.Red), name);
                        Assert.That(preview.Effect, Is.Null, name);
                        Assert.That(application.Resources["WindowBorderStyle"], Is.SameAs(previousStyle));
                        Assert.That(((SolidColorBrush)preview.Background).Color,
                            Is.EqualTo((Color)ColorConverter.ConvertFromString(scheme == "Light" ? "#FF123456" : "#FF765432")), name);
                    });

                    InstallPreviousStyle(name);
                }

                // Model the global style installed after preview generation, including a runtime shadow override.
                void InstallPreviousStyle(string name)
                {
                    var selected = new ResourceDictionary { Source = new Uri(Path.Combine(directory, name + ".xaml")) };
                    var currentStyle = (Style)selected["WindowBorderStyle"];
                    if (shadow)
                    {
                        currentStyle.Setters.Add(new Setter(UIElement.EffectProperty, new DropShadowEffect()));
                        currentStyle.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(32)));
                    }
                    application.Resources["WindowBorderStyle"] = currentStyle;
                }
            }
        }
        finally
        {
            window.Close();
            application.Resources = savedResources;
            application.MainWindow = savedWindow;
            application.ShutdownMode = savedShutdownMode;
            Directory.Delete(directory, true);
            if (!portableDirectoryExisted)
                Directory.Delete(DataLocation.PortableDataPath, true);
        }
    }

    [Test]
    public void ThemeColorSchemeHelper_ResolveApplicationTheme_RespectsExplicitAndSystemSchemes()
    {
        Assert.Multiple(() =>
        {
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(Constant.Light, () => true), Is.EqualTo(ApplicationTheme.Light));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(Constant.Light, () => false), Is.EqualTo(ApplicationTheme.Light));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme("light", () => true), Is.EqualTo(ApplicationTheme.Light));

            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(Constant.Dark, () => false), Is.EqualTo(ApplicationTheme.Dark));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(Constant.Dark, () => true), Is.EqualTo(ApplicationTheme.Dark));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme("dark", () => false), Is.EqualTo(ApplicationTheme.Dark));

            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(Constant.System, () => true), Is.EqualTo(ApplicationTheme.Dark));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(Constant.System, () => false), Is.EqualTo(ApplicationTheme.Light));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(string.Empty, () => true), Is.EqualTo(ApplicationTheme.Dark));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(string.Empty, () => false), Is.EqualTo(ApplicationTheme.Light));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(null, () => true), Is.EqualTo(ApplicationTheme.Dark));
            Assert.That(ThemeColorSchemeHelper.ResolveApplicationTheme(null, () => false), Is.EqualTo(ApplicationTheme.Light));
        });
    }

    [Test]
    public void MainWindow_IsImmersiveColorSetChange_RecognizesThemeBroadcast()
    {
        var exactPtr = Marshal.StringToHGlobalUni("ImmersiveColorSet");
        var lowerPtr = Marshal.StringToHGlobalUni("immersivecolorset");
        var otherPtr = Marshal.StringToHGlobalUni("Environment");
        try
        {
            Assert.Multiple(() =>
            {
                Assert.That(MainWindow.IsImmersiveColorSetChange(IntPtr.Zero), Is.True);
                Assert.That(MainWindow.IsImmersiveColorSetChange(exactPtr), Is.True);
                Assert.That(MainWindow.IsImmersiveColorSetChange(lowerPtr), Is.True);
                Assert.That(MainWindow.IsImmersiveColorSetChange(otherPtr), Is.False);
            });
        }
        finally
        {
            Marshal.FreeHGlobal(exactPtr);
            Marshal.FreeHGlobal(lowerPtr);
            Marshal.FreeHGlobal(otherPtr);
        }
    }

    [Test]
    public async Task Win11Light_SystemDarkAndLightSwitch_UpdatesThemeResourcesAndSelectedBackgroundAsync()
    {
        var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
        await application.Dispatcher.InvokeAsync(async () =>
        {
            var savedResources = application.Resources;
            var savedWindow = application.MainWindow;
            var savedShutdownMode = application.ShutdownMode;
            var savedAppTheme = ThemeManager.Current.ApplicationTheme;
            var currentField = typeof(ThemeResources).GetField("_current", BindingFlags.Static | BindingFlags.NonPublic);
            var savedThemeResourcesCurrent = currentField?.GetValue(null);
            var portableDirectoryExisted = Directory.Exists(DataLocation.PortableDataPath);
            Window window = null;

            try
            {
                // Isolate from any prior test's ThemeResources singleton in the same process.
                currentField?.SetValue(null, null);
                application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                Directory.CreateDirectory(DataLocation.PortableDataPath);

                var repoRoot = FindRepoRootFromTestDir();
                var lightPath = Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Light.xaml");
                var darkPath = Path.Combine(repoRoot, "Flow.Launcher", "Resources", "Dark.xaml");
                var themesDir = Path.Combine(Constant.ProgramDirectory, "Themes");
                var basePath = Path.Combine(themesDir, "Base.xaml");
                var win11LightPath = Path.Combine(themesDir, "Win11Light.xaml");

                var lightUri = System.Security.SecurityElement.Escape(new Uri(lightPath, UriKind.Absolute).AbsoluteUri);
                var darkUri = System.Security.SecurityElement.Escape(new Uri(darkPath, UriKind.Absolute).AbsoluteUri);
                var themeResourcesHost = (ResourceDictionary)XamlReader.Parse($"""
                    <ResourceDictionary
                        xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                        xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                        xmlns:ui="http://schemas.inkore.net/lib/ui/wpf/modern">
                        <ResourceDictionary.MergedDictionaries>
                            <ui:ThemeResources>
                                <ui:ThemeResources.ThemeDictionaries>
                                    <ResourceDictionary x:Key="Light" ui:ThemeDictionary.Key="Light">
                                        <ResourceDictionary.MergedDictionaries>
                                            <ResourceDictionary Source="{lightUri}" />
                                        </ResourceDictionary.MergedDictionaries>
                                    </ResourceDictionary>
                                    <ResourceDictionary x:Key="Dark" ui:ThemeDictionary.Key="Dark">
                                        <ResourceDictionary.MergedDictionaries>
                                            <ResourceDictionary Source="{darkUri}" />
                                        </ResourceDictionary.MergedDictionaries>
                                    </ResourceDictionary>
                                </ui:ThemeResources.ThemeDictionaries>
                            </ui:ThemeResources>
                        </ResourceDictionary.MergedDictionaries>
                    </ResourceDictionary>
                    """);

                // Simulate App.xaml startup defaulting to Light before preloading Win11Light.xaml
                ThemeManager.Current.ApplicationTheme = ApplicationTheme.Light;

                var root = new ResourceDictionary();
                application.Resources = root;
                root.MergedDictionaries.Add(themeResourcesHost);
                root.MergedDictionaries.Add(new iNKORE.UI.WPF.Modern.Controls.XamlControlsResources());
                if (application.TryFindResource("SystemAccentColorLight1Brush") == null)
                {
                    root["SystemAccentColorLight1Brush"] = new SolidColorBrush(Color.FromRgb(0x00, 0x78, 0xD4));
                }
                if (application.TryFindResource("ContentControlThemeFontFamily") == null)
                {
                    root["ContentControlThemeFontFamily"] = new FontFamily("Segoe UI");
                }

                var preloadedWin11 = LoadWin11LightDictionary(win11LightPath, basePath);
                root.MergedDictionaries.Add(preloadedWin11);

                window = new Window
                {
                    Left = -10000,
                    Top = -10000,
                    Width = 400,
                    Height = 100,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None
                };
                application.MainWindow = window;
                window.Show();

                var settings = new Settings
                {
                    Theme = "Win11Light",
                    ColorScheme = Constant.System,
                    BackdropType = BackdropTypes.None,
                    UseDropShadowEffect = false
                };
                var theme = new Theme(Mock.Of<IPublicAPI>(), settings);

                // Switch to System Dark
                ThemeColorSchemeHelper.Apply(Constant.System, () => true);
                Assert.That(theme.ChangeTheme("Win11Light"), Is.True);
                application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

                Assert.Multiple(() =>
                {
                    Assert.That(ThemeManager.Current.ActualApplicationTheme, Is.EqualTo(ApplicationTheme.Dark));
                    Assert.That(GetResourceColor(application, "Color05B"), Is.EqualTo(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
                    Assert.That(GetResourceColor(application, "TextPrimaryBrush"), Is.EqualTo(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
                    Assert.That(GetResourceColor(application, "HistoryCommandForeground"), Is.EqualTo(Color.FromArgb(0xFF, 0x8C, 0xCB, 0xFF)));
                    Assert.That(GetResourceColor(application, "ItemTitleSelectedForeground"), Is.EqualTo(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)));
                    Assert.That(GetResourceColor(application, "ItemSelectedBackgroundColor"), Is.EqualTo(Color.FromArgb(0xCC, 0x38, 0x3A, 0x40)));
                });

                // Switch to System Light
                ThemeColorSchemeHelper.Apply(Constant.System, () => false);
                await theme.RefreshFrameAsync();
                application.Dispatcher.Invoke(static () => { }, DispatcherPriority.ContextIdle);

                Assert.Multiple(() =>
                {
                    Assert.That(ThemeManager.Current.ActualApplicationTheme, Is.EqualTo(ApplicationTheme.Light));
                    Assert.That(GetResourceColor(application, "Color05B"), Is.EqualTo(Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B)));
                    Assert.That(GetResourceColor(application, "ItemTitleSelectedForeground"), Is.EqualTo(Color.FromArgb(0xFF, 0x1B, 0x1B, 0x1B)));
                    Assert.That(GetResourceColor(application, "ItemSelectedBackgroundColor"), Is.EqualTo(Color.FromArgb(0xDC, 0xE4, 0xE7, 0xEC)));
                });
            }
            finally
            {
                window?.Close();
                if (currentField?.GetValue(null) != null)
                {
                    ThemeManager.Current.ApplicationTheme = savedAppTheme;
                }
                currentField?.SetValue(null, savedThemeResourcesCurrent);
                application.Resources = savedResources;
                application.MainWindow = savedWindow;
                application.ShutdownMode = savedShutdownMode;
                if (!portableDirectoryExisted && Directory.Exists(DataLocation.PortableDataPath))
                {
                    try { Directory.Delete(DataLocation.PortableDataPath, true); } catch { }
                }
            }
        }).Task.Unwrap();
#pragma warning restore VSTHRD001
    }

    private static Color GetResourceColor(Application app, string key)
    {
        var resource = app.TryFindResource(key);
        Assert.That(resource, Is.InstanceOf<SolidColorBrush>(), $"Expected resource '{key}' to be a SolidColorBrush, got {resource?.GetType().FullName ?? "<null>"}.");
        return ((SolidColorBrush)resource).Color;
    }

    private static ResourceDictionary LoadWin11LightDictionary(string win11LightPath, string basePath)
    {
        try
        {
            return new ResourceDictionary { Source = new Uri("pack://application:,,,/Themes/Win11Light.xaml", UriKind.Absolute) };
        }
        catch
        {
            var baseUri = new Uri(basePath, UriKind.Absolute).AbsoluteUri;
            var xaml = File.ReadAllText(win11LightPath)
                .Replace("pack://application:,,,/Themes/Base.xaml", baseUri, StringComparison.Ordinal);
            var dict = (ResourceDictionary)XamlReader.Parse(xaml);
            typeof(ResourceDictionary)
                .GetField("_source", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(dict, new Uri("pack://application:,,,/Themes/Win11Light.xaml", UriKind.Absolute));
            return dict;
        }
    }

    private static string FindRepoRootFromTestDir()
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
}
