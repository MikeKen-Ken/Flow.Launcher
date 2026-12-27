using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using iNKORE.UI.WPF.Modern;
using Microsoft.Win32;

namespace Flow.Launcher.SearchFilters;

public partial class QueryFilterBar : UserControl
{
    private static readonly SolidColorBrush DefaultChipForeground = CreateFrozenBrush(Color.FromRgb(245, 245, 245));

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    public static readonly DependencyProperty ChipForegroundProperty = DependencyProperty.Register(
        nameof(ChipForeground),
        typeof(Brush),
        typeof(QueryFilterBar),
        new PropertyMetadata(DefaultChipForeground, OnPaletteSourceChanged));

    public static readonly DependencyProperty ChipFillProperty = DependencyProperty.Register(
        nameof(ChipFill), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty ChipFillHoverProperty = DependencyProperty.Register(
        nameof(ChipFillHover), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty ChipTextProperty = DependencyProperty.Register(
        nameof(ChipText), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty ChipStrokeProperty = DependencyProperty.Register(
        nameof(ChipStroke), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty ChipSelectedFillProperty = DependencyProperty.Register(
        nameof(ChipSelectedFill), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty ChipSelectedTextProperty = DependencyProperty.Register(
        nameof(ChipSelectedText), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty PanelFillProperty = DependencyProperty.Register(
        nameof(PanelFill), typeof(Brush), typeof(QueryFilterBar));

    public static readonly DependencyProperty PanelStrokeProperty = DependencyProperty.Register(
        nameof(PanelStroke), typeof(Brush), typeof(QueryFilterBar));

    public QueryFilterBar()
    {
        InitializeComponent();
        SizePickerControl.CloseRequested += OnPickerCloseRequested;
        ExtensionPickerControl.CloseRequested += OnPickerCloseRequested;
        ContentPickerControl.CloseRequested += OnPickerCloseRequested;
        FiltersPopup.Closed += (_, _) => OnPickerClosed();
        SizePickerPopup.Closed += (_, _) => OnPickerClosed();
        ExtensionPickerPopup.Closed += (_, _) => OnPickerClosed();
        ContentPickerPopup.Closed += (_, _) => OnPickerClosed();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
        RefreshPalette();
    }

    public Brush ChipForeground
    {
        get => (Brush)GetValue(ChipForegroundProperty);
        set => SetValue(ChipForegroundProperty, value);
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

    private QueryFilterChipBrushes _palette;
    private Button _filtersButton;

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.Current.ActualApplicationThemeChanged -= OnThemeChanged;
        ThemeManager.Current.ActualApplicationThemeChanged += OnThemeChanged;
        RefreshPalette();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        ThemeManager.Current.ActualApplicationThemeChanged -= OnThemeChanged;
        HookPickerOutsideClick(false);
    }

    private void OnThemeChanged(ThemeManager sender, object args)
    {
        try
        {
            RefreshPalette();
        }
        catch (Exception e)
        {
            App.API.LogError(nameof(QueryFilterBar), $"Failed to refresh filter chip palette: {e.Message}");
        }
    }

    private static void OnPaletteSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is QueryFilterBar bar)
        {
            bar.RefreshPalette();
        }
    }

    private void RefreshPalette()
    {
        var text = BrushColor(ChipForeground, Color.FromRgb(245, 245, 245));
        var surface = FindSurfaceColor();
        var accent = BrushColor(
            TryFindResource("SystemAccentColorLight1Brush") as Brush
            ?? TryFindResource("BasicSystemAccentColor") as Brush,
            QueryFilterChipPalette.FallbackAccentColor);

        _palette = QueryFilterChipPalette.Create(text, surface, accent);
        ChipFill = _palette.Fill;
        ChipFillHover = _palette.FillHover;
        ChipText = _palette.Text;
        ChipStroke = _palette.Stroke;
        ChipSelectedFill = _palette.SelectedFill;
        ChipSelectedText = _palette.SelectedText;
        PanelFill = _palette.PanelFill;
        PanelStroke = _palette.PanelStroke;
        SizePickerControl?.ApplyPalette(_palette);
        ExtensionPickerControl?.ApplyPalette(_palette);
        ContentPickerControl?.ApplyPalette(_palette);
    }

    private Color FindSurfaceColor()
    {
        DependencyObject current = this;
        while (current is not null)
        {
            if (current is Border { Background: SolidColorBrush { Color.A: > 24 } solid })
            {
                return solid.Color;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        if (TryFindResource("Color01B") is SolidColorBrush chrome)
        {
            return chrome.Color;
        }

        return QueryFilterChipPalette.FallbackSurface;
    }

    private static Color BrushColor(Brush brush, Color fallback) =>
        brush is SolidColorBrush solid ? solid.Color : fallback;

    private void OnFilterChipClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.DataContext is not QueryFilterItemViewModel item)
        {
            return;
        }

        if (item.UsesSizePicker)
        {
            OpenSizePicker(button, item);
            return;
        }

        if (item.UsesFolderPicker)
        {
            if (item.IsSelected)
            {
                ShowPathMenu(button, item);
            }
            else
            {
                OpenFolderPicker(item);
            }

            return;
        }

        if (item.UsesMultiSelect)
        {
            OpenExtensionPicker(button, item);
            return;
        }

        if (item.UsesContentPicker)
        {
            OpenContentPicker(button, item);
            return;
        }

        if (!item.HasPresets)
        {
            item.ActivateCommand.Execute(null);
            RestoreQueryBoxFocus();
            return;
        }

        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom
        };

        foreach (var preset in item.Presets)
        {
            menu.Items.Add(new MenuItem
            {
                Header = preset.Label,
                IsChecked = preset.IsSelected,
                Command = item.SelectPresetCommand,
                CommandParameter = preset.Value
            });
        }

        menu.Closed += (_, _) => RestoreQueryBoxFocus();
        menu.IsOpen = true;
    }

    private void OnFiltersButtonLoaded(object sender, RoutedEventArgs e)
    {
        _filtersButton = (Button)sender;
        FiltersPopup.PlacementTarget = _filtersButton;
    }

    private void OnFiltersButtonClick(object sender, RoutedEventArgs e)
    {
        _filtersButton = (Button)sender;
        FiltersPopup.PlacementTarget = _filtersButton;
        if (FiltersPopup.IsOpen)
        {
            FiltersPopup.IsOpen = false;
            return;
        }

        SizePickerPopup.IsOpen = false;
        ExtensionPickerPopup.IsOpen = false;
        ContentPickerPopup.IsOpen = false;
        FiltersPopup.IsOpen = true;
        HookPickerOutsideClick(true);
        FocusFiltersPanelAsync();
    }

    private void OnFilterBarKeyDown(object sender, KeyEventArgs e)
    {
        HandlePopupKeyDownGuard(e);
    }

    internal bool HandlePopupKeyDownGuard(KeyEventArgs e, ModifierKeys? overrideModifiers = null)
    {
        if (!AnyPopupOpen)
        {
            return false;
        }

        var effectiveKey = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = overrideModifiers ?? e.KeyboardDevice?.Modifiers ?? Keyboard.Modifiers;
        if (ShouldBlockPopupKeyDown(effectiveKey, modifiers))
        {
            e.Handled = true;
            return true;
        }

        return false;
    }

    internal static bool ShouldBlockPopupKeyDown(Key key, ModifierKeys modifiers)
    {
        var ctrl = (modifiers & ModifierKeys.Control) != 0;
        var alt = (modifiers & ModifierKeys.Alt) != 0;
        var shift = (modifiers & ModifierKeys.Shift) != 0;

        return key switch
        {
            Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Delete or Key.Enter or Key.Tab => true,
            Key.Back when ctrl => true,
            Key.Home or Key.End when alt => true,
            Key.H or Key.X when ctrl && shift => true,
            >= Key.D0 and <= Key.D9 when alt || ctrl => true,
            _ => false
        };
    }

    private void OnFiltersPanelPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && HandleEscapeKey())
        {
            e.Handled = true;
        }
    }

    private void OnFilterBarPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (AnyPopupOpen)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            RestoreQueryBoxFocus();
            e.Handled = true;
            return;
        }

