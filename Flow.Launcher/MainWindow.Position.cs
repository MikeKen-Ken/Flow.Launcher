using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin.SharedModels;

namespace Flow.Launcher
{
    public partial class MainWindow
    {
        #region Window Position

        public void UpdatePosition()
        {
            if (_viewModel.IsDialogJumpWindowUnderDialog())
            {
                // Keep double-call workaround for dialog jump multi-display alignment (#2910).
                InitializeDialogJumpPosition();
                InitializeDialogJumpPosition();
            }
            else
            {
                InitializePosition();
            }
        }

        private async Task PositionResetAsync()
        {
            _viewModel.Show();
            await Task.Delay(300); // If don't give a time, Positioning will be weird.
            var screen = SelectedScreen();
            Left = HorizonCenter(screen);
            Top = VerticalCenter(screen);
        }

        private void InitializePosition()
        {
            if (_settings.SearchWindowScreen == SearchWindowScreens.RememberLastLaunchLocation)
            {
                // Run once so resolution/DPI adjustments are never overwritten by a second pass.
                InitializePositionInner();
                return;
            }

            GetDpi(out var dpiXBefore, out var dpiYBefore);
            InitializePositionInner();
            GetDpi(out var dpiXAfter, out var dpiYAfter);

            // Re-run only when moving across monitors actually changed DPI (#2910).
            if (Math.Abs(dpiXAfter - dpiXBefore) > 0.01 || Math.Abs(dpiYAfter - dpiYBefore) > 0.01)
            {
                InitializePositionInner();
            }

            return;

            void InitializePositionInner()
            {
                if (_settings.SearchWindowScreen == SearchWindowScreens.RememberLastLaunchLocation)
                {
                    var previousScreenWidth = _settings.PreviousScreenWidth;
                    var previousScreenHeight = _settings.PreviousScreenHeight;
                    var previousDpiX = _settings.PreviousDpiX;
                    var previousDpiY = _settings.PreviousDpiY;

                    var currentScreenWidth = SystemParameters.VirtualScreenWidth;
                    var currentScreenHeight = SystemParameters.VirtualScreenHeight;
                    GetDpi(out var currentDpiX, out var currentDpiY);

                    if (previousScreenWidth != 0 && previousScreenHeight != 0 &&
                        previousDpiX != 0 && previousDpiY != 0 &&
                        (previousScreenWidth != currentScreenWidth ||
                         previousScreenHeight != currentScreenHeight ||
                         Math.Abs(previousDpiX - currentDpiX) > 0.01 ||
                         Math.Abs(previousDpiY - currentDpiY) > 0.01))
                    {
                        AdjustPositionForResolutionChange(
                            previousScreenWidth,
                            previousScreenHeight,
                            previousDpiX,
                            previousDpiY,
                            currentScreenWidth,
                            currentScreenHeight,
                            currentDpiX,
                            currentDpiY);
                    }
                    else
                    {
                        Left = _settings.WindowLeft;
                        Top = _settings.WindowTop;
                    }

                    _settings.PreviousScreenWidth = currentScreenWidth;
                    _settings.PreviousScreenHeight = currentScreenHeight;
                    _settings.PreviousDpiX = currentDpiX;
                    _settings.PreviousDpiY = currentDpiY;
                }
                else
                {
                    var screen = SelectedScreen();
                    switch (_settings.SearchWindowAlign)
                    {
                        case SearchWindowAligns.Center:
                            Left = HorizonCenter(screen);
                            Top = VerticalCenter(screen);
                            break;
                        case SearchWindowAligns.CenterTop:
                            Left = HorizonCenter(screen);
                            Top = VerticalTop(screen);
                            break;
                        case SearchWindowAligns.LeftTop:
                            Left = HorizonLeft(screen);
                            Top = VerticalTop(screen);
                            break;
                        case SearchWindowAligns.RightTop:
                            Left = HorizonRight(screen);
                            Top = VerticalTop(screen);
                            break;
                        case SearchWindowAligns.Custom:
                            var customLeft = Win32Helper.TransformPixelsToDIP(this,
                                screen.WorkingArea.X + _settings.CustomWindowLeft, 0);
                            var customTop = Win32Helper.TransformPixelsToDIP(this, 0,
                                screen.WorkingArea.Y + _settings.CustomWindowTop);
                            Left = customLeft.X;
                            Top = customTop.Y;
                            break;
                    }
                }
            }
        }

