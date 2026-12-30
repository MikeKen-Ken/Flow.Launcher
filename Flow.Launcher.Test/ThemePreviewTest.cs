using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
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
}
