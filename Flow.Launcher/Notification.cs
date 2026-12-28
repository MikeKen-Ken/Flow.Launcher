using System;
using System.Windows;

namespace Flow.Launcher
{
    internal static class Notification
    {
        internal static bool legacy = true;

        internal static void Install()
        {
        }

        internal static void Uninstall()
        {
        }

        public static void Show(string title, string subTitle, string iconPath = null)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            dispatcher.Invoke(() =>
            {
                var msg = new Msg();
                msg.Show(title, subTitle, iconPath);
            });
        }

        public static void ShowWithButton(string title, string buttonText, Action buttonAction, string subTitle, string iconPath = null)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;

            dispatcher.Invoke(() =>
            {
                var msg = new MsgWithButton();
                msg.Show(title, buttonText, buttonAction, subTitle, iconPath);
            });
        }
    }
}