        private void AdjustPositionForResolutionChange(
            double previousScreenWidth,
            double previousScreenHeight,
            double previousDpiX,
            double previousDpiY,
            double currentScreenWidth,
            double currentScreenHeight,
            double currentDpiX,
            double currentDpiY)
        {
            var windowWidth = ActualWidth > 0 ? ActualWidth : (double.IsNaN(Width) ? 0 : Width);
            var windowHeight = ActualHeight > 0 ? ActualHeight : MinHeight;

            var (adjustedLeft, adjustedTop) = ComputeAdjustedPositionForResolutionChange(
                _settings.WindowLeft,
                _settings.WindowTop,
                previousScreenWidth,
                previousScreenHeight,
                previousDpiX,
                previousDpiY,
                SystemParameters.VirtualScreenLeft,
                SystemParameters.VirtualScreenTop,
                currentScreenWidth,
                currentScreenHeight,
                currentDpiX,
                currentDpiY,
                windowWidth,
                windowHeight);

            Left = adjustedLeft;
            Top = adjustedTop;
        }

        internal static (double Left, double Top) ComputeAdjustedPositionForResolutionChange(
            double previousLeft,
            double previousTop,
            double previousScreenWidth,
            double previousScreenHeight,
            double previousDpiX,
            double previousDpiY,
            double screenLeft,
            double screenTop,
            double screenWidth,
            double screenHeight,
            double currentDpiX,
            double currentDpiY,
            double windowWidth,
            double windowHeight)
        {
            var widthRatio = previousScreenWidth > 0 ? screenWidth / previousScreenWidth : 1.0;
            var heightRatio = previousScreenHeight > 0 ? screenHeight / previousScreenHeight : 1.0;
            var dpiXRatio = previousDpiX > 0 ? currentDpiX / previousDpiX : 1.0;
            var dpiYRatio = previousDpiY > 0 ? currentDpiY / previousDpiY : 1.0;

            var newLeft = previousLeft * widthRatio * dpiXRatio;
            var newTop = previousTop * heightRatio * dpiYRatio;

            var maxX = Math.Max(screenLeft, screenLeft + screenWidth - windowWidth);
            var maxY = Math.Max(screenTop, screenTop + screenHeight - windowHeight);

            return (
                Math.Clamp(newLeft, screenLeft, maxX),
                Math.Clamp(newTop, screenTop, maxY));
        }

        private void GetDpi(out double dpiX, out double dpiY)
        {
            var source = PresentationSource.FromVisual(this);
            if (source != null && source.CompositionTarget != null)
            {
                var matrix = source.CompositionTarget.TransformToDevice;
                dpiX = 96 * matrix.M11;
                dpiY = 96 * matrix.M22;
            }
            else
            {
                dpiX = 96;
                dpiY = 96;
            }
        }

        private MonitorInfo SelectedScreen()
        {
            MonitorInfo screen;
            switch (_settings.SearchWindowScreen)
            {
                case SearchWindowScreens.Cursor:
                    screen = MonitorInfo.GetCursorDisplayMonitor();
                    break;
                case SearchWindowScreens.Focus:
                    screen = MonitorInfo.GetNearestDisplayMonitor(Win32Helper.GetForegroundWindow());
                    break;
                case SearchWindowScreens.Primary:
                    screen = MonitorInfo.GetPrimaryDisplayMonitor();
                    break;
                case SearchWindowScreens.Custom:
                    var allScreens = MonitorInfo.GetDisplayMonitors();
                    if (_settings.CustomScreenNumber <= allScreens.Count)
                        screen = allScreens[_settings.CustomScreenNumber - 1];
                    else
                        screen = allScreens[0];
                    break;
                default:
                    screen = MonitorInfo.GetDisplayMonitors()[0];
                    break;
            }

            return screen ?? MonitorInfo.GetDisplayMonitors()[0];
        }

        private double HorizonCenter(MonitorInfo screen)
        {
            var dip1 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.X, 0);
            var dip2 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.Width, 0);
            var left = (dip2.X - ActualWidth) / 2 + dip1.X;
            return left;
        }

        private double VerticalCenter(MonitorInfo screen)
        {
            var dip1 = Win32Helper.TransformPixelsToDIP(this, 0, screen.WorkingArea.Y);
            var dip2 = Win32Helper.TransformPixelsToDIP(this, 0, screen.WorkingArea.Height);
            var top = (dip2.Y - QueryTextBox.ActualHeight) / 4 + dip1.Y;
            return top;
        }

        private double HorizonRight(MonitorInfo screen)
        {
            var dip1 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.X, 0);
            var dip2 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.Width, 0);
            var left = (dip1.X + dip2.X - ActualWidth) - 10;
            return left;
        }

        private double HorizonLeft(MonitorInfo screen)
        {
            var dip1 = Win32Helper.TransformPixelsToDIP(this, screen.WorkingArea.X, 0);
            var left = dip1.X + 10;
            return left;
        }

        private double VerticalTop(MonitorInfo screen)
        {
            var dip1 = Win32Helper.TransformPixelsToDIP(this, 0, screen.WorkingArea.Y);
            var top = dip1.Y + 10;
            return top;
        }

        #endregion
    }
}
