using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace Flow.Launcher.SearchFilters;

/// <summary>
/// Popup for the <c>content:</c> filter. The text is committed once on Enter/Apply, so typing here
/// never triggers a file-reading search per keystroke.
/// </summary>
public partial class QueryFilterContentPicker : UserControl
{
    public static readonly DependencyProperty ChipFillProperty = DependencyProperty.Register(
        nameof(ChipFill), typeof(Brush), typeof(QueryFilterContentPicker));

    public static readonly DependencyProperty ChipFillHoverProperty = DependencyProperty.Register(
        nameof(ChipFillHover), typeof(Brush), typeof(QueryFilterContentPicker));

    public static readonly DependencyProperty ChipTextProperty = DependencyProperty.Register(
        nameof(ChipText), typeof(Brush), typeof(QueryFilterContentPicker));

    public static readonly DependencyProperty ChipStrokeProperty = DependencyProperty.Register(
        nameof(ChipStroke), typeof(Brush), typeof(QueryFilterContentPicker));

    public static readonly DependencyProperty PanelFillProperty = DependencyProperty.Register(
        nameof(PanelFill), typeof(Brush), typeof(QueryFilterContentPicker));

    public static readonly DependencyProperty PanelStrokeProperty = DependencyProperty.Register(
        nameof(PanelStroke), typeof(Brush), typeof(QueryFilterContentPicker));

    public static readonly DependencyProperty FieldFillProperty = DependencyProperty.Register(
        nameof(FieldFill), typeof(Brush), typeof(QueryFilterContentPicker));

    public QueryFilterContentPicker()
    {
        InitializeComponent();
    }

    public Brush ChipFill
    {
        get => (Brush)GetValue(ChipFillProperty);
        set => SetValue(ChipFillProperty, value);
    }

    public Brush ChipFillHover
    {
        get => (Brush)GetValue(ChipFillHoverProperty);
        set => SetValue(ChipFillHoverProperty, value);
    }

    public Brush ChipText
    {
        get => (Brush)GetValue(ChipTextProperty);
        set => SetValue(ChipTextProperty, value);
    }

    public Brush ChipStroke
    {
        get => (Brush)GetValue(ChipStrokeProperty);
        set => SetValue(ChipStrokeProperty, value);
    }

    public Brush PanelFill
    {
        get => (Brush)GetValue(PanelFillProperty);
        set => SetValue(PanelFillProperty, value);
    }

    public Brush PanelStroke
    {
        get => (Brush)GetValue(PanelStrokeProperty);
        set => SetValue(PanelStrokeProperty, value);
    }

    public Brush FieldFill
    {
        get => (Brush)GetValue(FieldFillProperty);
        set => SetValue(FieldFillProperty, value);
    }

    public event EventHandler CloseRequested;

    internal void ApplyPalette(QueryFilterChipBrushes palette)
    {
        if (palette.Fill is null)
        {
            return;
        }

        ChipFill = palette.Fill;
        ChipFillHover = palette.FillHover;
        ChipText = palette.Text;
        ChipStroke = palette.Stroke;
        PanelFill = palette.PanelFill;
        PanelStroke = palette.PanelStroke;
        FieldFill = palette.FieldFill;
    }

    public void Bind(QueryFilterItemViewModel item)
    {
        DataContext = item;
        ContentBox.Text = item.CurrentValue ?? string.Empty;
        ContentBox.IsEnabled = item.IsAvailable;
        HintText.SetResourceReference(
            TextBlock.TextProperty,
            item.IsAvailable ? "searchFilter_content_hint" : "searchFilter_content_needScope");
        HintText.Opacity = item.IsAvailable ? 0.78 : 1.0;
        UpdateApplyState();
    }

    /// <summary>Moves keyboard focus into the text box once the popup is shown.</summary>
    internal void FocusInput()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible)
            {
                return;
            }

            if (ContentBox.IsEnabled)
            {
                ContentBox.Focus();
                Keyboard.Focus(ContentBox);
                ContentBox.SelectAll();
            }
            else if (ClearButton is { IsVisible: true, IsEnabled: true, Focusable: true })
            {
                ClearButton.Focus();
                Keyboard.Focus(ClearButton);
            }
            else
            {
                Focus();
                Keyboard.Focus(this);
            }
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
        }
    }

    private void OnContentBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Apply();
            e.Handled = true;
        }
    }

    private void OnContentBoxTextChanged(object sender, TextChangedEventArgs e) => UpdateApplyState();

    private void OnApplyClick(object sender, RoutedEventArgs e) => Apply();

    private void OnClearClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is QueryFilterItemViewModel item)
        {
            item.SetContentCommand.Execute(string.Empty);
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateApplyState()
    {
        ApplyButton.IsEnabled = ContentBox.IsEnabled && QueryFilterContentValue.TryNormalize(ContentBox.Text, out _);
    }

    private void Apply()
    {
        if (DataContext is not QueryFilterItemViewModel item || !item.IsAvailable)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ContentBox.Text))
        {
            item.SetContentCommand.Execute(string.Empty);
        }
        else if (QueryFilterContentValue.TryNormalize(ContentBox.Text, out var value))
        {
            item.SetContentCommand.Execute(value);
        }

        CloseRequested?.Invoke(this, EventArgs.Empty);
    }
}
