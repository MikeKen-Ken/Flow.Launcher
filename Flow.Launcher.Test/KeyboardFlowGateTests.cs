using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;
using CommunityToolkit.Mvvm.Input;
using Flow.Launcher.Converters;
using Flow.Launcher.Helper;
using Flow.Launcher.History;
using Flow.Launcher.Infrastructure;
using Flow.Launcher.Infrastructure.Hotkey;
using Flow.Launcher.Infrastructure.Storage;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.Plugin.Explorer.Search;
using Flow.Launcher.Plugin.Explorer.Search.DirectoryInfo;
using Flow.Launcher.Plugin.Explorer.Search.PrecisionMatching;
using Flow.Launcher.Plugin.Explorer.Search.QuickAccessLinks;
using Flow.Launcher.Plugin.SharedModels;
using Flow.Launcher.Resources.Controls;
using Flow.Launcher.SearchFilters;
using Flow.Launcher.Storage;
using Flow.Launcher.ViewModel;
using ICSharpCode.AvalonEdit;
using iNKORE.UI.WPF.Modern;
using iNKORE.UI.WPF.Modern.Controls;
using Moq;
using NUnit.Framework;
using ExplorerSettings = Flow.Launcher.Plugin.Explorer.Settings;

namespace Flow.Launcher.Test;

