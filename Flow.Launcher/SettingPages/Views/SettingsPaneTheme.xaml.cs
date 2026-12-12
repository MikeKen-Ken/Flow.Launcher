using System.Windows;
using System.Windows.Navigation;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.SettingPages.ViewModels;
using Flow.Launcher.ViewModel;

namespace Flow.Launcher.SettingPages.Views;

public partial class SettingsPaneTheme
{
    private SettingsPaneThemeViewModel? _viewModel;
    private readonly SettingWindowViewModel _settingViewModel = Ioc.Default.GetRequiredService<SettingWindowViewModel>();
    private bool _unloadedHooked;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        // Sometimes the navigation is not triggered by button click,
        // so we need to reset the page type
        _settingViewModel.PageType = typeof(SettingsPaneTheme);

        // If the navigation is not triggered by button click, view model will be null again
        if (_viewModel == null)
        {
            _viewModel = Ioc.Default.GetRequiredService<SettingsPaneThemeViewModel>();
            DataContext = _viewModel;
        }
        if (!_unloadedHooked)
        {
            Unloaded += OnPageUnloaded;
            _unloadedHooked = true;
        }
        if (!IsInitialized)
        {
            InitializeComponent();
        }
        base.OnNavigatedTo(e);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        DisposeViewModel();
        base.OnNavigatedFrom(e);
    }

    private void OnPageUnloaded(object sender, RoutedEventArgs e)
    {
        DisposeViewModel();
    }

    private void DisposeViewModel()
    {
        _viewModel?.Dispose();
        _viewModel = null;
        DataContext = null;
    }
}
