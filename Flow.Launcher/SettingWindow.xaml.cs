using System;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.Resources.Controls;
using Flow.Launcher.SettingPages.Views;
using Flow.Launcher.ViewModel;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;

namespace Flow.Launcher;

public partial class SettingWindow
{
    #region Private Fields

    private readonly Settings _settings;
    private readonly SettingWindowViewModel _viewModel;

    #endregion

    #region Constructor

    public SettingWindow()
    {
        _settings = Ioc.Default.GetRequiredService<Settings>();
        _viewModel = Ioc.Default.GetRequiredService<SettingWindowViewModel>();
        DataContext = _viewModel;
        // Since WindowStartupLocation is set to Manual, initialize the window position before calling InitializeComponent
        UpdatePositionAndState();
        InitializeComponent();
    }

    #endregion

    #region Window Events

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyWindowBackdrop();
        ThemeManager.Current.ActualApplicationThemeChanged += OnActualApplicationThemeChanged;
    }

    private void OnActualApplicationThemeChanged(ThemeManager sender, object args)
    {
        Win32Helper.DWMSetDarkModeForWindow(
            this,
            ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark);
    }

    private void ApplyWindowBackdrop()
    {
        var isDark = ThemeManager.Current.ActualApplicationTheme == ApplicationTheme.Dark;
        Win32Helper.DWMSetDarkModeForWindow(this, isDark);

        var micaApplied = Win32Helper.IsBackdropSupported() &&
            Win32Helper.DWMSetBackdropForWindow(this, BackdropTypes.Mica);

        if (WindowChrome.GetWindowChrome(this) is WindowChrome chrome)
        {
            chrome.GlassFrameThickness = micaApplied ? new Thickness(-1) : new Thickness(0, 0, 0, 1);
        }

        if (micaApplied)
        {
            Background = Brushes.Transparent;
            RootGrid.Background = Brushes.Transparent;
            NavView.Background = Brushes.Transparent;
        }
        else
        {
            SetResourceReference(BackgroundProperty, "Color01B");
            RootGrid.SetResourceReference(Panel.BackgroundProperty, "Color01B");
            NavView.SetResourceReference(Control.BackgroundProperty, "Color01B");
        }
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdatePositionAndState();

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;
    }

    // Sometimes the navigation is not triggered by button click,
    // so we need to update the selected item here
    private void ViewModel_PropertyChanged(object sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(SettingWindowViewModel.PageType):
                var selectedIndex = _viewModel.PageType.Name switch
                {
                    nameof(SettingsPaneGeneral) => 0,
                    nameof(SettingsPanePlugins) => 1,
                    nameof(SettingsPanePluginStore) => 2,
                    nameof(SettingsPaneTheme) => 3,
                    nameof(SettingsPaneHotkey) => 4,
                    nameof(SettingsPaneProxy) => 5,
                    nameof(SettingsPaneImportExport) => 6,
                    nameof(SettingsPaneAbout) => 7,
                    _ => 0
                };
                NavView.SelectedItem = NavView.MenuItems[selectedIndex];
                break;
        }
    }

    private void OnClosed(object sender, EventArgs e)
    {
        ThemeManager.Current.ActualApplicationThemeChanged -= OnActualApplicationThemeChanged;
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;

        // If app is exiting, settings save is not needed because main window closing event will handle this
        if (App.LoadingOrExiting) return;
        // Save settings when window is closed
        _settings.Save();
        App.API.SavePluginSettings();
    }

    private void OnCloseExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        Close();
    }

    private void window_MouseDown(object sender, MouseButtonEventArgs e) /* for close hotkey popup */
    {
        if (Keyboard.FocusedElement is not TextBox textBox) return;
        var tRequest = new TraversalRequest(FocusNavigationDirection.Next);
        textBox.MoveFocus(tRequest);
    }

    private void OnLastNonMinimizedWindowStateChanged(object sender, CustomWindowTitleBar.WindowStateChangedEventArgs e)
    {
        if (IsLoaded)
        {
            _settings.SettingWindowState = e.CurrentState;
        }
    }

    private void Window_LocationChanged(object sender, EventArgs e)
    {
        if (IsLoaded)
        {
            _settings.SettingWindowTop = Top;
            _settings.SettingWindowLeft = Left;
        }
    }

    #endregion

    #region Window Position

    public void UpdatePositionAndState()
    {
        var previousTop = _settings.SettingWindowTop;
        var previousLeft = _settings.SettingWindowLeft;

        if (previousTop == null || previousLeft == null || !IsPositionValid(previousTop.Value, previousLeft.Value))
        {
            SetWindowPosition(WindowTop(), WindowLeft());
        }
        else
        {
            var left = _settings.SettingWindowLeft.Value;
            var top = _settings.SettingWindowTop.Value;
            AdjustWindowPosition(ref top, ref left);
            SetWindowPosition(top, left);
        }

        WindowState = _settings.SettingWindowState == WindowState.Minimized
            ? WindowState.Normal
            : _settings.SettingWindowState;
    }

    private void SetWindowPosition(double top, double left)
    {
        var windowHeight = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        var windowWidth = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        (top, left) = ClampWindowBounds(
            top,
            left,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenHeight,
            SystemParameters.VirtualScreenWidth,
            windowHeight,
            windowWidth);

        Top = top;
        Left = left;
    }

    private void AdjustWindowPosition(ref double top, ref double left)
    {
        var windowHeight = ActualHeight > 0 ? ActualHeight : (double.IsNaN(Height) ? 0 : Height);
        var windowWidth = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
        (top, left) = ClampWindowBounds(
            top,
            left,
            SystemParameters.VirtualScreenTop,
            SystemParameters.VirtualScreenLeft,
            SystemParameters.VirtualScreenHeight,
            SystemParameters.VirtualScreenWidth,
            windowHeight,
            windowWidth);
    }

    internal static (double Top, double Left) ClampWindowBounds(
        double top,
        double left,
        double virtualScreenTop,
        double virtualScreenLeft,
        double virtualScreenHeight,
        double virtualScreenWidth,
        double windowHeight,
        double windowWidth)
    {
        var maxTop = Math.Max(virtualScreenTop, virtualScreenTop + virtualScreenHeight - windowHeight);
        var maxLeft = Math.Max(virtualScreenLeft, virtualScreenLeft + virtualScreenWidth - windowWidth);

        top = Math.Clamp(top, virtualScreenTop, maxTop);
        left = Math.Clamp(left, virtualScreenLeft, maxLeft);
        return (top, left);
    }

    private bool IsPositionValid(double top, double left)
    {
        var monitors = MonitorInfo.GetDisplayMonitors();
        var workingAreas = new Rect[monitors.Count];
        for (var i = 0; i < monitors.Count; i++)
        {
            workingAreas[i] = monitors[i].WorkingArea;
        }

        return IsPositionValidInDip(top, left, workingAreas, (x, y) => Win32Helper.TransformPixelsToDIP(this, x, y));
    }

    internal static bool IsPositionValidInDip(
        double top,
        double left,
        System.Collections.Generic.IEnumerable<Rect> workingAreasInPixels,
        Func<double, double, Point> pixelsToDip)
    {
        if (workingAreasInPixels == null || pixelsToDip == null)
            return false;

        foreach (var workingArea in workingAreasInPixels)
        {
            var dipTopLeft = pixelsToDip(workingArea.Left, workingArea.Top);
            var dipBottomRight = pixelsToDip(workingArea.Right, workingArea.Bottom);

            if (left >= dipTopLeft.X && left < dipBottomRight.X &&
                top >= dipTopLeft.Y && top < dipBottomRight.Y)
            {
                return true;
            }
        }

        return false;
    }

    private double WindowLeft()
    {
        var screen = MonitorInfo.GetCursorDisplayMonitor();
        var dip1 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.X, 0);
        var dip2 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.Width, 0);
        var left = (dip2.X - ActualWidth) / 2 + dip1.X;
        return left;
    }

    private double WindowTop()
    {
        var screen = MonitorInfo.GetCursorDisplayMonitor();
        var dip1 = Win32Helper.TransformPixelsToDIP(this, 0, screen.WorkingArea.Y);
        var dip2 = Win32Helper.TransformPixelsToDIP(this, 0, screen.WorkingArea.Height);
        var top = (dip2.Y - ActualHeight) / 2 + dip1.Y - 20;
        return top;
    }

    #endregion

    #region Navigation View Events

    private void NavigationView_SelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.IsSettingsSelected)
        {
            _viewModel.SetPageType(typeof(SettingsPaneGeneral));
            ContentFrame.Navigate(typeof(SettingsPaneGeneral));
        }
        else
        {
            var selectedItem = (NavigationViewItem)args.SelectedItem;
            if (selectedItem == null)
            {
                NavView_Loaded(sender, null); /* Reset First Page */
                return;
            }

            var pageType = selectedItem.Name switch
            {
                nameof(General) => typeof(SettingsPaneGeneral),
                nameof(Plugins) => typeof(SettingsPanePlugins),
                nameof(PluginStore) => typeof(SettingsPanePluginStore),
                nameof(Theme) => typeof(SettingsPaneTheme),
                nameof(Hotkey) => typeof(SettingsPaneHotkey),
                nameof(Proxy) => typeof(SettingsPaneProxy),
                nameof(ImportExport) => typeof(SettingsPaneImportExport),
                nameof(About) => typeof(SettingsPaneAbout),
                _ => typeof(SettingsPaneGeneral)
            };
            // Only navigate if the page type changes to fix navigation forward/back issue
            if (_viewModel.SetPageType(pageType))
            {
                ContentFrame.Navigate(pageType);
            }
        }
    }

    private void NavView_Loaded(object sender, RoutedEventArgs e)
    {
        if (ContentFrame.IsLoaded)
        {
            ContentFrame_Loaded(sender, e);
        }
        else
        {
            ContentFrame.Loaded += ContentFrame_Loaded;
        }
    }

    private void ContentFrame_Loaded(object sender, RoutedEventArgs e)
    {
        _viewModel.SetPageType(null); // Set page type to null so that NavigationView_SelectionChanged can navigate the frame
        NavView.SelectedItem = NavView.MenuItems[0]; /* Set First Page */
    }

    #endregion
}
