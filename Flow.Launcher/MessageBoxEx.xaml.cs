using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Flow.Launcher.Infrastructure;

namespace Flow.Launcher
{
    public partial class MessageBoxEx : Window
    {
        private static readonly string ClassName = nameof(MessageBoxEx);
        private static readonly Color LightDangerColor = Color.FromRgb(0xC4, 0x2B, 0x1C);
        private static readonly Color DarkDangerColor = Color.FromRgb(0xFF, 0x7A, 0x70);

        private static MessageBoxEx msgBox;
        private static MessageBoxResult _result = MessageBoxResult.None;

        private readonly MessageBoxButton _button;

        internal MessageBoxResult SelectedResult { get; private set; } = MessageBoxResult.None;
        internal Button DefaultFocusedButton { get; private set; }

        internal MessageBoxEx(MessageBoxButton button)
        {
            _button = button;
            InitializeComponent();
            Loaded += OnLoadedSetFocus;
        }

        public static MessageBoxResult Show(
            string messageBoxText,
            string caption = "",
            MessageBoxButton button = MessageBoxButton.OK,
            MessageBoxImage icon = MessageBoxImage.None,
            MessageBoxResult defaultResult = MessageBoxResult.None)
        {
            if (Application.Current != null && !Application.Current.Dispatcher.CheckAccess())
            {
                return Application.Current.Dispatcher.Invoke(() => Show(messageBoxText, caption, button, icon, defaultResult));
            }

            try
            {
                var dialog = new MessageBoxEx(button);
                msgBox = dialog;
                if (caption == string.Empty && icon == MessageBoxImage.None)
                {
                    // If there is no caption and no icon, use DescOnlyTextBlock for vertically centered text
                    dialog.Title = messageBoxText;
                    dialog.DescOnlyTextBlock.Visibility = Visibility.Visible;
                    dialog.DescOnlyTextBlock.Text = messageBoxText;
                }
                else
                {
                    dialog.Title = caption;
                    dialog.TitleTextBlock.Text = caption;
                    dialog.DescTextBlock.Text = messageBoxText;
                    _ = SetImageOfMessageBoxAsync(dialog, icon);
                }
                dialog.ApplyWarningTitleEmphasis(icon);
                dialog.SetButtonVisibilityFocusAndResult(button, defaultResult, icon);
                dialog.ShowDialog();
                return dialog.SelectedResult != MessageBoxResult.None ? dialog.SelectedResult : _result;
            }
            catch (Exception e)
            {
                App.API?.LogError(ClassName, $"An error occurred: {e.Message}");
                return MessageBoxResult.None;
            }
            finally
            {
                msgBox = null;
            }
        }

        internal static bool IsWarningOrDestructive(MessageBoxImage icon)
        {
            // MessageBoxImage.Warning and MessageBoxImage.Exclamation share enum value 48.
            return icon == MessageBoxImage.Warning;
        }

        internal static MessageBoxResult ResolveDefaultResult(
            MessageBoxButton button,
            MessageBoxResult defaultResult,
            MessageBoxImage icon)
        {
            var isWarningOrDestructive = IsWarningOrDestructive(icon);
            return button switch
            {
                MessageBoxButton.OK => MessageBoxResult.OK,
                MessageBoxButton.OKCancel => defaultResult switch
                {
                    MessageBoxResult.Cancel => MessageBoxResult.Cancel,
                    MessageBoxResult.OK => MessageBoxResult.OK,
                    _ => isWarningOrDestructive ? MessageBoxResult.Cancel : MessageBoxResult.OK
                },
                MessageBoxButton.YesNo => defaultResult switch
                {
                    MessageBoxResult.No => MessageBoxResult.No,
                    MessageBoxResult.Yes => MessageBoxResult.Yes,
                    _ => isWarningOrDestructive ? MessageBoxResult.No : MessageBoxResult.Yes
                },
                MessageBoxButton.YesNoCancel => defaultResult switch
                {
                    MessageBoxResult.No => MessageBoxResult.No,
                    MessageBoxResult.Cancel => MessageBoxResult.Cancel,
                    MessageBoxResult.Yes => MessageBoxResult.Yes,
                    _ => isWarningOrDestructive ? MessageBoxResult.Cancel : MessageBoxResult.Yes
                },
                _ => MessageBoxResult.None
            };
        }

        internal static MessageBoxResult ResolveCancelResult(MessageBoxButton button)
        {
            return button switch
            {
                MessageBoxButton.OK => MessageBoxResult.OK,
                MessageBoxButton.YesNo => MessageBoxResult.No,
                MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
                _ => MessageBoxResult.Cancel
            };
        }

        internal static SolidColorBrush ResolveDangerBrush(Color? popupBackgroundColor)
        {
            var isDark = popupBackgroundColor.HasValue && CalculateRelativeLuminance(popupBackgroundColor.Value) < 0.25;
            var brush = new SolidColorBrush(isDark ? DarkDangerColor : LightDangerColor);
            brush.Freeze();
            return brush;
        }

        internal static double CalculateRelativeLuminance(Color color)
        {
            static double Linearize(byte channel)
            {
                var c = channel / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }

            return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
        }

