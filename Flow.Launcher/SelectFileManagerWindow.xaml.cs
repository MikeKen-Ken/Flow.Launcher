using System;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using CommunityToolkit.Mvvm.DependencyInjection;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.ViewModel;

namespace Flow.Launcher
{
    public partial class SelectFileManagerWindow : Window
    {
        private readonly SelectFileManagerViewModel _viewModel;
        private CancellationTokenSource _saveCts;
        private bool _isSaving;

        public SelectFileManagerWindow()
        {
            _viewModel = Ioc.Default.GetRequiredService<SelectFileManagerViewModel>();
            DataContext = _viewModel;
            InitializeComponent();
        }

        protected override void OnClosed(EventArgs e)
        {
            _saveCts?.Cancel();
            _saveCts?.Dispose();
            _saveCts = null;
            base.OnClosed(e);
        }

        private void btnCancel_Click(object sender, RoutedEventArgs e)
        {
            _saveCts?.Cancel();
            Close();
        }

        private async void btnDone_Click(object sender, RoutedEventArgs e)
        {
            if (_isSaving)
                return;

            _isSaving = true;
            btnDone.IsEnabled = false;
            _saveCts?.Cancel();
            _saveCts?.Dispose();
            var cts = new CancellationTokenSource();
            _saveCts = cts;

            try
            {
                if (await _viewModel.SaveSettingsAsync(cts.Token))
                {
                    Close();
                }
            }
            catch (OperationCanceledException)
            {
                // Window closed or cancelled while validating file manager path
            }
            catch (Exception ex)
            {
                App.API?.LogError(nameof(SelectFileManagerWindow), $"Failed to save file manager settings: {ex}");
                App.API?.ShowMsgError(Localize.errorTitle(), ex.Message);
            }
            finally
            {
                _isSaving = false;
                btnDone.ClearValue(IsEnabledProperty);
            }
        }

        private void btnBrowseFile_Click(object sender, RoutedEventArgs e)
        {
            var selectedFilePath = Win32Helper.SelectFile();

            if (!string.IsNullOrEmpty(selectedFilePath))
            {
                var path = (TextBox)(((FrameworkElement)sender).Parent as FrameworkElement).FindName("PathTextBox");
                path.Text = selectedFilePath;
                path.Focus();
                ((Button)sender).Focus();
            }
        }
    }
}