[TestFixture]
[Category("KeyboardFlowGate")]
[NonParallelizable]
public class KeyboardFlowGateTests
{
    [Test]
    public async Task QueryFilterBar_KeyboardReachable_PickersFocusable_AndStackedEscWorksAsync()
    {
        // 1. Verify Ctrl+Shift+F registration, validity, localization parity, and zero conflicts.
        var settings = new Settings();
        var registered = settings.RegisteredHotkeys;
        var focusFilterHotkeys = registered.Where(h => h.Hotkey.ToString() == "Ctrl + Shift + F").ToList();
        Assert.Multiple(() =>
        {
            Assert.That(focusFilterHotkeys, Has.Count.EqualTo(1),
                "Ctrl+Shift+F must be registered exactly once in Settings.RegisteredHotkeys.");
            Assert.That(focusFilterHotkeys[0].DescriptionResourceKey, Is.EqualTo("HotkeyFocusSearchFiltersDesc"));
            Assert.That(new HotkeyModel("Ctrl+Shift+F").Validate(validateKeyGestrue: true), Is.True);
        });

        var root = FindRepoRoot();
        var mainWindowDoc = XDocument.Load(Path.Combine(root, "Flow.Launcher", "MainWindow.xaml"));
        var keyBindings = mainWindowDoc.Descendants()
            .Where(e => e.Name.LocalName == "KeyBinding")
            .ToList();
        var focusBinding = keyBindings.SingleOrDefault(e =>
            string.Equals(e.Attribute("Key")?.Value, "F", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(e.Attribute("Modifiers")?.Value, "Ctrl+Shift", StringComparison.OrdinalIgnoreCase));
        Assert.That(focusBinding?.Attribute("Command")?.Value, Is.EqualTo("{Binding FocusFilterBarCommand}"),
            "MainWindow.xaml must bind Ctrl+Shift+F to FocusFilterBarCommand.");

        var hotkeyPaneDoc = XDocument.Load(Path.Combine(root, "Flow.Launcher", "SettingPages", "Views", "SettingsPaneHotkey.xaml"));
        var paneConflicts = hotkeyPaneDoc.Descendants()
            .Where(e => e.Name.LocalName is "HotkeyControl" or "HotkeyDisplay")
            .Select(e => e.Attribute("DefaultHotkey")?.Value ?? e.Attribute("Keys")?.Value)
            .Where(v => !string.IsNullOrEmpty(v))
            .Count(v => new HotkeyModel(v).ToString() == "Ctrl + Shift + F");
        Assert.That(paneConflicts, Is.EqualTo(0), "Ctrl+Shift+F must not collide with SettingsPaneHotkey presets.");

        var sysNs = XNamespace.Get("clr-namespace:System;assembly=mscorlib");
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        foreach (var lang in new[] { "en.xaml", "zh-cn.xaml" })
        {
            var dict = XDocument.Load(Path.Combine(root, "Flow.Launcher", "Languages", lang))
                .Descendants(sysNs + "String")
                .ToDictionary(e => e.Attribute(xNs + "Key")!.Value, e => e.Value);
            Assert.That(dict.ContainsKey("HotkeyFocusSearchFiltersDesc"), Is.True, $"{lang} missing HotkeyFocusSearchFiltersDesc.");
            Assert.That(dict["HotkeyFocusSearchFiltersDesc"], Is.Not.Empty);
        }

        Assert.Multiple(() =>
        {
            Assert.That(MainWindow.ShouldBlockKeyForFilterPopup(Key.F, ModifierKeys.Control | ModifierKeys.Shift), Is.True);
            Assert.That(QueryFilterBar.ShouldBlockPopupKeyDown(Key.F, ModifierKeys.Control | ModifierKeys.Shift), Is.True);
        });

        // 2. Real STA WPF keyboard flow: FocusFirstChip, Left/Right, 3 Pickers auto-focus, and stacked Esc.
        var previousApi = App.API;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        SetAppApi(api.Object);

        try
        {
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var savedResources = application.Resources;
                var savedWindow = application.MainWindow;
                var savedShutdownMode = application.ShutdownMode;

                QueryFilterBarViewModel barVmRef = null;
                var query = @"C:\temp\>";
                var barVm = new QueryFilterBarViewModel(settings, () => query, next =>
                {
                    query = next;
                    barVmRef?.SyncFromQuery(next);
                });
                barVmRef = barVm;
                barVm.SyncFromQuery(query);

                var queryBox = new TextBox { Width = 240, Text = query };
                var bar = new QueryFilterBar { DataContext = barVm, Width = 760 };
                var markdownViewer = new PreviewMarkdownScrollViewer
                {
                    Width = 400,
                    Height = 160,
                    Markdown = "```csharp\nvar code = 42;\n```"
                };

                var panel = new StackPanel();
                panel.Children.Add(queryBox);
                panel.Children.Add(bar);
                panel.Children.Add(markdownViewer);

                var window = new Window
                {
                    Width = 820,
                    Height = 460,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    Content = panel
                };

                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    application.Resources = LoadResources("en.xaml");
                    application.MainWindow = window;

                    window.Show();
                    window.Activate();
                    queryBox.Focus();
                    Keyboard.Focus(queryBox);
                    Pump(application.Dispatcher);

                    // Wire MainViewModel.FocusFilterBarCommand -> bar.FocusFirstChip().
                    var mainVm = CreateStubMainViewModel(settings, api.Object);
                    mainVm.MainWindowVisibilityStatus = true;
                    mainVm.FocusFilterBarRequested += () => bar.FocusFirstChip();
                    mainVm.FocusFilterBarCommand.Execute(null);
                    Pump(application.Dispatcher, DispatcherPriority.Input);

                    var barItemsControl = (ItemsControl)bar.FindName("BarItemsControl");
                    var chips = FindVisualChildren<Button>(barItemsControl)
                        .Where(b => b.IsVisible && b.IsEnabled && b.Focusable && b.IsTabStop)
                        .ToList();
                    Assert.That(chips, Has.Count.GreaterThanOrEqualTo(2));
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(chips[0]),
                        "FocusFilterBarCommand / FocusFirstChip() must focus the first enabled visible chip.");

                    // Arrow Right / Left navigates chips inside QueryFilterBar.
                    var source = PresentationSource.FromVisual(bar)!;
                    var rightArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Right)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = chips[0]
                    };
                    chips[0].RaiseEvent(rightArgs);
                    Assert.That(rightArgs.Handled, Is.True);
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(chips[1]),
                        "Right arrow on filter chip must move focus to next chip.");

                    var leftArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Left)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = chips[1]
                    };
                    chips[1].RaiseEvent(leftArgs);
                    Assert.That(leftArgs.Handled, Is.True);
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(chips[0]),
                        "Left arrow on filter chip must move focus back to previous chip.");

                    // Esc on focused chip with no popup open must be handled by QueryFilterBar (RestoreQueryBoxFocus).
                    var chipEscArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = chips[0]
                    };
                    chips[0].RaiseEvent(chipEscArgs);
                    Assert.That(chipEscArgs.Handled, Is.True,
                        "Esc while a filter bar chip is focused (no popup open) must be handled by QueryFilterBar.");

                    // Open FiltersPopup ("More").
                    var menuButton = FindVisualChildren<Button>(bar).Single(b => b.DataContext is QueryFilterMenuState);
                    menuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Input);

                    var filtersPopup = (Popup)bar.FindName("FiltersPopup");
                    var filtersPanel = (FrameworkElement)bar.FindName("FiltersPanel");
                    var extensionPopup = (Popup)bar.FindName("ExtensionPickerPopup");
                    var sizePopup = (Popup)bar.FindName("SizePickerPopup");
                    var contentPopup = (Popup)bar.FindName("ContentPickerPopup");
                    var extensionPicker = (QueryFilterExtensionPicker)bar.FindName("ExtensionPickerControl");
                    var sizePicker = (QueryFilterSizePicker)bar.FindName("SizePickerControl");
                    var contentPicker = (QueryFilterContentPicker)bar.FindName("ContentPickerControl");

                    Assert.That(filtersPopup.IsOpen, Is.True);
                    Assert.That(filtersPanel.IsKeyboardFocusWithin || filtersPanel.IsFocused, Is.True);

                    // Left / Right arrow key cycling inside FiltersPanel.
                    var panelButtons = FindVisualChildren<Button>(filtersPanel)
                        .Where(b => b.IsVisible && b.IsEnabled && b.Focusable && b.IsTabStop)
                        .ToList();
                    Assert.That(panelButtons, Has.Count.GreaterThanOrEqualTo(2));
                    panelButtons[0].Focus();
                    Keyboard.Focus(panelButtons[0]);
                    var panelSource = PresentationSource.FromVisual(filtersPanel)!;
                    var panelRightArgs = new KeyEventArgs(Keyboard.PrimaryDevice, panelSource, 0, Key.Right)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = panelButtons[0]
                    };
                    panelButtons[0].RaiseEvent(panelRightArgs);
                    Assert.That(panelRightArgs.Handled, Is.True);
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(panelButtons[1]),
                        "Right arrow inside FiltersPanel must move focus to next panel button.");

                    var panelLeftArgs = new KeyEventArgs(Keyboard.PrimaryDevice, panelSource, 0, Key.Left)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = panelButtons[1]
                    };
                    panelButtons[1].RaiseEvent(panelLeftArgs);
                    Assert.That(panelLeftArgs.Handled, Is.True);
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(panelButtons[0]),
                        "Left arrow inside FiltersPanel must move focus back to previous panel button.");

                    // 2a. ExtensionPicker Focusable, auto-focus AnyButton, Left/Right cycling, and custom tile toggle focus preservation.
                    var extButton = FindVisualChildren<Button>(bar)
                        .Single(b => b.DataContext is QueryFilterItemViewModel { Id: QueryFilterId.Extension });
                    extButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Input);

                    var anyButton = (Button)extensionPicker.FindName("AnyButton");
                    var tileButtons = FindVisualChildren<Button>(extensionPicker).Where(b => b.IsVisible).ToList();
                    Assert.Multiple(() =>
                    {
                        Assert.That(extensionPopup.IsOpen, Is.True);
                        Assert.That(extensionPicker.Focusable, Is.True);
                        Assert.That(tileButtons.All(b => b.Focusable), Is.True,
                            "All ExtensionPicker buttons must be Focusable.");
                        Assert.That(Keyboard.FocusedElement, Is.SameAs(anyButton),
                            "ExtensionPicker must auto-focus AnyButton on open.");
                    });

                    // Left / Right arrow cycling inside ExtensionPicker.
                    var extSource = PresentationSource.FromVisual(extensionPicker)!;
                    var focusableExtButtons = FindVisualChildren<Button>(extensionPicker)
                        .Where(b => b.IsVisible && b.IsEnabled && b.Focusable && b.IsTabStop)
                        .ToList();
                    Assert.That(focusableExtButtons, Has.Count.GreaterThanOrEqualTo(2));
                    var extRightArgs = new KeyEventArgs(Keyboard.PrimaryDevice, extSource, 0, Key.Right)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = focusableExtButtons[0]
                    };
                    focusableExtButtons[0].RaiseEvent(extRightArgs);
                    Assert.That(extRightArgs.Handled, Is.True);
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(focusableExtButtons[1]),
                        "Right arrow inside ExtensionPicker must move focus to next extension button.");

                    var extLeftArgs = new KeyEventArgs(Keyboard.PrimaryDevice, extSource, 0, Key.Left)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = focusableExtButtons[1]
                    };
                    focusableExtButtons[1].RaiseEvent(extLeftArgs);
                    Assert.That(extLeftArgs.Handled, Is.True);
                    Assert.That(Keyboard.FocusedElement, Is.SameAs(focusableExtButtons[0]),
                        "Left arrow inside ExtensionPicker must move focus back to AnyButton.");

                    // Custom extension toggle must preserve keyboard focus on the rebuilt custom tile inside CustomSelections.
                    var customExtInput = (TextBox)extensionPicker.FindName("CustomExtensionInput");
                    var customSelections = (Panel)extensionPicker.FindName("CustomSelections");
                    customExtInput.Text = "log";
                    customExtInput.Focus();
                    Keyboard.Focus(customExtInput);
                    var addEnterArgs = new KeyEventArgs(Keyboard.PrimaryDevice, extSource, 0, Key.Enter)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = customExtInput
                    };
                    customExtInput.RaiseEvent(addEnterArgs);
                    Pump(application.Dispatcher, DispatcherPriority.Background);

                    var customLogTile = FindVisualChildren<Button>(customSelections)
                        .FirstOrDefault(b => string.Equals(b.Tag as string, "log", StringComparison.OrdinalIgnoreCase) && !Equals(b.Content, "×"));
                    Assert.That(customLogTile, Is.Not.Null, "Custom 'log' tile must appear in CustomSelections.");
                    customLogTile!.Focus();
                    Keyboard.Focus(customLogTile);
                    customLogTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Background);
                    Assert.That(Keyboard.FocusedElement, Is.InstanceOf<Button>(),
                        "Toggling a custom extension tile must preserve Button focus instead of dropping focus.");
                    Assert.That(((Button)Keyboard.FocusedElement).Tag as string, Is.EqualTo("log"),
                        "Focus must stay on the rebuilt custom 'log' tile after RefreshTiles.");

                    Assert.That(bar.HandleEscapeKey(), Is.True);
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    Assert.Multiple(() =>
                    {
                        Assert.That(extensionPopup.IsOpen, Is.False);
                        Assert.That(filtersPopup.IsOpen, Is.True);
                        Assert.That(filtersPanel.IsKeyboardFocusWithin || filtersPanel.IsFocused, Is.True);
                    });

                    // 2b. SizePicker Focusable & auto-focus MinSlider + Esc back to FiltersPanel.
                    var sizeButton = FindVisualChildren<Button>(filtersPanel)
                        .Single(b => b.DataContext is QueryFilterItemViewModel { Id: QueryFilterId.Size });
                    sizeButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Input);

                    var minSlider = (Slider)sizePicker.FindName("MinSlider");
                    var sizeButtons = FindVisualChildren<Button>(sizePicker).Where(b => b.IsVisible).ToList();
                    Assert.Multiple(() =>
                    {
                        Assert.That(sizePopup.IsOpen, Is.True);
                        Assert.That(sizePicker.Focusable, Is.True);
                        Assert.That(sizeButtons.All(b => b.Focusable), Is.True,
                            "SizePicker action buttons must be Focusable.");
                        Assert.That(Keyboard.FocusedElement, Is.SameAs(minSlider),
                            "SizePicker must auto-focus MinSlider on open.");
                    });

                    Assert.That(bar.HandleEscapeKey(), Is.True);
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    Assert.Multiple(() =>
                    {
                        Assert.That(sizePopup.IsOpen, Is.False);
                        Assert.That(filtersPopup.IsOpen, Is.True);
                        Assert.That(filtersPanel.IsKeyboardFocusWithin || filtersPanel.IsFocused, Is.True);
                    });

                    // 2c. ContentPicker Focusable & auto-focus ContentBox + stacked Esc -> FiltersPanel -> QueryTextBox.
                    var contentButton = FindVisualChildren<Button>(filtersPanel)
                        .Single(b => b.DataContext is QueryFilterItemViewModel { Id: QueryFilterId.Content });
                    contentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Input);

                    var contentBox = (TextBox)contentPicker.FindName("ContentBox");
                    var applyButton = (Button)contentPicker.FindName("ApplyButton");
                    var clearButton = (Button)contentPicker.FindName("ClearButton");
                    Assert.Multiple(() =>
                    {
                        Assert.That(contentPopup.IsOpen, Is.True);
                        Assert.That(contentPicker.Focusable, Is.True);
                        Assert.That(applyButton.Focusable, Is.True);
                        Assert.That(clearButton.Focusable, Is.True);
                        Assert.That(Keyboard.FocusedElement, Is.SameAs(contentBox),
                            "ContentPicker must auto-focus ContentBox when scoped.");
                    });

                    // Stacked Esc level 1: ContentPicker -> FiltersPanel.
                    Assert.That(bar.HandleEscapeKey(), Is.True);
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    Assert.Multiple(() =>
                    {
                        Assert.That(contentPopup.IsOpen, Is.False);
                        Assert.That(filtersPopup.IsOpen, Is.True);
                        Assert.That(filtersPanel.IsKeyboardFocusWithin || filtersPanel.IsFocused, Is.True);
                    });

                    // Stacked Esc level 2: FiltersPanel -> closes FiltersPopup cleanly.
                    Assert.That(bar.HandleEscapeKey(), Is.True);
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    Assert.Multiple(() =>
                    {
                        Assert.That(filtersPopup.IsOpen, Is.False);
                        Assert.That(bar.IsPopupOpen, Is.False);
                    });

                    // 2d. Unscoped ContentPicker (ContentBox.IsEnabled == false) must auto-focus ClearButton.
                    barVm.ClearAllFilters();
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    menuButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    contentButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Pump(application.Dispatcher, DispatcherPriority.Input);
                    Assert.Multiple(() =>
                    {
                        Assert.That(contentPopup.IsOpen, Is.True);
                        Assert.That(contentBox.IsEnabled, Is.False);
                        Assert.That(Keyboard.FocusedElement, Is.SameAs(clearButton),
                            "Unscoped ContentPicker must auto-focus ClearButton when ContentBox is disabled.");
                    });
                    bar.HandleEscapeKey();
                    bar.HandleEscapeKey();
                    Pump(application.Dispatcher, DispatcherPriority.Input);

                    // 3. Markdown CodeBlock focused -> Esc returns focus to QueryTextBox without hiding MainWindow.
                    markdownViewer.UpdateLayout();
                    Pump(application.Dispatcher, DispatcherPriority.Loaded);
                    var textEditor = FindVisualChildren<TextEditor>(markdownViewer).FirstOrDefault();
                    Assert.That(textEditor, Is.Not.Null, "Expected AvalonEdit TextEditor inside Markdown code block.");

                    textEditor!.Focus();
                    textEditor.TextArea.Focus();
                    Keyboard.Focus(textEditor.TextArea);
                    Pump(application.Dispatcher);

                    Assert.That(PreviewMarkdownScrollViewer.IsCodeBlockFocused(Keyboard.FocusedElement), Is.True);

                    var escCommandInvoked = false;
                    var stubMainWindow = CreateStubMainWindowForOnKeyDown(queryBox, bar, mainVm);
                    typeof(MainViewModel).GetField("_escCommand", BindingFlags.Instance | BindingFlags.NonPublic)
                        ?.SetValue(mainVm, new AsyncRelayCommand(() =>
                        {
                            escCommandInvoked = true;
                            mainVm.MainWindowVisibilityStatus = false;
                            return Task.CompletedTask;
                        }));

                    var codeBlockEscArgs = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Escape)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = Keyboard.FocusedElement
                    };
                    InvokeMainWindowOnKeyDown(stubMainWindow, codeBlockEscArgs);

                    Assert.Multiple(() =>
                    {
                        Assert.That(codeBlockEscArgs.Handled, Is.True,
                            "Esc while code block is focused must be handled by MainWindow.OnKeyDown.");
                        Assert.That(Keyboard.FocusedElement, Is.SameAs(queryBox),
                            "Esc from Markdown code block must focus QueryTextBox.");
                        Assert.That(escCommandInvoked, Is.False);
                        Assert.That(mainVm.MainWindowVisibilityStatus, Is.True,
                            "Esc from Markdown code block must NOT hide MainWindow.");
                    });
                }
                finally
                {
                    barVm.Dispose();
                    window.Close();
                    application.Resources = savedResources;
                    application.MainWindow = savedWindow;
                    application.ShutdownMode = savedShutdownMode;
                }
            });
