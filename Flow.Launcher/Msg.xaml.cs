using System;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Animation;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Plugin.SharedModels;

namespace Flow.Launcher
{
    public partial class Msg : Window
    {
        private readonly Storyboard fadeOutStoryboard = new();
        private bool closing;
        private bool closed;

        public Msg()
        {
            InitializeComponent();
            Closed += (_, _) => closed = true;

            var screen = MonitorInfo.GetCursorDisplayMonitor();
            var dipOrigin = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.X, screen.WorkingArea.Y);
            var dipSize = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.Width, screen.WorkingArea.Height);
            var (left, startTop, targetTop) = ComputeToastPosition(
                dipOrigin.X,
                dipOrigin.Y,
                dipSize.X,
                dipSize.Y,
                Width,
                Height);

            Left = left;
            Top = startTop;
            showAnimation.From = startTop;
            showAnimation.To = targetTop;

            // Create the fade out storyboard
            fadeOutStoryboard.Completed += fadeOutStoryboard_Completed;
            DoubleAnimation fadeOutAnimation = new DoubleAnimation(targetTop, startTop, new Duration(TimeSpan.FromSeconds(5)))
            {
                AccelerationRatio = 0.2
            };
            Storyboard.SetTarget(fadeOutAnimation, this);
            Storyboard.SetTargetProperty(fadeOutAnimation, new PropertyPath(TopProperty));
            fadeOutStoryboard.Children.Add(fadeOutAnimation);

            _ = LoadImageAsync();

            imgClose.MouseUp += imgClose_MouseUp;
        }

        internal static (double Left, double StartTop, double TargetTop) ComputeToastPosition(
            double dipOriginX,
            double dipOriginY,
            double dipWidth,
            double dipHeight,
            double toastWidth,
            double toastHeight)
        {
            var left = dipOriginX + dipWidth - toastWidth;
            var startTop = dipOriginY + dipHeight;
            var targetTop = startTop - toastHeight;
            return (left, startTop, targetTop);
        }

        private async System.Threading.Tasks.Task LoadImageAsync()
        {
            if (App.API is null)
            {
                return;
            }

            imgClose.Source = await App.API.LoadImageAsync(Path.Combine(Constant.ProgramDirectory, "Images\\close.png"));
        }

        void imgClose_MouseUp(object sender, MouseButtonEventArgs e)
        {
            if (!closing)
            {
                closing = true;
                fadeOutStoryboard.Begin();
            }
        }

        private void fadeOutStoryboard_Completed(object sender, EventArgs e)
        {
            if (!closed)
            {
                Close();
            }
        }

        [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "VSTHRD100:Avoid async void methods", Justification = "<Pending>")]
        public async void Show(string title, string subTitle, string iconPath)
        {
            tbTitle.Text = title ?? string.Empty;
            tbSubTitle.Text = subTitle ?? string.Empty;
            if (string.IsNullOrEmpty(subTitle))
            {
                tbSubTitle.Visibility = Visibility.Collapsed;
            }

            if (App.API is not null)
            {
                if (string.IsNullOrEmpty(iconPath) || !File.Exists(iconPath))
                {
                    imgIco.Source = await App.API.LoadImageAsync(Path.Combine(Constant.ProgramDirectory, "Images\\app.png"));
                }
                else
                {
                    imgIco.Source = await App.API.LoadImageAsync(iconPath);
                }
            }

            Show();

            await Dispatcher.InvokeAsync(async () =>
            {
                if (!closing)
                {
                    closing = true;
                    await Dispatcher.InvokeAsync(fadeOutStoryboard.Begin);
                }
            });
        }
    }
}
