using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Media;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;
using Flow.Launcher.SearchFilters;
using Flow.Launcher.ViewModel;
using NUnit.Framework;

namespace Flow.Launcher.Test;

public class UiStatusPolishTest
{
    [Test]
    [Apartment(ApartmentState.STA)]
    public void ExtensionPicker_ApplyPaletteSetsFieldAndHoverBrushes()
    {
        var picker = new QueryFilterExtensionPicker();
        var palette = QueryFilterChipPalette.Create(
            Colors.White,
            Color.FromRgb(0x2F, 0x2F, 0x2F),
            Color.FromRgb(0x00, 0x78, 0xD4));

        picker.ApplyPalette(palette);

        Assert.Multiple(() =>
        {
            Assert.That(picker.FieldFill, Is.SameAs(palette.FieldFill));
            Assert.That(picker.ChipFillHover, Is.SameAs(palette.FillHover));
            Assert.That(picker.PanelFill, Is.SameAs(palette.PanelFill));
        });
    }

    [Test]
    public void MainViewModel_UiStatusTracksModesEmptyStateAndFooter()
    {
        var vm = CreateViewModel();

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsContextMenuHeaderVisible, Is.False);
            Assert.That(vm.ShowEmptyState, Is.False);
            Assert.That(vm.ShowActionFooter, Is.False);
            Assert.That(vm.EffectivePlaceholderText, Is.EqualTo("Search..."));
        });

        vm.Results.AddResults([new Result { Title = "Alpha", PluginID = "p1" }], "p1");
        Assert.Multiple(() =>
        {
            Assert.That(vm.ShowActionFooter, Is.True);
            Assert.That(vm.FooterLeftText, Is.EqualTo("1 results"));
            Assert.That(vm.FooterHintText, Does.Contain("Enter Open"));
        });

        var selected = vm.Results.Results[0].Result;
        typeof(MainViewModel)
            .GetField("_selectionBeforeContextMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(vm, CreateSelectionRecord(vm.Results, "al", selected, 0));
        typeof(MainViewModel)
            .GetField("_selectedResults", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(vm, vm.ContextMenu);
        vm.ContextMenu.Visibility = Visibility.Visible;
        vm.ContextMenu.AddResults([new Result { Title = "Open", PluginID = "p1" }], "cm");

        Assert.Multiple(() =>
        {
            Assert.That(vm.IsContextMenuHeaderVisible, Is.True);
            Assert.That(vm.ContextMenuTargetTitle, Is.EqualTo("Alpha"));
            Assert.That(vm.EffectivePlaceholderText, Is.EqualTo("Search actions..."));
            Assert.That(vm.FooterLeftText, Is.EqualTo("1 actions"));
            Assert.That(vm.FooterHintText, Is.EqualTo("Enter Run · Esc Back"));
        });

        vm.ContextMenu.Clear();
        vm.QueryText = "zzz";
        Assert.Multiple(() =>
        {
            Assert.That(vm.ShowEmptyState, Is.True);
            Assert.That(vm.EmptyStateTitle, Is.EqualTo("No matching actions"));
        });

        typeof(MainViewModel)
            .GetField("_selectedResults", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(vm, vm.History);
        vm.History.Visibility = Visibility.Visible;
        Assert.Multiple(() =>
        {
            Assert.That(vm.EffectivePlaceholderText, Is.EqualTo("Search history..."));
            Assert.That(vm.ShowEmptyState, Is.True);
            Assert.That(vm.EmptyStateTitle, Is.EqualTo("No matching history"));
        });
    }

    private static object CreateSelectionRecord(ResultsViewModel source, string query, Result selected, int index)
    {
        var recordType = typeof(MainViewModel).GetNestedType(
            "ResultsQuerySelection",
            System.Reflection.BindingFlags.NonPublic)!;
        return System.Activator.CreateInstance(recordType, source, query, selected, index)!;
    }

    private static MainViewModel CreateViewModel()
    {
        var settings = new Settings
        {
            ShowHomePage = false,
            ShowHistoryResultsForHomePage = false,
            AlwaysPreview = false,
            PlaceholderText = "Search..."
        };

        var vm = (MainViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainViewModel));
        SetField(vm, "<Settings>k__BackingField", settings);
        SetField(vm, "_placeholderText", "Search...");

        var results = new ResultsViewModel(settings, vm);
        var contextMenu = new ResultsViewModel(settings, vm);
        var history = new ResultsViewModel(settings, vm);

        SetField(vm, "<Results>k__BackingField", results);
        SetField(vm, "<ContextMenu>k__BackingField", contextMenu);
        SetField(vm, "<History>k__BackingField", history);
        SetField(vm, "_selectedResults", results);
        SetField(vm, "_queryText", string.Empty);
        SetField(vm, "_lastQuery", new Query());
        SetField(vm, "_progressQueryDict", new ConcurrentDictionary<Guid, Query>());
        SetField(vm, "_emptyResult", new List<Result>());
        SetField(vm, "_emptyDialogJumpResult", new List<DialogJumpResult>());

        var filters = new QueryFilterBarViewModel(settings, () => vm.QueryText, q => vm.QueryText = q);
        SetField(vm, "<QueryFilters>k__BackingField", filters);
        return vm;
    }

    private static void SetField(object target, string name, object value)
    {
        typeof(MainViewModel)
            .GetField(name, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(target, value);
    }
}
