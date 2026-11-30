using System;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Flow.Launcher.Core.Resource;

namespace Flow.Launcher.ViewModel;

public partial class MainViewModel
{
    private bool _isQueryInFlight;
    private bool _hasCompletedQueryForCurrentText;

    private static string SafeLocalize(Func<string> getter, string fallback)
    {
        if (App.API == null)
        {
            return fallback;
        }

        try
        {
            var value = getter();
            return string.IsNullOrEmpty(value) ? fallback : value;
        }
        catch
        {
            return fallback;
        }
    }

    public string EffectivePlaceholderText
    {
        get
        {
            if (ContextMenuSelected())
            {
                return SafeLocalize(Localize.contextMenuPlaceholder, "Search actions...");
            }

            if (HistorySelected())
            {
                return SafeLocalize(Localize.historyPlaceholder, "Search history...");
            }

            return PlaceholderText;
        }
    }

    public bool IsContextMenuHeaderVisible =>
        ContextMenuSelected() && _selectionBeforeContextMenu?.SelectedResult != null;

    public string ContextMenuTargetTitle =>
        _selectionBeforeContextMenu?.SelectedResult?.Title ?? string.Empty;

    public string ContextMenuTargetSubTitle =>
        _selectionBeforeContextMenu?.SelectedResult?.SubTitle ?? string.Empty;

    public bool ShowEmptyState
    {
        get
        {
            if (string.IsNullOrWhiteSpace(QueryText))
            {
                return false;
            }

            if (HistorySelected())
            {
                return (History?.Results.Count ?? 0) == 0;
            }

            if (ContextMenuSelected())
            {
                return (ContextMenu?.Results.Count ?? 0) == 0
                    && (_contextMenuLoad == null || _contextMenuLoad.IsCompleted);
            }

            if (QueryResultsSelected())
            {
                return (Results?.Results.Count ?? 0) == 0
                    && !_isQueryInFlight
                    && (_progressQueryDict?.IsEmpty ?? true)
                    && _hasCompletedQueryForCurrentText;
            }

            return false;
        }
    }

    public string EmptyStateTitle
    {
        get
        {
            if (HistorySelected())
            {
                return SafeLocalize(Localize.emptyState_noHistory, "No matching history");
            }

            if (ContextMenuSelected())
            {
                return SafeLocalize(Localize.emptyState_noActions, "No matching actions");
            }

            return SafeLocalize(Localize.emptyState_noResults, "No matching results");
        }
    }

    public string EmptyStateSubtitle
    {
        get
        {
            if (QueryResultsSelected() && (QueryFilters?.HasActiveFilters ?? false))
            {
                return SafeLocalize(
                    Localize.emptyState_clearFiltersHint,
                    "Try clearing active filters or refining your query");
            }

            return SafeLocalize(Localize.emptyState_tryDifferentQuery, "Try a different keyword");
        }
    }

    public bool ShowEmptyStateClearFilters =>
        ShowEmptyState && QueryResultsSelected() && (QueryFilters?.ShowClearFilters ?? false);

    public bool ShowActionFooter
    {
        get
        {
            var active = SelectedResults;
            return active != null
                && active.Visibility == Visibility.Visible
                && active.Results.Count > 0;
        }
    }

    public string FooterLeftText
    {
        get
        {
            var count = SelectedResults?.Results.Count ?? 0;
            if (ContextMenuSelected())
            {
                var format = SafeLocalize(() => Localize.footer_actionsCount(count), $"{count} actions");
                return format.Contains("{0}", StringComparison.Ordinal) ? string.Format(format, count) : format;
            }

            if (HistorySelected())
            {
                var format = SafeLocalize(() => Localize.footer_historyCount(count), $"{count} history items");
                return format.Contains("{0}", StringComparison.Ordinal) ? string.Format(format, count) : format;
            }

            var resultFormat = SafeLocalize(() => Localize.footer_resultsCount(count), $"{count} results");
            return resultFormat.Contains("{0}", StringComparison.Ordinal) ? string.Format(resultFormat, count) : resultFormat;
        }
    }

    public string FooterHintText
    {
        get
        {
            if (ContextMenuSelected())
            {
                return SafeLocalize(Localize.footer_hint_contextMenu, "Enter Run · Esc Back");
            }

            if (HistorySelected())
            {
                return SafeLocalize(Localize.footer_hint_history, "Enter Run · → Restore query · Del Remove");
            }

            var previewKey = Settings == null ? "F1" : PreviewHotkey;
            var hint = SafeLocalize(
                () => Localize.footer_hint_results(previewKey),
                $"Enter Open · → Actions · {previewKey} Preview");
            return hint.Contains("{0}", StringComparison.Ordinal) ? string.Format(hint, previewKey) : hint;
        }
    }

    [RelayCommand]
    private void ClearSearchFilters()
    {
        QueryFilters?.ClearAllFilters();
    }

    internal void NotifyUiStatusChanged()
    {
        OnPropertyChanged(nameof(EffectivePlaceholderText));
        OnPropertyChanged(nameof(IsContextMenuHeaderVisible));
        OnPropertyChanged(nameof(ContextMenuTargetTitle));
        OnPropertyChanged(nameof(ContextMenuTargetSubTitle));
        OnPropertyChanged(nameof(ShowEmptyState));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateSubtitle));
        OnPropertyChanged(nameof(ShowEmptyStateClearFilters));
        OnPropertyChanged(nameof(ShowActionFooter));
        OnPropertyChanged(nameof(FooterLeftText));
        OnPropertyChanged(nameof(FooterHintText));
    }
}