#pragma warning restore VSTHRD001
        }
        finally
        {
            SetAppApi(previousApi);
        }
    }

    [Test]
    public async Task HistoryMode_FooterPromisesHoldTrueAsync()
    {
        var previousApi = App.API;
        var tempDir = Path.Combine(Path.GetTempPath(), $"fl-kbflow-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);

        var zhSettings = new Settings
        {
            Language = "zh-cn",
            ShouldUsePinyin = true,
            QuerySearchPrecision = SearchPrecisionScore.Regular,
            HistoryStyle = HistoryStyle.LastOpened,
            ShowHomePage = false,
            ShowHistoryResultsForHomePage = false
        };
        var matcher = new StringMatcher(new PinyinAlphabet(zhSettings), zhSettings);

        MainViewModel mainVm = null;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key switch
        {
            "RunAsAdminHotkey" => "以管理员身份运行",
            "executeQuery" => "执行 {0}",
            "lastExecuteTime" => "上次执行 {0}",
            _ => key
        });
        api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
            .Returns((string query, string text) => matcher.FuzzyMatch(query, text));
        api.Setup(a => a.BackToQueryResults()).Callback(() => mainVm?.BackToQueryResults());
        api.Setup(a => a.ChangeQuery(It.IsAny<string>(), It.IsAny<bool>()))
            .Callback<string, bool>((q, _) => mainVm?.ChangeQueryText(q));
        SetAppApi(api.Object);

        try
        {
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(() =>
            {
                var savedResources = application.Resources;
                var savedWindow = application.MainWindow;
                var savedShutdownMode = application.ShutdownMode;

                var queryBox = new TextBox { Width = 300 };
                var bar = new QueryFilterBar();
                var host = new StackPanel();
                host.Children.Add(queryBox);
                host.Children.Add(bar);

                var window = new Window
                {
                    Width = 600,
                    Height = 200,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    Content = host
                };

                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    application.Resources = LoadResources("zh-cn.xaml");
                    application.MainWindow = window;

                    var historyStorage = new TempHistoryStorage(tempDir);

                    var codeHistory = new LastOpenedHistoryResult
                    {
                        Title = "Visual Studio Code",
                        SubTitle = @"C:\Apps\Code.exe",
                        Query = "code ext:exe",
                        PluginID = "program",
                        RecordKey = @"C:\Apps\Code.exe",
                        ExecutedDateTime = DateTime.Now.AddMinutes(-2),
                        Provenance = new HistoryProvenance
                        {
                            PluginName = "Program",
                            ActionLabel = "Open",
                            ActionKind = HistoryActionKind.Execute
                        }
                    };

                    var adminHistory = new LastOpenedHistoryResult
                    {
                        Title = "Windows Terminal",
                        SubTitle = @"C:\Apps\wt.exe",
                        Query = "wt",
                        PluginID = "program",
                        RecordKey = @"C:\Apps\wt.exe",
                        ExecutedDateTime = DateTime.Now.AddMinutes(-1),
                        Provenance = new HistoryProvenance
                        {
                            PluginName = "Program",
                            RunAsAdministrator = true
                        }
                    };

                    mainVm = CreateStubMainViewModel(zhSettings, api.Object, historyStorage, codeHistory, adminHistory);
                    window.Show();
                    window.Activate();
                    queryBox.Focus();
                    Keyboard.Focus(queryBox);
                    Pump(application.Dispatcher);

                    // Enter History mode with query matching Title and verify TitleHighlightData.
                    mainVm.QueryText = "Visual";
                    mainVm.QueryFilters.ToggleHistorySearch();
                    Assert.Multiple(() =>
                    {
                        Assert.That(mainVm.HistorySelected(), Is.True);
                        Assert.That(mainVm.History.Results.Select(r => r.Result.Title), Is.EqualTo(new[] { "Visual Studio Code" }));
                        Assert.That(mainVm.History.Results[0].Result.TitleHighlightData, Is.Not.Null.And.Not.Empty,
                            "QueryHistory() must populate TitleHighlightData on Title hits.");
                    });

                    // Match by Query.
                    mainVm.QueryText = "ext:exe";
                    mainVm.Query(false);
                    Assert.That(mainVm.History.Results.Select(r => r.Result.Title), Is.EqualTo(new[] { "Visual Studio Code" }));

                    // Match by Provenance.PluginName.
                    mainVm.QueryText = "Program";
                    mainVm.Query(false);
                    Assert.That(mainVm.History.Results, Has.Count.EqualTo(2));

                    // Match by elevated ActionLabel ("管理员" in "以管理员身份运行").
                    mainVm.QueryText = "管理员";
                    mainVm.Query(false);
                    Assert.That(mainVm.History.Results.Select(r => r.Result.Title), Is.EqualTo(new[] { "Windows Terminal" }));

                    // Prepare QueryTextBox with non-empty text "wt" in History mode.
                    mainVm.QueryText = "wt";
                    mainVm.Query(false);
                    Assert.That(mainVm.History.Results.Select(r => r.Result.Title), Is.EqualTo(new[] { "Windows Terminal" }));

                    var stubMainWindow = CreateStubMainWindowForOnKeyDown(queryBox, bar, mainVm);
                    var source = PresentationSource.FromVisual(queryBox)!;

                    // 1. Key.Left with SelectionLength > 0 (CaretIndex == 0) must NOT exit History.
                    queryBox.Text = "wt";
                    queryBox.Select(0, 2);
                    Assert.That(queryBox.CaretIndex, Is.EqualTo(0));
                    Assert.That(queryBox.SelectionLength, Is.EqualTo(2));

                    var leftWithSelection = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Left)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = queryBox
                    };
                    InvokeMainWindowOnKeyDown(stubMainWindow, leftWithSelection);
                    Assert.Multiple(() =>
                    {
                        Assert.That(leftWithSelection.Handled, Is.False);
                        Assert.That(mainVm.HistorySelected(), Is.True,
                            "Left arrow with active text selection must NOT exit History mode.");
                    });

                    // 2. CanRemoveSelectedHistoryItem & Key.Delete: false when caret not at end; true & deletes when caret at end.
                    Assert.That(mainVm.CanRemoveSelectedHistoryItem(isCaretAtEnd: false), Is.False);
                    Assert.That(mainVm.CanRemoveSelectedHistoryItem(isCaretAtEnd: true), Is.True);

                    queryBox.SelectionLength = 0;
                    queryBox.CaretIndex = 0; // NOT at end
                    var delNotAtEnd = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Delete)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = queryBox
                    };
                    InvokeMainWindowOnKeyDown(stubMainWindow, delNotAtEnd);
                    Assert.That(delNotAtEnd.Handled, Is.False);
                    Assert.That(mainVm.History.Results, Has.Count.EqualTo(1));

                    queryBox.CaretIndex = queryBox.Text.Length; // Caret at end
                    var delAtEnd = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Delete)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = queryBox
                    };
                    InvokeMainWindowOnKeyDown(stubMainWindow, delAtEnd);
                    var historyList = (Storage.History)typeof(MainViewModel)
                        .GetField("_history", BindingFlags.Instance | BindingFlags.NonPublic)!
                        .GetValue(mainVm)!;
                    Assert.Multiple(() =>
                    {
                        Assert.That(delAtEnd.Handled, Is.True);
                        Assert.That(mainVm.History.Results, Is.Empty);
                        Assert.That(historyList.LastOpenedHistoryItems, Has.Count.EqualTo(1));
                        Assert.That(historyList.LastOpenedHistoryItems[0].Title, Is.EqualTo("Visual Studio Code"));
                    });

                    // 3. Key.Right in History mode with non-empty QueryText & caret at end restores saved query.
                    mainVm.QueryText = "code";
                    mainVm.Query(false);
                    Assert.That(mainVm.History.SelectedItem?.Result.Title, Is.EqualTo("Visual Studio Code"));

                    queryBox.Text = "code";
                    queryBox.SelectionLength = 0;
                    queryBox.CaretIndex = queryBox.Text.Length;
                    var rightAtEnd = new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, Key.Right)
                    {
                        RoutedEvent = UIElement.PreviewKeyDownEvent,
                        Source = queryBox
                    };
                    InvokeMainWindowOnKeyDown(stubMainWindow, rightAtEnd);
                    Assert.Multiple(() =>
                    {
                        Assert.That(rightAtEnd.Handled, Is.True);
                        Assert.That(mainVm.QueryResultsSelected(), Is.True,
                            "Right arrow in History mode at caret end must restore query and return to Results.");
                        Assert.That(mainVm.QueryText, Is.EqualTo("code ext:exe"));
                    });
                }
                finally
                {
                    window.Close();
                    application.Resources = savedResources;
                    application.MainWindow = savedWindow;
                    application.ShutdownMode = savedShutdownMode;
                }
            });