        if (e.Key is Key.Left or Key.Right && e.OriginalSource is Button focusedButton)
        {
            var focusableButtons = new List<Button>();
            CollectFocusableButtons(this, focusableButtons);
            var index = focusableButtons.IndexOf(focusedButton);
            if (index >= 0 && focusableButtons.Count > 0)
            {
                var step = e.Key == Key.Right ? 1 : -1;
                var nextIndex = (index + step + focusableButtons.Count) % focusableButtons.Count;
                focusableButtons[nextIndex].Focus();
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

    private void OnHistorySearchClick(object sender, RoutedEventArgs e)
    {
        CloseAllPopups();
        if (DataContext is QueryFilterBarViewModel bar)
        {
            bar.ToggleHistorySearch();
        }

        RestoreQueryBoxFocus();
    }

    private void OnClearAllFiltersClick(object sender, RoutedEventArgs e)
    {
        CloseAllPopups();
        if (DataContext is QueryFilterBarViewModel bar)
        {
            bar.ClearAllFilters();
        }

        RestoreQueryBoxFocus();
    }

    private void OnQuickExtensionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: QueryFilterQuickExtensionViewModel quick }
            || DataContext is not QueryFilterBarViewModel bar)
        {
            return;
        }

        bar.ToggleQuickExtension(quick.Extension);
        RestoreQueryBoxFocus();
    }

    private void OpenSizePicker(Button button, QueryFilterItemViewModel item)
    {
        SizePickerPopup.IsOpen = false;
        ExtensionPickerPopup.IsOpen = false;
        ContentPickerPopup.IsOpen = false;
        SizePickerControl.ApplyPalette(_palette);
        SizePickerControl.Bind(item);
        SizePickerPopup.PlacementTarget = button;
        SizePickerPopup.IsOpen = true;
        HookPickerOutsideClick(true);
        FocusElementAsync(SizePickerControl);
    }

    private void OpenExtensionPicker(Button button, QueryFilterItemViewModel item)
    {
        SizePickerPopup.IsOpen = false;
        if (ExtensionPickerPopup.IsOpen)
        {
            ExtensionPickerPopup.IsOpen = false;
        }

        ExtensionPickerControl.ApplyPalette(_palette);
        ExtensionPickerControl.Bind(item);
        ExtensionPickerPopup.PlacementTarget = button;
        ExtensionPickerPopup.IsOpen = true;
        HookPickerOutsideClick(true);
        FocusElementAsync(ExtensionPickerControl);
    }

    private void OpenContentPicker(Button button, QueryFilterItemViewModel item)
    {
        SizePickerPopup.IsOpen = false;
        ExtensionPickerPopup.IsOpen = false;
        ContentPickerControl.ApplyPalette(_palette);
        ContentPickerControl.Bind(item);
        ContentPickerPopup.PlacementTarget = button;
        ContentPickerPopup.IsOpen = true;
        HookPickerOutsideClick(true);
        ContentPickerControl.FocusInput();
    }

    private void HookPickerOutsideClick(bool enable)
    {
        if (Window.GetWindow(this) is not Window window)
        {
            return;
        }

        window.PreviewMouseDown -= OnWindowPreviewMouseDownForPicker;
        window.Deactivated -= OnWindowDeactivatedForPicker;
        window.IsVisibleChanged -= OnWindowIsVisibleChangedForPicker;
        window.PreviewKeyDown -= OnWindowPreviewKeyDownForPicker;
        if (enable)
        {
            window.PreviewMouseDown += OnWindowPreviewMouseDownForPicker;
            window.Deactivated += OnWindowDeactivatedForPicker;
            window.IsVisibleChanged += OnWindowIsVisibleChangedForPicker;
            window.PreviewKeyDown += OnWindowPreviewKeyDownForPicker;
        }
    }

    // Esc while a filter popup is open must only close the popup; otherwise the main window's
    // Esc binding hides the whole launcher and drops the query.
    private void OnWindowPreviewKeyDownForPicker(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && HandleEscapeKey())
        {
            e.Handled = true;
        }
    }

    private void OnWindowDeactivatedForPicker(object sender, EventArgs e) => CloseAllPopups();

    private void OnWindowIsVisibleChangedForPicker(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is false)
        {
            CloseAllPopups();
        }
    }

    private void CloseSubPickers()
    {
        SizePickerPopup.IsOpen = false;
        ExtensionPickerPopup.IsOpen = false;
        ContentPickerPopup.IsOpen = false;
    }

    private void CloseAllPopups()
    {
        FiltersPopup.IsOpen = false;
        CloseSubPickers();
    }

    internal bool HandleEscapeKey()
    {
        if (!AnyPopupOpen)
        {
            return false;
        }

        if (AnySubPickerOpen)
        {
            CloseSubPickers();
            if (FiltersPopup.IsOpen)
            {
                HookPickerOutsideClick(true);
                FocusFiltersPanelAsync();
            }
            else
            {
                RestoreQueryBoxFocus();
            }

            return true;
        }

        if (FiltersPopup.IsOpen)
        {
            FiltersPopup.IsOpen = false;
            RestoreQueryBoxFocus();
            return true;
        }

        return false;
    }

    private void FocusFiltersPanelAsync()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!FiltersPopup.IsOpen)
            {
                return;
            }

            var buttons = new List<Button>();
            CollectFocusableButtons(FiltersPanel, buttons);
            if (buttons.FirstOrDefault() is { } firstButton)
            {
                firstButton.Focus();
                Keyboard.Focus(firstButton);
            }
            else
            {
                FiltersPanel.Focus();
                Keyboard.Focus(FiltersPanel);
            }
        }, DispatcherPriority.Input);
    }

    private void FocusElementAsync(UIElement element)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (element.IsVisible)
            {
                element.Focus();
                Keyboard.Focus(element);
            }
        }, DispatcherPriority.Input);
    }

    private void OnWindowPreviewMouseDownForPicker(object sender, MouseButtonEventArgs e)
    {
        if (!AnyPopupOpen || e.OriginalSource is not DependencyObject source || IsInside(_filtersButton, source))
        {
            return;
        }

        if (FiltersPopup.IsOpen && IsInside(FiltersPanel, source))
        {
            return;
        }

        if (SizePickerPopup.IsOpen && IsInside(SizePickerControl, source))
        {
            return;
        }

        if (ExtensionPickerPopup.IsOpen && IsInside(ExtensionPickerControl, source))
        {
            return;
        }

        if (ContentPickerPopup.IsOpen && IsInside(ContentPickerControl, source))
        {
            return;
        }

        CloseAllPopups();
    }

    internal bool IsPopupOpen => AnyPopupOpen;

    internal bool AnySubPickerOpen =>
        SizePickerPopup.IsOpen || ExtensionPickerPopup.IsOpen || ContentPickerPopup.IsOpen;

    private bool AnyPopupOpen =>
        FiltersPopup.IsOpen || AnySubPickerOpen;

    private void OnPickerClosed()
    {
        if (!AnyPopupOpen)
        {
            HookPickerOutsideClick(false);
            RestoreQueryBoxFocus();
        }
    }

    private static bool IsInside(DependencyObject root, DependencyObject source)
    {
        while (source is not null)
        {
            if (ReferenceEquals(source, root))
            {
                return true;
            }

            source = VisualTreeHelper.GetParent(source) ?? LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void ShowPathMenu(Button button, QueryFilterItemViewModel item)
    {
        var pickAfterClose = false;
        var menu = new ContextMenu
        {
            PlacementTarget = button,
            Placement = PlacementMode.Bottom
        };

        var changeItem = new MenuItem
        {
            Header = Localize.searchFilter_path_change()
        };
        changeItem.Click += (_, _) => pickAfterClose = true;
        menu.Items.Add(changeItem);
        menu.Items.Add(new MenuItem
        {
            Header = Localize.searchFilter_any(),
            Command = item.SetPathCommand,
            CommandParameter = string.Empty
        });

        menu.Closed += (_, _) =>
        {
            if (pickAfterClose)
            {
                OpenFolderPicker(item);
            }
            else
            {
                RestoreQueryBoxFocus();
            }
        };
        menu.IsOpen = true;
    }

    private void OpenFolderPicker(QueryFilterItemViewModel item)
    {
        var owner = Window.GetWindow(this);
        var mainWindow = owner as MainWindow;
        var wasTopmost = owner?.Topmost ?? false;

        // ShowDialog deactivates the owner. Suspend hide-on-lost-focus first so the
        // launcher stays up and the folder dialog remains usable.
        mainWindow?.SuspendHideOnLostFocus();
        if (owner is not null)
        {
            owner.Topmost = false;
        }

        try
        {
            var dialog = new OpenFolderDialog
            {
                Title = Localize.searchFilter_path_pick(),
                Multiselect = false
            };

            if (!string.IsNullOrEmpty(item.CurrentValue) && Directory.Exists(item.CurrentValue))
            {
                dialog.InitialDirectory = item.CurrentValue;
            }

            var confirmed = owner is null ? dialog.ShowDialog() : dialog.ShowDialog(owner);
            if (confirmed == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            {
                item.SetPathCommand.Execute(dialog.FolderName);
            }
        }
        finally
        {
            if (owner is not null)
            {
                owner.Topmost = wasTopmost;
            }

            RestoreQueryBoxFocus();
            mainWindow?.ResumeHideOnLostFocus();
        }
    }

    private void OnPickerCloseRequested(object sender, EventArgs e)
    {
        CloseSubPickers();
        if (FiltersPopup.IsOpen)
        {
            HookPickerOutsideClick(true);
            FocusFiltersPanelAsync();
        }
        else
        {
            RestoreQueryBoxFocus();
        }
    }

    private void RestoreQueryBoxFocus()
    {
        if (Window.GetWindow(this) is MainWindow mainWindow)
        {
            Keyboard.Focus(mainWindow.QueryTextBox);
        }
    }
}
