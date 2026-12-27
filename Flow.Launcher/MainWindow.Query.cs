using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Flow.Launcher.Helper;
using Flow.Launcher.ViewModel;

namespace Flow.Launcher
{
    public partial class MainWindow
    {
        #region QueryTextBox Event

        private void QueryTextBox_OnCopy(object sender, ExecutedRoutedEventArgs e)
        {
            // Handled keeps WPF from also calling the clipboard on the UI thread.
            e.Handled = true;
            var result = ResolveCopyResult(_viewModel);
            if (QueryTextBox.SelectionLength == 0 && result != null)
            {
                string copyText = result.CopyText;
                App.API.CopyToClipboard(copyText, directCopy: true);
            }
            else if (!string.IsNullOrEmpty(QueryTextBox.Text))
            {
                App.API.CopyToClipboard(QueryTextBox.SelectedText, showDefaultNotification: false);
            }
        }

        internal static Flow.Launcher.Plugin.Result ResolveCopyResult(MainViewModel viewModel) =>
            viewModel?.SelectedResults?.SelectedItem?.Result;

        private void QueryTextBox_OnCut(object sender, ExecutedRoutedEventArgs e)
        {
            QueryTextBoxClipboard.Cut(QueryTextBox, text =>
                App.API.CopyToClipboard(text, showDefaultNotification: false));
            e.Handled = true;
        }

        // Handled stops WPF from calling Clipboard.GetDataObject here. That call runs on the
        // UI thread and freezes the query box whenever the clipboard is busy.
        private void QueryTextBox_OnCanPaste(object sender, CanExecuteRoutedEventArgs e)
        {
            e.CanExecute = QueryTextBoxClipboard.CanPaste(QueryTextBox);
            e.Handled = true;
        }

        private void QueryTextBox_OnPaste(object sender, ExecutedRoutedEventArgs e)
        {
            QueryTextBoxClipboard.Paste(QueryTextBox, ex =>
                App.API.LogException(ClassName, "Failed to paste text", ex));
            e.Handled = true;
        }

        /// <summary>
        /// Setting Text directly, as UI Automation's ValuePattern.SetValue does, replaces the one-way
        /// binding with a local value, even when the text is unchanged. Restore it on the next query
        /// change so the box keeps following QueryText.
        /// </summary>
        internal static void EnsureOneWayTextBinding(TextBox textBox, string propertyPath)
        {
            if (textBox.GetBindingExpression(TextBox.TextProperty) == null)
            {
                textBox.SetBinding(TextBox.TextProperty, new Binding(propertyPath) { Mode = BindingMode.OneWay });
            }
        }

        private void RestoreQueryTextBinding()
        {
            EnsureOneWayTextBinding(QueryTextBox, nameof(MainViewModel.QueryText));
        }

        private void QueryTextBox_KeyUp(object sender, KeyEventArgs e)
        {
            if (_viewModel.QueryText != QueryTextBox.Text)
            {
                BindingExpression be = QueryTextBox.GetBindingExpression(TextBox.TextProperty);
                be?.UpdateSource();
            }
        }

        private void QueryTextBox_OnPreviewDragOver(object sender, DragEventArgs e)
        {
            e.Handled = true;
        }

        #endregion

        #region Placeholder

        private void SetupPlaceholderText()
        {
            if (_settings.ShowPlaceholder)
            {
                QueryTextBox.TextChanged += QueryTextBox_TextChanged;
                QueryTextSuggestionBox.TextChanged += QueryTextSuggestionBox_TextChanged;
                SetPlaceholderText();
            }
            else
            {
                QueryTextBox.TextChanged -= QueryTextBox_TextChanged;
                QueryTextSuggestionBox.TextChanged -= QueryTextSuggestionBox_TextChanged;
                QueryTextPlaceholderBox.Visibility = Visibility.Collapsed;
            }
        }

        private void QueryTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SetPlaceholderText();
        }

        private void QueryTextSuggestionBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            SetPlaceholderText();
        }

        private void SetPlaceholderText()
        {
            var queryText = QueryTextBox.Text;
            var suggestionText = QueryTextSuggestionBox.Text;
            QueryTextPlaceholderBox.Visibility = string.IsNullOrEmpty(queryText) && string.IsNullOrEmpty(suggestionText) ? Visibility.Visible : Visibility.Collapsed;
        }

        #endregion
    }
}