#pragma warning restore VSTHRD001
        }
        finally
        {
            SetAppApi(previousApi);
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, true);
        }
    }

    [Test]
    public async Task ImeFriction_AlwaysStartEnOncePerActivation_AndNoGhostSuggestionAsync()
    {
        // 0. Verify MainWindow.xaml binds QueryTextBox PreferredIme* to ApplyEnglishImeOnActivation
        // and QueryTextSuggestionBox MultiBinding passes IsQueryResultsActive + IsImeComposing.
        var mainWindowDoc = XDocument.Load(Path.Combine(FindRepoRoot(), "Flow.Launcher", "MainWindow.xaml"));
        var xNs = XNamespace.Get("http://schemas.microsoft.com/winfx/2006/xaml");
        var queryBoxElem = mainWindowDoc.Descendants()
            .Single(e => e.Name.LocalName == "TextBox" && (e.Attribute(xNs + "Name")?.Value ?? e.Attribute("Name")?.Value) == "QueryTextBox");
        var suggestionBoxElem = mainWindowDoc.Descendants()
            .Single(e => e.Name.LocalName == "TextBox" && (e.Attribute(xNs + "Name")?.Value ?? e.Attribute("Name")?.Value) == "QueryTextSuggestionBox");
        var suggestionBindings = suggestionBoxElem.Descendants()
            .Where(e => e.Name.LocalName == "Binding")
            .Select(e => e.Attribute("Path")?.Value)
            .ToList();
        Assert.Multiple(() =>
        {
            Assert.That(queryBoxElem.Attribute("InputMethod.PreferredImeState")?.Value,
                Does.Contain("ApplyEnglishImeOnActivation"));
            Assert.That(queryBoxElem.Attribute("InputMethod.PreferredImeConversionMode")?.Value,
                Does.Contain("ApplyEnglishImeOnActivation"));
            Assert.That(suggestionBindings, Does.Contain("IsQueryResultsActive"));
            Assert.That(suggestionBindings, Does.Contain("IsImeComposing"));
        });

        var previousApi = App.API;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
        SetAppApi(api.Object);

        try
        {
            var application = await GetApplicationAsync();
#pragma warning disable VSTHRD001
            await application.Dispatcher.InvokeAsync(async () =>
            {
                var savedResources = application.Resources;
                var savedWindow = application.MainWindow;
                var savedShutdownMode = application.ShutdownMode;

                var settings = new Settings { AlwaysStartEn = true };
                var mainVm = CreateStubMainViewModel(settings, api.Object);
                mainVm.BypassLoadingOrExitingCheck = true;
                mainVm.MainWindowVisibilityStatus = false;
                mainVm.MainWindowVisibility = Visibility.Collapsed;
                mainVm.HideDelayAsync = static _ => Task.CompletedTask;

                var stateConverter = new BoolToIMEStateConverter();
                var modeConverter = new BoolToIMEConversionModeConverter();
                var suggestionConverter = new QuerySuggestionBoxConverter();

                var queryBox = new TextBox
                {
                    Width = 400,
                    FontSize = 16,
                    Text = "note"
                };
                var window = new Window
                {
                    Width = 500,
                    Height = 160,
                    Left = -10000,
                    Top = -10000,
                    ShowInTaskbar = false,
                    Content = queryBox
                };

                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    application.Resources = LoadResources("en.xaml");
                    application.MainWindow = window;

                    // 1. AlwaysStartEn one-shot on Hidden -> Show activation, verifying Show() sets ApplyEnglishImeOnActivation
                    // BEFORE MainWindowVisibilityStatus flips to true.
                    bool? applyImeWhenVisibilityFlipped = null;
                    mainVm.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(MainViewModel.MainWindowVisibilityStatus) && mainVm.MainWindowVisibilityStatus)
                            applyImeWhenVisibilityFlipped = mainVm.ApplyEnglishImeOnActivation;
                    };

                    mainVm.Show();
                    Assert.Multiple(() =>
                    {
                        Assert.That(applyImeWhenVisibilityFlipped, Is.True,
                            "Show() must set ApplyEnglishImeOnActivation BEFORE MainWindowVisibilityStatus flips to true.");
                        Assert.That(mainVm.ApplyEnglishImeOnActivation, Is.True,
                            "Hidden -> Show with AlwaysStartEn must arm ApplyEnglishImeOnActivation.");
                        Assert.That(stateConverter.Convert(mainVm.ApplyEnglishImeOnActivation, typeof(InputMethodState), null, CultureInfo.InvariantCulture),
                            Is.EqualTo(InputMethodState.Off));
                        Assert.That(modeConverter.Convert(mainVm.ApplyEnglishImeOnActivation, typeof(ImeConversionModeValues), null, CultureInfo.InvariantCulture),
                            Is.EqualTo(ImeConversionModeValues.Alphanumeric));
                    });

                    mainVm.ConsumeEnglishImeActivation();
                    Assert.Multiple(() =>
                    {
                        Assert.That(mainVm.ApplyEnglishImeOnActivation, Is.False,
                            "ConsumeEnglishImeActivation() must clear ApplyEnglishImeOnActivation.");
                        Assert.That(stateConverter.Convert(mainVm.ApplyEnglishImeOnActivation, typeof(InputMethodState), null, CultureInfo.InvariantCulture),
                            Is.EqualTo(InputMethodState.DoNotCare));
                        Assert.That(modeConverter.Convert(mainVm.ApplyEnglishImeOnActivation, typeof(ImeConversionModeValues), null, CultureInfo.InvariantCulture),
                            Is.EqualTo(ImeConversionModeValues.DoNotCare));
                    });

                    // Same-session Show() while already visible must NOT re-arm English IME.
                    mainVm.Show();
                    Assert.That(mainVm.ApplyEnglishImeOnActivation, Is.False,
                        "Same-session Show()/refocus while visible must keep ApplyEnglishImeOnActivation false.");

                    // HideAsync + Show re-arms English IME on next activation.
                    await mainVm.HideAsync(reset: false);
                    Assert.That(mainVm.ApplyEnglishImeOnActivation, Is.False);
                    mainVm.Show();
                    Assert.That(mainVm.ApplyEnglishImeOnActivation, Is.True,
                        "HideAsync() + Show() must re-arm ApplyEnglishImeOnActivation.");

                    // 2. QuerySuggestionBoxConverter ghost completion suppression.
                    window.Show();
                    window.UpdateLayout();

                    var selectedItem = new ResultViewModel(new Result { Title = "Notepad" }, settings);

                    var validSuggestion = suggestionConverter.Convert(
                        [queryBox, selectedItem, "note", true, false],
                        typeof(string),
                        null,
                        CultureInfo.InvariantCulture);
                    Assert.That(validSuggestion, Is.EqualTo("notepad"));

                    var suppressedInHistory = suggestionConverter.Convert(
                        [queryBox, selectedItem, "note", false, false],
                        typeof(string),
                        null,
                        CultureInfo.InvariantCulture);
                    Assert.That(suppressedInHistory, Is.EqualTo(string.Empty),
                        "Ghost suggestion must be suppressed when IsQueryResultsActive == false.");

                    var suppressedDuringIme = suggestionConverter.Convert(
                        [queryBox, selectedItem, "note", true, true],
                        typeof(string),
                        null,
                        CultureInfo.InvariantCulture);
                    Assert.That(suppressedDuringIme, Is.EqualTo(string.Empty),
                        "Ghost suggestion must be suppressed when IsImeComposing == true.");

                    // Verify MainWindow IME sync keeps IsImeComposing == true through PendingSyncAfterCommit.
                    var tracker = new ImeCompositionTracker();
                    tracker.OnPreviewTextInputStart("n");
                    Assert.That(tracker.IsComposing || tracker.PendingSyncAfterCommit, Is.True);

                    tracker.OnPreviewTextInput();
                    Assert.Multiple(() =>
                    {
                        Assert.That(tracker.IsComposing, Is.False);
                        Assert.That(tracker.PendingSyncAfterCommit, Is.True);
                        Assert.That(tracker.IsComposing || tracker.PendingSyncAfterCommit, Is.True,
                            "PendingSyncAfterCommit must keep IsImeComposing true until TextInput/TextChanged finishes.");
                    });

                    tracker.OnTextInput("你", "");
                    Assert.That(tracker.IsComposing || tracker.PendingSyncAfterCommit, Is.False);
                }
                finally
                {
                    window.Close();
                    application.Resources = savedResources;
                    application.MainWindow = savedWindow;
                    application.ShutdownMode = savedShutdownMode;
                }
            }).Task.Unwrap();
