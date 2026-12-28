using System;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Flow.Launcher.Infrastructure.UserSettings;

namespace Flow.Launcher
{
    public partial class MainWindow
    {
        #region Window Animation

        private static readonly CubicEase SharedEaseOut = CreateFrozenEaseOut();
        private double _lastProgressBarWidth = -1;

        private static CubicEase CreateFrozenEaseOut()
        {
            var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
            ease.Freeze();
            return ease;
        }

        private void InitProgressbarAnimation()
        {
            ProgressBar.SizeChanged -= ProgressBar_SizeChanged;
            ProgressBar.SizeChanged += ProgressBar_SizeChanged;

            ProgressBar.IsVisibleChanged -= ProgressBar_IsVisibleChanged;
            ProgressBar.IsVisibleChanged += ProgressBar_IsVisibleChanged;

            RebuildProgressBarStoryboard(ProgressBar.ActualWidth);
            _viewModel.ProgressBarVisibility = Visibility.Hidden;
        }

        private void ProgressBar_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (Math.Abs(e.NewSize.Width - _lastProgressBarWidth) <= 0.5)
                return;

            RebuildProgressBarStoryboard(e.NewSize.Width);
        }

        private void RebuildProgressBarStoryboard(double width)
        {
            if (width <= 0 || double.IsNaN(width) || double.IsInfinity(width))
                return;

            _lastProgressBarWidth = width;
            _progressBarStoryboard?.Stop(ProgressBar);

            var storyboard = new Storyboard { RepeatBehavior = RepeatBehavior.Forever };
            var animationDuration = new Duration(TimeSpan.FromMilliseconds(1600));
            var progressBarLength = ProgressBar.X2 - ProgressBar.X1;

            var lineEndAnimation = new DoubleAnimation
            {
                From = ProgressBar.X2,
                To = width + progressBarLength,
                Duration = animationDuration
            };
            var lineStartAnimation = new DoubleAnimation
            {
                From = ProgressBar.X1,
                To = width,
                Duration = animationDuration
            };

            Storyboard.SetTarget(lineEndAnimation, ProgressBar);
            Storyboard.SetTargetProperty(lineEndAnimation, new PropertyPath("(Line.X2)"));

            Storyboard.SetTarget(lineStartAnimation, ProgressBar);
            Storyboard.SetTargetProperty(lineStartAnimation, new PropertyPath("(Line.X1)"));

            storyboard.Children.Add(lineEndAnimation);
            storyboard.Children.Add(lineStartAnimation);

            lineEndAnimation.Freeze();
            lineStartAnimation.Freeze();
            storyboard.Freeze();

            _progressBarStoryboard = storyboard;

            if (ProgressBar.IsVisible)
            {
                _progressBarStoryboard.Begin(ProgressBar, true);
            }
        }

        private void ProgressBar_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
        {
            if (_progressBarStoryboard == null)
            {
                return;
            }

            if (ProgressBar.IsVisible)
            {
                _progressBarStoryboard.Begin(ProgressBar, true);
            }
            else
            {
                _progressBarStoryboard.Stop(ProgressBar);
            }
        }

        private int GetAnimationDurationMs() => _settings.AnimationSpeed switch
        {
            AnimationSpeeds.Fast => 120,
            AnimationSpeeds.Medium => 150,
            AnimationSpeeds.Slow => 240,
            _ => Math.Clamp(_settings.CustomAnimationLength, 120, 160)
        };

        private static TranslateTransform EnsureTranslateTransform(UIElement element)
        {
            if (element.RenderTransform is TranslateTransform transform)
                return transform;

            transform = new TranslateTransform();
            element.RenderTransform = transform;
            return transform;
        }

