using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Flow.Launcher.SearchFilters;

public partial class QueryFilterExtensionPicker : UserControl
{
    public static readonly DependencyProperty ChipFillProperty = DependencyProperty.Register(
        nameof(ChipFill), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty ChipFillHoverProperty = DependencyProperty.Register(
        nameof(ChipFillHover), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty ChipTextProperty = DependencyProperty.Register(
        nameof(ChipText), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty ChipStrokeProperty = DependencyProperty.Register(
        nameof(ChipStroke), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty ChipSelectedFillProperty = DependencyProperty.Register(
        nameof(ChipSelectedFill), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty ChipSelectedTextProperty = DependencyProperty.Register(
        nameof(ChipSelectedText), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty PanelFillProperty = DependencyProperty.Register(
        nameof(PanelFill), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty PanelStrokeProperty = DependencyProperty.Register(
        nameof(PanelStroke), typeof(Brush), typeof(QueryFilterExtensionPicker));

    public static readonly DependencyProperty FieldFillProperty = DependencyProperty.Register(
        nameof(FieldFill), typeof(Brush), typeof(QueryFilterExtensionPicker));

    private static readonly FontFamily IconFont = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private readonly List<Button> _tiles = [];
    private QueryFilterItemViewModel _item;
    private QueryFilterCustomExtensions _customExtensions;

    public QueryFilterExtensionPicker()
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

    public Brush ChipSelectedFill
    {
        get => (Brush)GetValue(ChipSelectedFillProperty);
        set => SetValue(ChipSelectedFillProperty, value);
    }

    public Brush ChipSelectedText
    {
        get => (Brush)GetValue(ChipSelectedTextProperty);
        set => SetValue(ChipSelectedTextProperty, value);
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
        ChipSelectedFill = palette.SelectedFill;
        ChipSelectedText = palette.SelectedText;
        PanelFill = palette.PanelFill;
        PanelStroke = palette.PanelStroke;
        FieldFill = palette.FieldFill;
        RefreshTiles();
    }

    public void Bind(QueryFilterItemViewModel item)
    {
        _item = item;
        _customExtensions ??= new QueryFilterCustomExtensions();
        CustomExtensionInput.Clear();
        AnyButton.Content = Localize.searchFilter_any();
        BuildGroups();
        RefreshTiles();
    }

    internal void FocusFirstControl()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsVisible)
            {
                return;
            }

            if (AnyButton is { IsVisible: true, IsEnabled: true, Focusable: true })
            {
                AnyButton.Focus();
                Keyboard.Focus(AnyButton);
            }
            else
            {
                Focus();
                Keyboard.Focus(this);
            }
        }, DispatcherPriority.Input);
    }

    private void BuildGroups()
    {
        GroupsHost.Children.Clear();
        _tiles.Clear();
        _tiles.Add(AnyButton);

        foreach (var (key, extensions) in QueryFilterCatalog.ExtensionGroups)
        {
            GroupsHost.Children.Add(new TextBlock
            {
                Text = QueryFilterLabels.ExtensionGroup(key),
                Margin = new Thickness(0, 4, 0, 8),
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = ChipText
            });

            var wrap = new WrapPanel();
            foreach (var extension in extensions)
            {
                var check = new TextBlock
                {
                    Text = "\uE73E",
                    FontFamily = IconFont,
                    FontSize = 11,
                    Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                };
                var label = new TextBlock
                {
                    Text = extension,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var content = new StackPanel { Orientation = Orientation.Horizontal };
                content.Children.Add(check);
                content.Children.Add(label);

                var tile = new Button
                {
                    Content = content,
                    Tag = extension,
                    Style = (Style)FindResource("ExtensionTileStyle")
                };
                tile.Click += OnExtensionClick;
                wrap.Children.Add(tile);
                _tiles.Add(tile);
            }

            GroupsHost.Children.Add(wrap);
        }
    }

    private void OnExtensionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string extension } || _item is null)
        {
            return;
        }

        _item.SelectPresetCommand.Execute(extension);
        RefreshTiles();
        Dispatcher.BeginInvoke(RefreshTiles, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnAnyClick(object sender, RoutedEventArgs e)
    {
        _item?.SelectPresetCommand.Execute(string.Empty);
        RefreshTiles();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && CustomExtensionInput.IsKeyboardFocusWithin)
        {
            AddCustomExtension();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            CloseRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Left or Key.Right && !CustomExtensionInput.IsKeyboardFocusWithin)
        {
            var buttons = new List<Button>();
            CollectFocusableButtons(this, buttons);
            if (buttons.Count > 0)
            {
                var current = (e.OriginalSource as Button) ?? (Keyboard.FocusedElement as Button);
                var index = current is not null ? buttons.IndexOf(current) : -1;
                var step = e.Key == Key.Right ? 1 : -1;
                var nextIndex = index >= 0
                    ? (index + step + buttons.Count) % buttons.Count
                    : (e.Key == Key.Right ? 0 : buttons.Count - 1);
                buttons[nextIndex].Focus();
                Keyboard.Focus(buttons[nextIndex]);
                e.Handled = true;
            }
        }
    }

    private static void CollectFocusableButtons(DependencyObject root, List<Button> buttons)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button { IsVisible: true, IsEnabled: true, Focusable: true, IsTabStop: true } button)
            {
                buttons.Add(button);
            }

            CollectFocusableButtons(child, buttons);
        }
    }

    private void RefreshTiles()
    {
        var current = _item?.CurrentValue ?? string.Empty;
        var anySelected = _item is null || !_item.IsSelected;
        ApplyTile(AnyButton, anySelected);
        foreach (var tile in _tiles)
        {
            if (tile.Tag is not string extension)
            {
                continue;
            }

            ApplyTile(tile, QueryFilterExtensionValue.Contains(current, extension));
        }

        var hadCustomFocus = CustomSelections.IsKeyboardFocusWithin;
        string focusedExtension = null;
        var focusedRemoveButton = false;
        if (hadCustomFocus && Keyboard.FocusedElement is Button focusedBtn && IsDescendantOf(CustomSelections, focusedBtn))
        {
            focusedExtension = focusedBtn.Tag as string;
            focusedRemoveButton = Equals(focusedBtn.Content, "×");
        }

        CustomSelections.Children.Clear();
        Button focusRestoreTarget = null;
        foreach (var extension in QueryFilterExtensionValue.Union(
                     (_customExtensions?.Values ?? []).Concat(QueryFilterExtensionValue.Parse(current)))
                     .Except(QueryFilterCatalog.ExtensionPresets, StringComparer.OrdinalIgnoreCase))
        {
            var tile = new Button
            {
                Content = extension,
                Tag = extension,
                Style = (Style)FindResource("ExtensionTileStyle")
            };
            tile.Click += OnExtensionClick;
            ApplyTile(tile, QueryFilterExtensionValue.Contains(current, extension));
            var remove = new Button
            {
                Content = "×",
                Tag = extension,
                Style = (Style)FindResource("ExtensionTileStyle"),
                MinWidth = 28,
                Padding = new Thickness(5, 7, 5, 7)
            };
            remove.SetResourceReference(ToolTipProperty, "searchFilter_extension_remove");
            remove.Click += OnRemoveCustomClick;
            ApplyTile(remove, false);
            var pair = new StackPanel { Orientation = Orientation.Horizontal };
            pair.Children.Add(tile);
            pair.Children.Add(remove);
            CustomSelections.Children.Add(pair);

            if (hadCustomFocus
                && focusedExtension is not null
                && string.Equals(extension, focusedExtension, StringComparison.OrdinalIgnoreCase))
            {
                focusRestoreTarget = focusedRemoveButton ? remove : tile;
            }
        }

        if (hadCustomFocus)
        {
            UIElement fallback = focusRestoreTarget;
            fallback ??= CustomExtensionInput is { IsVisible: true, IsEnabled: true, Focusable: true }
                ? CustomExtensionInput
                : AnyButton;
            fallback.Focus();
            Keyboard.Focus(fallback);
        }
    }

    private static bool IsDescendantOf(DependencyObject root, DependencyObject target)
    {
        var current = target;
        while (current is not null)
        {
            if (ReferenceEquals(current, root))
            {
                return true;
            }

            current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current);
        }

        return false;
    }

    private void OnRemoveCustomClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string extension } || _item is null)
        {
            return;
        }

        _customExtensions?.Remove(extension);
        if (QueryFilterExtensionValue.Contains(_item.CurrentValue, extension))
        {
            _item.SelectPresetCommand.Execute(extension);
        }
        RefreshTiles();
        Dispatcher.BeginInvoke(RefreshTiles, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void OnCustomInputMouseDown(object sender, MouseButtonEventArgs e)
    {
        Window.GetWindow(this)?.Activate();
        CustomExtensionInput.Focus();
        Keyboard.Focus(CustomExtensionInput);
    }

    private void OnAddCustomClick(object sender, RoutedEventArgs e) => AddCustomExtension();

    private void OnCustomTextChanged(object sender, TextChangedEventArgs e)
    {
        if (CustomError is not null)
        {
            CustomError.Visibility = Visibility.Collapsed;
        }
    }

    private void AddCustomExtension()
    {
        if (_item is null)
        {
            return;
        }

        if (!QueryFilterExtensionValue.TryNormalizeOne(CustomExtensionInput.Text, out var extension))
        {
            CustomError.Visibility = Visibility.Visible;
            return;
        }

        _customExtensions?.Add(extension);
        _item.AddExtensionCommand.Execute(extension);
        CustomExtensionInput.Clear();
        RefreshTiles();
        Dispatcher.BeginInvoke(RefreshTiles, System.Windows.Threading.DispatcherPriority.Background);
        CustomExtensionInput.Focus();
    }

    private void ApplyTile(Button tile, bool selected)
    {
        tile.Background = selected ? ChipSelectedFill : ChipFill;
        tile.Foreground = selected ? ChipSelectedText : ChipText;
        tile.BorderBrush = selected ? ChipSelectedFill : ChipStroke;

        if (tile.Content is not StackPanel { Children.Count: > 0 } panel)
        {
            return;
        }

        if (panel.Children[0] is TextBlock check)
        {
            check.Foreground = tile.Foreground;
            check.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        }

        if (panel.Children.Count > 1 && panel.Children[1] is TextBlock label)
        {
            label.Foreground = tile.Foreground;
        }
    }
}
