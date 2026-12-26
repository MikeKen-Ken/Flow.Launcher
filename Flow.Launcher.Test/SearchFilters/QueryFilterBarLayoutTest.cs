using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.SearchFilters;
using NUnit.Framework;

namespace Flow.Launcher.Test.SearchFilters;

[Apartment(ApartmentState.STA)]
public class QueryFilterBarLayoutTest
{
    [Test]
    public void OriginalFiltersStayOnTheBarAndThePanelOnlyHasExeAndLnk()
    {
        var query = string.Empty;
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);
        var bar = new QueryFilterBar { DataContext = vm, Width = 720, Height = 160 };
        var window = new Window { Content = bar, Width = 800, Height = 320, ShowInTaskbar = false };

        try
        {
            window.Show();
            Pump();

            var barOrder = FindButtons(bar)
                .Select(Describe)
                .Where(name => name is not null)
                .ToList();
            Assert.That(barOrder, Is.EqualTo(new[]
            {
                "History", "Path", "File", "Folder", "exe", "lnk", "Extension", "NameMatch", "CaseSensitive", "Menu"
            }));

            Assert.That(
                FindButtons(bar).Where(button => Describe(button) is not null).All(button => button.Focusable && button.IsTabStop),
                Is.True,
                "All filter bar chips must be keyboard-focusable and tab stops.");

            Click(FindButtons(bar).Single(button => button.DataContext is QueryFilterQuickExtensionViewModel { Extension: "exe" }));
            Click(FindButtons(bar).Single(button => button.DataContext is QueryFilterQuickExtensionViewModel { Extension: "lnk" }));
            vm.SyncQuickSelection(query);

            Assert.That(query, Is.EqualTo("ext:exe;lnk"));
            Assert.That(vm.QuickExtensions.All(item => item.IsSelected), Is.True);

            Click(FindButtons(bar).Single(button => button.DataContext is QueryFilterMenuState));
            Pump();

            var popup = (Popup)bar.FindName("FiltersPopup");
            var panel = (DependencyObject)bar.FindName("FiltersPanel");
            Assert.That(popup.IsOpen, Is.True);
            var panelOrder = FindButtons(panel).Select(Describe).Where(name => name is not null).ToList();
            Assert.That(panelOrder, Is.EqualTo(new[]
            {
                "Size", "DateModified", "DateCreated", "DateAccessed", "Hidden", "Content"
            }));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void ContentPicker_AppliesTextOnceWhenScoped()
    {
        var query = "report ext:pdf";
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);
        var bar = new QueryFilterBar { DataContext = vm, Width = 720, Height = 160 };
        var window = new Window { Content = bar, Width = 800, Height = 320, ShowInTaskbar = false };

        try
        {
            window.Show();
            vm.SyncQuickSelection(query);
            Pump();

            var picker = OpenContentPicker(bar);
            var box = (TextBox)picker.FindName("ContentBox");
            var apply = (Button)picker.FindName("ApplyButton");
            Assert.That(box.IsEnabled, Is.True);
            Assert.That(apply.IsEnabled, Is.False);

            box.Text = "季度 报价";
            Assert.That(query, Is.EqualTo("report ext:pdf"), "typing must not touch the query before Apply");
            Assert.That(apply.IsEnabled, Is.True);

            Click(apply);
            Pump();

            Assert.That(query, Is.EqualTo("report ext:pdf content:\"季度 报价\""));
            Assert.That(((Popup)bar.FindName("ContentPickerPopup")).IsOpen, Is.False);
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void ContentPicker_IsReadOnlyWithoutScope()
    {
        var query = "report";
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);
        var bar = new QueryFilterBar { DataContext = vm, Width = 720, Height = 160 };
        var window = new Window { Content = bar, Width = 800, Height = 320, ShowInTaskbar = false };

        try
        {
            window.Show();
            vm.SyncQuickSelection(query);
            Pump();

            var picker = OpenContentPicker(bar);

            Assert.That(((TextBox)picker.FindName("ContentBox")).IsEnabled, Is.False);
            Assert.That(((Button)picker.FindName("ApplyButton")).IsEnabled, Is.False);
            Assert.That(query, Is.EqualTo("report"));
        }
        finally
        {
            window.Close();
        }
    }

    [Test]
    public void FocusTrigger_CompensatesBorderPaddingAndWrapsLeftRightWithoutEscaping()
    {
        var xamlPath = System.IO.Path.GetFullPath(System.IO.Path.Combine(TestContext.CurrentContext.TestDirectory, "..", "..", "..", "..", "Flow.Launcher", "SearchFilters", "QueryFilterBar.xaml"));
        var xaml = System.IO.File.ReadAllText(xamlPath);
        Assert.That(xaml, Does.Contain("Property=\"Padding\" Value=\"10 5\""));

        var query = string.Empty;
        var vm = new QueryFilterBarViewModel(new Settings(), () => query, next => query = next);
        var bar = new QueryFilterBar { DataContext = vm, Width = 720, Height = 160 };
        var outside = new TextBox { Width = 100 };
        var host = new StackPanel();
        host.Children.Add(outside);
        host.Children.Add(bar);
        var window = new Window { Content = host, Width = 800, Height = 320, ShowInTaskbar = false };

        try
        {
            window.Show();
            Pump();

            var buttons = FindButtons(bar).Where(b => b.IsVisible && b.IsEnabled && b.Focusable && b.IsTabStop).ToList();
            Assert.That(buttons.Count, Is.GreaterThanOrEqualTo(2));

            buttons[0].Focus();
            Pump();
            var leftEvent = new System.Windows.Input.KeyEventArgs(
                System.Windows.Input.Keyboard.PrimaryDevice,
                PresentationSource.FromVisual(bar),
                0,
                System.Windows.Input.Key.Left)
            {
                RoutedEvent = UIElement.PreviewKeyDownEvent,
                Source = buttons[0]
            };
            buttons[0].RaiseEvent(leftEvent);
            Pump();

            Assert.Multiple(() =>
            {
                Assert.That(leftEvent.Handled, Is.True);
                Assert.That(outside.IsKeyboardFocused, Is.False);
                Assert.That(buttons[^1].IsKeyboardFocused, Is.True);
            });
        }
        finally
        {
            window.Close();
        }
    }

    private static QueryFilterContentPicker OpenContentPicker(QueryFilterBar bar)
    {
        Click(FindButtons(bar).Single(button => button.DataContext is QueryFilterMenuState));
        Pump();
        var panel = (DependencyObject)bar.FindName("FiltersPanel");
        Click(FindButtons(panel).Single(button => Describe(button) == "Content"));
        Pump();

        Assert.That(((Popup)bar.FindName("ContentPickerPopup")).IsOpen, Is.True);
        return (QueryFilterContentPicker)bar.FindName("ContentPickerControl");
    }

    private static void Click(Button button) =>
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static IEnumerable<Button> FindButtons(DependencyObject root)
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is Button button)
            {
                yield return button;
            }

            foreach (var nested in FindButtons(child))
            {
                yield return nested;
            }
        }
    }

    private static string Describe(Button button) => button.DataContext switch
    {
        QueryFilterItemViewModel filter => filter.Id.ToString(),
        QueryFilterHistorySearchState => "History",
        QueryFilterMenuState => "Menu",
        QueryFilterQuickExtensionViewModel quick => quick.Extension,
        _ => null
    };

#pragma warning disable VSTHRD001
    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
#pragma warning restore VSTHRD001
}