        internal void ApplyWarningTitleEmphasis(MessageBoxImage icon)
        {
            if (IsWarningOrDestructive(icon))
            {
                var bgBrush = TryFindResource("PopuBGColor") as SolidColorBrush
                    ?? TryFindResource("PopupBGColor") as SolidColorBrush
                    ?? Background as SolidColorBrush;
                Color? bgColor = bgBrush != null && bgBrush.Color.A > 0 ? bgBrush.Color : null;
                TitleTextBlock.Foreground = ResolveDangerBrush(bgColor);
            }
            else
            {
                TitleTextBlock.ClearValue(TextBlock.ForegroundProperty);
            }
        }

        internal void SetButtonVisibilityFocusAndResult(
            MessageBoxButton button,
            MessageBoxResult defaultResult,
            MessageBoxImage icon = MessageBoxImage.None)
        {
            switch (button)
            {
                case MessageBoxButton.OK:
                    btnOk.Visibility = Visibility.Visible;
                    btnCancel.Visibility = Visibility.Collapsed;
                    btnNo.Visibility = Visibility.Collapsed;
                    btnYes.Visibility = Visibility.Collapsed;
                    break;
                case MessageBoxButton.OKCancel:
                    btnOk.Visibility = Visibility.Visible;
                    btnCancel.Visibility = Visibility.Visible;
                    btnNo.Visibility = Visibility.Collapsed;
                    btnYes.Visibility = Visibility.Collapsed;
                    break;
                case MessageBoxButton.YesNo:
                    btnYes.Visibility = Visibility.Visible;
                    btnNo.Visibility = Visibility.Visible;
                    btnOk.Visibility = Visibility.Collapsed;
                    btnCancel.Visibility = Visibility.Collapsed;
                    break;
                case MessageBoxButton.YesNoCancel:
                    btnYes.Visibility = Visibility.Visible;
                    btnNo.Visibility = Visibility.Visible;
                    btnCancel.Visibility = Visibility.Visible;
                    btnOk.Visibility = Visibility.Collapsed;
                    break;
                default:
                    break;
            }

            var resolvedResult = ResolveDefaultResult(button, defaultResult, icon);
            SelectedResult = resolvedResult;
            _result = resolvedResult;

            var targetButton = resolvedResult switch
            {
                MessageBoxResult.OK => btnOk,
                MessageBoxResult.Yes => btnYes,
                MessageBoxResult.No => btnNo,
                MessageBoxResult.Cancel => btnCancel,
                _ => null
            };

            DefaultFocusedButton = targetButton;
            if (targetButton != null)
            {
                FocusManager.SetFocusedElement(this, targetButton);
                targetButton.Focus();
            }
        }

        private void OnLoadedSetFocus(object sender, RoutedEventArgs e)
        {
            if (DefaultFocusedButton != null)
            {
                FocusManager.SetFocusedElement(this, DefaultFocusedButton);
                DefaultFocusedButton.Focus();
            }
        }

        private static async Task SetImageOfMessageBoxAsync(MessageBoxEx dialog, MessageBoxImage icon)
        {
            switch (icon)
            {
                case MessageBoxImage.Exclamation:
                    await dialog.SetImageAsync("Exclamation.png");
                    dialog.Img.Visibility = Visibility.Visible;
                    break;
                case MessageBoxImage.Question:
                    await dialog.SetImageAsync("Question.png");
                    dialog.Img.Visibility = Visibility.Visible;
                    break;
                case MessageBoxImage.Information:
                    await dialog.SetImageAsync("Information.png");
                    dialog.Img.Visibility = Visibility.Visible;
                    break;
                case MessageBoxImage.Error:
                    await dialog.SetImageAsync("Error.png");
                    dialog.Img.Visibility = Visibility.Visible;
                    break;
                default:
                    dialog.Img.Visibility = Visibility.Collapsed;
                    break;
            }
        }

        private async Task SetImageAsync(string imageName)
        {
            if (App.API == null)
                return;

            var imagePath = Path.Combine(Constant.ProgramDirectory, "Images", imageName);
            var imageSource = await App.API.LoadImageAsync(imagePath);
            Img.Source = imageSource;
        }

        internal void CancelAndClose()
        {
            var cancelResult = ResolveCancelResult(_button);
            SelectedResult = cancelResult;
            _result = cancelResult;

            if (ComponentDispatcher.IsThreadModal)
            {
                try
                {
                    DialogResult = false;
                }
                catch (InvalidOperationException)
                {
                    // Window was not opened via ShowDialog().
                }
            }

            Close();
            msgBox = null;
        }

        private void KeyEsc_OnPress(object sender, ExecutedRoutedEventArgs e)
        {
            e.Handled = true;
            CancelAndClose();
        }

        private void Button_Click(object sender, RoutedEventArgs e)
        {
            var clickedResult = sender == btnOk ? MessageBoxResult.OK
                : sender == btnYes ? MessageBoxResult.Yes
                : sender == btnNo ? MessageBoxResult.No
                : sender == btnCancel ? MessageBoxResult.Cancel
                : MessageBoxResult.None;

            SelectedResult = clickedResult;
            _result = clickedResult;
            Close();
            msgBox = null;
        }

        private void Button_Cancel(object sender, RoutedEventArgs e)
        {
            e.Handled = true;
            CancelAndClose();
        }
    }
}