#pragma warning restore VSTHRD001
        }
        finally
        {
            SetAppApi(previousApi);
        }
    }

    [Test]
    public void ChinesePinyin_ShortInitials_ContinuousPinyin_MixedQuery_CjkWholeWord_FullWidthColon_AndHighlight()
    {
        // 1. Short initials (>= 55 & precision met under Regular=50).
        var zhSettings = new Settings
        {
            Language = "zh-cn",
            ShouldUsePinyin = true,
            UseDoublePinyin = false,
            UsePolyphonicPhraseOverrides = true,
            QuerySearchPrecision = SearchPrecisionScore.Regular
        };
        var matcher = new StringMatcher(new PinyinAlphabet(zhSettings), zhSettings);

        (string Query, string Target)[] shortInitialCases =
        [
            ("wy", "网易云音乐"),
            ("wx", "微信开发者工具"),
            ("tx", "腾讯会议桌面版"),
            ("hs", "清空回收站"),
            ("hs", "打开回收站"),
            ("yx", "切换游戏模式"),
            ("cj", "重新加载插件数据")
        ];

        Assert.Multiple(() =>
        {
            foreach (var (query, target) in shortInitialCases)
            {
                var match = matcher.FuzzyMatch(query, target);
                Assert.That(match.Success, Is.True, $"Expected '{query}' to match '{target}'.");
                Assert.That(match.IsSearchPrecisionScoreMet(), Is.True,
                    $"Expected '{query}' -> '{target}' to meet Regular(50) precision (Score={match.Score}).");
                Assert.That(match.RawScore, Is.GreaterThanOrEqualTo(55),
                    $"Expected '{query}' -> '{target}' RawScore >= 55 (got {match.RawScore}).");
            }

            // Negative guard: non-translated English acronyms must NOT receive the Chinese window floor.
            var englishMiss = matcher.FuzzyMatch("wt", "Windows Terminal From Microsoft Store");
            Assert.That(englishMiss.IsSearchPrecisionScoreMet(), Is.False,
                "English acronym 'wt' on long title must remain below Regular(50) threshold.");
        });

        // 2. Continuous full pinyin vs space-delimited pinyin (no space-split penalty).
        var tengxunContinuous = matcher.FuzzyMatch("tengxun", "腾讯");
        var tengxunSpaced = matcher.FuzzyMatch("teng xun", "腾讯");
        Assert.Multiple(() =>
        {
            Assert.That(tengxunContinuous.Success, Is.True);
            Assert.That(tengxunContinuous.RawScore, Is.GreaterThanOrEqualTo(120),
                $"Continuous 'tengxun' -> '腾讯' must score >= 120 without space penalty (got {tengxunContinuous.RawScore}).");
            Assert.That(Math.Abs(tengxunContinuous.RawScore - tengxunSpaced.RawScore), Is.LessThanOrEqualTo(15),
                $"Continuous ({tengxunContinuous.RawScore}) vs spaced ({tengxunSpaced.RawScore}) delta exceeded 15.");
        });

        // 3. XiaoHe double pinyin without space penalty ("wwxb" -> "微信").
        var xiaoHeSettings = new Settings
        {
            Language = "zh-cn",
            ShouldUsePinyin = true,
            UseDoublePinyin = true,
            DoublePinyinSchema = DoublePinyinSchemas.XiaoHe,
            UsePolyphonicPhraseOverrides = true,
            QuerySearchPrecision = SearchPrecisionScore.Regular
        };
        var xiaoHeMatcher = new StringMatcher(new PinyinAlphabet(xiaoHeSettings), xiaoHeSettings);
        var wwxbContinuous = xiaoHeMatcher.FuzzyMatch("wwxb", "微信");
        var wwxbSpaced = xiaoHeMatcher.FuzzyMatch("ww xb", "微信");
        Assert.Multiple(() =>
        {
            Assert.That(wwxbContinuous.Success, Is.True);
            Assert.That(wwxbContinuous.IsSearchPrecisionScoreMet(), Is.True);
            Assert.That(wwxbContinuous.RawScore, Is.GreaterThanOrEqualTo(120),
                $"XiaoHe 'wwxb' -> '微信' must score >= 120 (got {wwxbContinuous.RawScore}).");
            Assert.That(Math.Abs(wwxbContinuous.RawScore - wwxbSpaced.RawScore), Is.LessThanOrEqualTo(15));
        });

        // 4. Word-level mixed Chinese + English/Pinyin query ("设计 bg" -> "设计报告").
        var mixedMatch = matcher.FuzzyMatch("设计 bg", "设计报告");
        Assert.Multiple(() =>
        {
            Assert.That(mixedMatch.Success, Is.True);
            Assert.That(mixedMatch.IsSearchPrecisionScoreMet(), Is.True);
            Assert.That(mixedMatch.MatchData, Is.EqualTo(new[] { 0, 1, 2, 3 }),
                "Mixed query '设计 bg' must highlight both Chinese and Pinyin-matched characters in '设计报告'.");
        });

        // 5. SearchPrecisionMatcher.ContainsWholeWord CJK boundaries & English whole-word preservation.
        Assert.Multiple(() =>
        {
            Assert.That(
                SearchPrecisionMatcher.IsMatch(
                    new SearchResult { FullPath = @"C:\Docs\2026年度报告.pdf", Type = ResultType.File },
                    SearchPrecisionQuery.Parse("报告 match:word"),
                    enforceTypeAndExtensions: true),
                Is.True);
            Assert.That(
                SearchPrecisionMatcher.IsMatch(
                    new SearchResult { FullPath = @"C:\Docs\年度AI报告.pdf", Type = ResultType.File },
                    SearchPrecisionQuery.Parse("AI match:word"),
                    enforceTypeAndExtensions: true),
                Is.True);
            Assert.That(
                SearchPrecisionMatcher.IsMatch(
                    new SearchResult { FullPath = @"C:\Docs\knowledge.exe", Type = ResultType.File },
                    SearchPrecisionQuery.Parse("edge match:word"),
                    enforceTypeAndExtensions: true),
                Is.False);
        });

        // 6. Full-width colon '：' & unified match:*/case: routing.
        Assert.Multiple(() =>
        {
            Assert.That(QueryFilterCatalog.TryMatch("ext：pdf", out var filterId, out var filterVal), Is.True);
            Assert.That(filterId, Is.EqualTo(QueryFilterId.Extension));
            Assert.That(filterVal, Is.EqualTo("pdf"));

            var parsedFullWidth = SearchPrecisionQuery.Parse("report ext：pdf");
            Assert.That(parsedFullWidth.ProviderSearch, Is.EqualTo("report ext:pdf"));
            Assert.That(parsedFullWidth.MatchText, Is.EqualTo("report"));
            Assert.That(parsedFullWidth.Extensions, Is.EqualTo(new[] { "pdf" }));

            // path： and size： full-width colon parsing.
            Assert.That(QueryFilterCatalog.TryMatch(@"path：C:\Docs", out var pathId, out var pathVal), Is.True);
            Assert.That(pathId, Is.EqualTo(QueryFilterId.Path));
            Assert.That(pathVal, Is.EqualTo(@"C:\Docs"));

            Assert.That(QueryFilterCatalog.TryMatch("size：>1mb", out var sizeId, out var sizeVal), Is.True);
            Assert.That(sizeId, Is.EqualTo(QueryFilterId.Size));
            Assert.That(sizeVal, Is.EqualTo(">1mb"));

            var parsedPathSize = SearchPrecisionQuery.Parse(@"report path：C:\Docs size：>1mb");
            Assert.That(parsedPathSize.ProviderSearch, Is.EqualTo(@"report path:C:\Docs size:>1mb"));
            Assert.That(parsedPathSize.MatchText, Is.EqualTo("report"));

            // DirectoryInfoSearch strips full-width filter tokens while preserving non-filter Chinese colon text.
            Assert.That(DirectoryInfoSearch.ConstructSearchCriteria(@"C:\Docs\report ext：pdf"), Is.EqualTo("report*"));
            Assert.That(DirectoryInfoSearch.ConstructSearchCriteria(@"C:\Docs\注意：事项"), Is.EqualTo("注意：事项*"));

            // Unrelated Chinese colon text must not be corrupted.
            var parsedChineseProse = SearchPrecisionQuery.Parse("注意：事项");
            Assert.That(parsedChineseProse.ProviderSearch, Is.EqualTo("注意：事项"));

            Assert.That(
                QueryFilterSyntax.AnalyzeQueryFilters("report match:prefix", out var hasFilters1, out var execOnly1, out var stripped1),
                Is.True);
            Assert.That(hasFilters1, Is.True);
            Assert.That(execOnly1, Is.False);
            Assert.That(stripped1, Is.EqualTo("report"));

            Assert.That(
                QueryFilterSyntax.AnalyzeQueryFilters("app match:prefix ext:exe", out var hasFilters2, out var execOnly2, out var stripped2),
                Is.True);
            Assert.That(hasFilters2, Is.True);
            Assert.That(execOnly2, Is.False);
            Assert.That(stripped2, Is.EqualTo("app"));

            Assert.That(
                QueryFilterSyntax.AnalyzeQueryFilters("case: report", out var hasFilters3, out var execOnly3, out var stripped3),
                Is.True);
            Assert.That(hasFilters3, Is.True);
            Assert.That(execOnly3, Is.False);
            Assert.That(stripped3, Is.EqualTo("report"));
        });

        // 7. ResultManager MatchText highlighting strips filter tokens (e.g., ext:pdf).
        var previousContext = Flow.Launcher.Plugin.Explorer.Main.Context;
        var rmContextField = typeof(ResultManager).GetField("Context", BindingFlags.Static | BindingFlags.NonPublic)!;
        var rmSettingsProp = typeof(ResultManager).GetProperty("Settings", BindingFlags.Static | BindingFlags.NonPublic)!;
        var previousRmContext = rmContextField.GetValue(null);
        var previousRmSettings = rmSettingsProp.GetValue(null);

        try
        {
            var api = new Mock<IPublicAPI>();
            api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key);
            api.Setup(a => a.FuzzySearch(It.IsAny<string>(), It.IsAny<string>()))
                .Returns((string q, string t) => matcher.FuzzyMatch(q, t));
            var context = new PluginInitContext { API = api.Object };
            Flow.Launcher.Plugin.Explorer.Main.Context = context;
            ResultManager.Init(context, new ExplorerSettings());

            var result = ResultManager.CreateFileResult(@"C:\Docs\report.pdf", new Query { Search = "report ext:pdf" });
            Assert.That(result.TitleHighlightData, Is.EqualTo(new[] { 0, 1, 2, 3, 4, 5 }),
                "ResultManager must highlight MatchText ('report') rather than failing on raw 'report ext:pdf'.");

            // 8. QuickAccess.AccessLinkListMatched filters by structured filters and highlights MatchText.
            var quickAccessResults = QuickAccess.AccessLinkListMatched(
                new Query { Search = "report ext:pdf" },
                [
                    new AccessLink { Name = "report.pdf", Path = @"C:\Docs\report.pdf", Type = ResultType.File },
                    new AccessLink { Name = "report.txt", Path = @"C:\Docs\report.txt", Type = ResultType.File },
                    new AccessLink { Name = "notes.pdf", Path = @"C:\Docs\notes.pdf", Type = ResultType.File }
                ]);
            Assert.Multiple(() =>
            {
                Assert.That(quickAccessResults, Has.Count.EqualTo(1));
                Assert.That(quickAccessResults[0].Title, Is.EqualTo("report.pdf"));
                Assert.That(quickAccessResults[0].TitleHighlightData, Is.EqualTo(new[] { 0, 1, 2, 3, 4, 5 }));
            });
        }
        finally
        {
            Flow.Launcher.Plugin.Explorer.Main.Context = previousContext;
            rmContextField.SetValue(null, previousRmContext);
            rmSettingsProp.SetValue(null, previousRmSettings);
        }
    }

    [Test]
    public void MainViewModel_BatchNotificationCoalescing_FiresStatusNotificationOncePerBatch()
    {
        var previousApi = App.API;
        var api = new Mock<IPublicAPI>();
        api.Setup(a => a.GetTranslation(It.IsAny<string>())).Returns((string key) => key switch
        {
            "footer_resultsCount" => "{0} results",
            "footer_hint_results" => "Enter Open · → Actions · {0} Preview",
            _ => key
        });
        SetAppApi(api.Object);

        try
        {
            var settings = new Settings();
            var mainVm = CreateStubMainViewModel(settings, api.Object);

            // Wire the exact batch-coalescing event handlers used by MainViewModel constructor.
            var handleCollectionChanged = (System.Collections.Specialized.NotifyCollectionChangedEventHandler)Delegate.CreateDelegate(
                typeof(System.Collections.Specialized.NotifyCollectionChangedEventHandler),
                mainVm,
                typeof(MainViewModel).GetMethod("HandleResultsCollectionChanged", BindingFlags.Instance | BindingFlags.NonPublic)!);
            mainVm.Results.Results.CollectionChanged += handleCollectionChanged;
            mainVm.Results.BatchUpdateCompleted += mainVm.NotifyUiStatusChanged;

            // Seed 1 item so Results.Visibility is already Visible and FooterLeftText is "1 results" before measuring batch update notifications.
            mainVm.Results.AddResults([new Result { Title = "Seed", PluginID = "batch-plugin", Score = 1 }], "batch-plugin");
            Assert.That(mainVm.FooterLeftText, Is.EqualTo("1 results"));

            var footerLeftCount = 0;
            var footerHintCount = 0;
            mainVm.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(MainViewModel.FooterLeftText))
                    footerLeftCount++;
                else if (args.PropertyName == nameof(MainViewModel.FooterHintText))
                    footerHintCount++;
            };

            var batch = Enumerable.Range(0, 100)
                .Select(i => new Result { Title = $"Item-{i}", PluginID = "batch-plugin", Score = 100 - i })
                .ToList();
            mainVm.Results.AddResults(batch, "batch-plugin");

            Assert.Multiple(() =>
            {
                Assert.That(mainVm.Results.Results, Has.Count.EqualTo(100));
                Assert.That(mainVm.FooterLeftText, Is.EqualTo("100 results"));
                Assert.That(footerLeftCount, Is.EqualTo(1),
                    "100-item batch update must coalesce NotifyUiStatusChanged / FooterLeftText to exactly 1 notification per batch.");
                Assert.That(footerHintCount, Is.EqualTo(0),
                    "Unchanged FooterHintText must be suppressed by NotifyUiStatusChanged diff-check.");
            });
        }
        finally
        {
            SetAppApi(previousApi);
        }
    }

    private static MainViewModel CreateStubMainViewModel(
        Settings settings,
        IPublicAPI api,
        FlowLauncherJsonStorage<Storage.History> historyStorage = null,
        params LastOpenedHistoryResult[] historyItems)
    {
        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        SetVmField(vm, "<Settings>k__BackingField", settings);
        vm.ResultAreaColumn = 3;

        var results = new ResultsViewModel(settings, vm);
        var contextMenu = new ResultsViewModel(settings, vm);
        var history = new ResultsViewModel(settings, vm);

        SetVmField(vm, "<Results>k__BackingField", results);
        SetVmField(vm, "<ContextMenu>k__BackingField", contextMenu);
        SetVmField(vm, "<History>k__BackingField", history);
        SetVmField(vm, "_selectedResults", results);

        var historyData = new Storage.History();
        foreach (var item in historyItems)
            historyData.LastOpenedHistoryItems.Add(item);

        SetVmField(vm, "_historyItemsStorage", historyStorage);
        SetVmField(vm, "_history", historyData);
        SetVmField(vm, "_queryTextBeforeLeaveResults", string.Empty);
        SetVmField(vm, "_queryText", string.Empty);
        SetVmField(vm, "_lastQuery", new Query());
        SetVmField(vm, "_progressQueryDict", new ConcurrentDictionary<Guid, Query>());
        SetVmField(vm, "_emptyResult", new List<Result>());
        SetVmField(vm, "_emptyDialogJumpResult", new List<DialogJumpResult>());

        var queryFilters = new QueryFilterBarViewModel(
            settings,
            () => vm.QueryText,
            q => vm.ChangeQueryText(q),
            () => vm.ToggleHistorySearchCommand.Execute(null));
        SetVmField(vm, "<QueryFilters>k__BackingField", queryFilters);

        return vm;
    }

    private static MainWindow CreateStubMainWindowForOnKeyDown(TextBox queryBox, QueryFilterBar filterBar, MainViewModel viewModel)
    {
        var mw = (MainWindow)RuntimeHelpers.GetUninitializedObject(typeof(MainWindow));
        typeof(MainWindow).GetField("QueryTextBox", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mw, queryBox);
        typeof(MainWindow).GetField("SearchFilterBar", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mw, filterBar);
        typeof(MainWindow).GetField("_viewModel", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mw, viewModel);
        typeof(MainWindow).GetField("_imeTracker", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(mw, new ImeCompositionTracker());
        return mw;
    }

    private static void InvokeMainWindowOnKeyDown(MainWindow mw, KeyEventArgs args)
    {
        typeof(MainWindow).GetMethod(
            "OnKeyDown",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly,
            null,
            [typeof(object), typeof(KeyEventArgs)],
            null)!
            .Invoke(mw, [mw, args]);
    }

    private static void SetVmField(object target, string name, object value)
    {
        typeof(MainViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(target, value);
    }

    private static ResourceDictionary LoadResources(string languageFile)
    {
        var langPath = Path.Combine(FindRepoRoot(), "Flow.Launcher", "Languages", languageFile);
        var root = new ResourceDictionary();
        root.MergedDictionaries.Add(new ThemeResources());
        root.MergedDictionaries.Add(new XamlControlsResources());
        root.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri(langPath, UriKind.Absolute)
        });
        return root;
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Flow.Launcher.sln")))
                return dir.FullName;
            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not locate Flow.Launcher.sln from test directory.");
    }

    private static IEnumerable<T> FindVisualChildren<T>(DependencyObject root) where T : DependencyObject
    {
        if (root == null)
            yield break;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed)
                yield return typed;

            foreach (var nested in FindVisualChildren<T>(child))
                yield return nested;
        }
    }