        private void WindowAnimation()
        {
            var duration = new Duration(TimeSpan.FromMilliseconds(GetAnimationDurationMs()));
            var targetIconOpacity = GetOpacityFromStyle(SearchIcon.Style, 1.0);

            var motion = new DoubleAnimation
            {
                From = 12,
                To = 0,
                EasingFunction = SharedEaseOut,
                Duration = duration,
                FillBehavior = FillBehavior.HoldEnd
            };
            motion.Freeze();

            var clockOpacity = new DoubleAnimation
            {
                From = 0,
                To = 1,
                EasingFunction = SharedEaseOut,
                Duration = duration,
                FillBehavior = FillBehavior.HoldEnd
            };
            clockOpacity.Freeze();

            var iconOpacity = new DoubleAnimation
            {
                From = 0,
                To = targetIconOpacity,
                EasingFunction = SharedEaseOut,
                Duration = duration,
                FillBehavior = FillBehavior.HoldEnd
            };
            iconOpacity.Freeze();

            var clockTransform = EnsureTranslateTransform(ClockPanel);
            var iconTransform = EnsureTranslateTransform(SearchIcon);

            clockTransform.BeginAnimation(TranslateTransform.YProperty, motion);
            ClockPanel.BeginAnimation(OpacityProperty, clockOpacity);

            iconTransform.BeginAnimation(TranslateTransform.YProperty, motion);
            SearchIcon.BeginAnimation(OpacityProperty, iconOpacity);
        }

        private void UpdateClockPanelVisibility()
        {
            if (QueryTextBox == null || ResultContextMenu == null || History == null || ClockPanel == null)
            {
                return;
            }

            var animationLength = GetAnimationDurationMs();
            var animationDuration = new Duration(TimeSpan.FromMilliseconds(Math.Max(80, animationLength * 2 / 3)));

            var shouldShowClock = QueryTextBox.Text.Length == 0 &&
                ResultContextMenu.Visibility != Visibility.Visible &&
                History.Visibility != Visibility.Visible;

            if (ResultContextMenu.Visibility == Visibility.Visible)
            {
                _viewModel.ClockPanelVisibility = Visibility.Hidden;
                _viewModel.ClockPanelOpacity = 0.0;
                return;
            }

            if (QueryTextBox.Text.Length > 0)
            {
                _viewModel.ClockPanelVisibility = Visibility.Hidden;
                _viewModel.ClockPanelOpacity = 0.0;
                return;
            }

            if (_isClockPanelAnimating)
            {
                return;
            }

            if (!shouldShowClock && _viewModel.ClockPanelVisibility == Visibility.Visible)
            {
                _isClockPanelAnimating = true;

                var fadeOut = new DoubleAnimation
                {
                    From = 1.0,
                    To = 0.0,
                    EasingFunction = SharedEaseOut,
                    Duration = animationDuration,
                    FillBehavior = FillBehavior.HoldEnd
                };

                fadeOut.Completed += (_, _) =>
                {
                    _viewModel.ClockPanelVisibility = Visibility.Hidden;
                    _isClockPanelAnimating = false;
                };

                ClockPanel.BeginAnimation(OpacityProperty, fadeOut);
            }
            else if (shouldShowClock && _viewModel.ClockPanelVisibility != Visibility.Visible)
            {
                _isClockPanelAnimating = true;

                _viewModel.ClockPanelVisibility = Visibility.Visible;

                var fadeIn = new DoubleAnimation
                {
                    From = 0.0,
                    To = 1.0,
                    EasingFunction = SharedEaseOut,
                    Duration = animationDuration,
                    FillBehavior = FillBehavior.HoldEnd
                };

                fadeIn.Completed += (_, _) => _isClockPanelAnimating = false;

                ClockPanel.BeginAnimation(OpacityProperty, fadeIn);
            }
        }

        private static double GetOpacityFromStyle(Style style, double defaultOpacity = 1.0)
        {
            if (style == null)
            {
                return defaultOpacity;
            }

            foreach (Setter setter in style.Setters.Cast<Setter>())
            {
                if (setter.Property == OpacityProperty)
                {
                    return setter.Value is double opacity ? opacity : defaultOpacity;
                }
            }

            return defaultOpacity;
        }

        #endregion
    }
}
