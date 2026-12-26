using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;

namespace Flow.Launcher
{
    public partial class ProgressBoxEx : Window
    {
        private static readonly string ClassName = nameof(ProgressBoxEx);

        private static int _activeCount;
        internal static bool HasActiveOperations => Volatile.Read(ref _activeCount) > 0;

        private readonly Action _cancelProgress;
        private double _latestProgress;
        private int _uiUpdateQueued;
        private int _isCompleted;
        private volatile bool _isClosed;

        private ProgressBoxEx(Action cancelProgress)
        {
            _cancelProgress = cancelProgress;
            InitializeComponent();
            Closed += (_, _) => _isClosed = true;
        }

        public static async Task ShowAsync(string caption, Func<Action<double>, Task> reportProgressAsync, Action cancelProgress = null)
        {
            Interlocked.Increment(ref _activeCount);
            ProgressBoxEx progressBox = null;
            try
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher == null)
                {
                    throw new InvalidOperationException("Application dispatcher is unavailable.");
                }

                if (!dispatcher.CheckAccess())
                {
                    await dispatcher.InvokeAsync(() =>
                    {
                        progressBox = new ProgressBoxEx(cancelProgress)
                        {
                            Title = caption
                        };
                        progressBox.TitleTextBlock.Text = caption;
                        progressBox.Show();
                    });
                }
                else
                {
                    progressBox = new ProgressBoxEx(cancelProgress)
                    {
                        Title = caption
                    };
                    progressBox.TitleTextBlock.Text = caption;
                    progressBox.Show();
                }

                await reportProgressAsync(progressBox.ReportProgress).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                App.API?.LogError(ClassName, $"An error occurred: {e.Message}");

                // Preserve existing PluginInstaller cancellation & retry contract (reportProgress == null).
                await reportProgressAsync(null).ConfigureAwait(false);
            }
            finally
            {
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                {
                    if (!dispatcher.CheckAccess())
                    {
                        await dispatcher.InvokeAsync(() => progressBox?.Close());
                    }
                    else
                    {
                        progressBox?.Close();
                    }
                }

                Interlocked.Decrement(ref _activeCount);
            }
        }

        private void ReportProgress(double progress)
        {
            if (_isClosed)
                return;

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null)
                return;

            if (progress >= 100)
            {
                Interlocked.Exchange(ref _isCompleted, 1);
                Volatile.Write(ref _latestProgress, 100);
            }
            else if (Volatile.Read(ref _isCompleted) != 0)
            {
                return;
            }
            else
            {
                Volatile.Write(ref _latestProgress, progress);
            }

            if (!dispatcher.CheckAccess())
            {
                if (Interlocked.CompareExchange(ref _uiUpdateQueued, 1, 0) == 0)
                {
                    _ = dispatcher.InvokeAsync(FlushLatestProgressOnUiThread, System.Windows.Threading.DispatcherPriority.Background);
                }
                return;
            }

            ApplyProgressOnUiThread(Volatile.Read(ref _isCompleted) != 0 ? 100 : progress);
        }

        private void FlushLatestProgressOnUiThread()
        {
            Interlocked.Exchange(ref _uiUpdateQueued, 0);
            if (_isClosed)
                return;

            var value = Volatile.Read(ref _isCompleted) != 0 ? 100 : Volatile.Read(ref _latestProgress);
            ApplyProgressOnUiThread(value);
        }

        private void ApplyProgressOnUiThread(double progress)
        {
            if (_isClosed)
                return;

            if (progress < 0)
            {
                ProgressBar.Value = 0;
            }
            else if (progress >= 100)
            {
                ProgressBar.Value = 100;
                Close();
            }
            else
            {
                ProgressBar.Value = progress;
            }
        }

        private void KeyEsc_OnPress(object sender, ExecutedRoutedEventArgs e)
        {
            ForceClose();
        }

        private void Button_Cancel(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            ForceClose();
        }

        private void Button_Background(object sender, RoutedEventArgs e)
        {
            Hide();
        }

        private void ForceClose()
        {
            Close();
            _cancelProgress?.Invoke();
        }
    }
}