#pragma warning disable VSTHRD001
    private static void Pump(Dispatcher dispatcher, DispatcherPriority priority = DispatcherPriority.ApplicationIdle) =>
        dispatcher.Invoke(static () => { }, priority);
#pragma warning restore VSTHRD001

    private static void SetAppApi(IPublicAPI api)
    {
        typeof(App).GetProperty(nameof(App.API), BindingFlags.Static | BindingFlags.Public)!
            .SetValue(null, api);
    }

    private static Task<Application> GetApplicationAsync()
    {
        var current = Application.Current;
        if (current != null)
        {
            if (current.Dispatcher.HasShutdownStarted || current.Dispatcher.HasShutdownFinished ||
                !current.Dispatcher.Thread.IsAlive)
            {
                throw new InvalidOperationException(
                    "The existing WPF application dispatcher is unavailable. Run the tests in a fresh process.");
            }

            return Task.FromResult(current);
        }

        var ready = new TaskCompletionSource<Application>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var application = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ready.SetResult(application);
                Dispatcher.Run();
            }
            catch (Exception exception)
            {
                ready.TrySetException(exception);
            }
        })
        {
            IsBackground = true
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task;
    }

    private sealed class TempHistoryStorage : FlowLauncherJsonStorage<Storage.History>
    {
        public TempHistoryStorage(string directory)
        {
            DirectoryPath = directory;
            FilePath = Path.Combine(directory, "History.json");
        }
    }
}
