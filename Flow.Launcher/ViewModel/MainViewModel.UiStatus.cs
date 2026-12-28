using System;
using System.Windows;
using CommunityToolkit.Mvvm.Input;
using Flow.Launcher.Core.Resource;

namespace Flow.Launcher.ViewModel;

public partial class MainViewModel
{
    private bool _isQueryInFlight;
    private bool _hasCompletedQueryForCurrentText;

    private bool _hasUiStatusSnapshot;
    private string _lastEffectivePlaceholderText;
    private bool _lastIsContextMenuHeaderVisible;
    private string _lastContextMenuTargetTitle;
    private string _lastContextMenuTargetSubTitle;
    private bool _lastShowEmptyState;
    private string _lastEmptyStateTitle;
    private string _lastEmptyStateSubtitle;
    private bool _lastShowEmptyStateClearFilters;
    private bool _lastShowActionFooter;
    private string _lastFooterLeftText;
    private string _lastFooterHintText;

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
        var effectivePlaceholderText = EffectivePlaceholderText;
        var isContextMenuHeaderVisible = IsContextMenuHeaderVisible;
        var contextMenuTargetTitle = ContextMenuTargetTitle;
        var contextMenuTargetSubTitle = ContextMenuTargetSubTitle;
        var showEmptyState = ShowEmptyState;
        var emptyStateTitle = EmptyStateTitle;
        var emptyStateSubtitle = EmptyStateSubtitle;
        var showEmptyStateClearFilters = ShowEmptyStateClearFilters;
        var showActionFooter = ShowActionFooter;
        var footerLeftText = FooterLeftText;
        var footerHintText = FooterHintText;

        var isFirst = !_hasUiStatusSnapshot;
        _hasUiStatusSnapshot = true;

        if (isFirst || !string.Equals(_lastEffectivePlaceholderText, effectivePlaceholderText, StringComparison.Ordinal))
        {
            _lastEffectivePlaceholderText = effectivePlaceholderText;
            OnPropertyChanged(nameof(EffectivePlaceholderText));
        }

        if (isFirst || _lastIsContextMenuHeaderVisible != isContextMenuHeaderVisible)
        {
            _lastIsContextMenuHeaderVisible = isContextMenuHeaderVisible;
            OnPropertyChanged(nameof(IsContextMenuHeaderVisible));
        }

        if (isFirst || !string.Equals(_lastContextMenuTargetTitle, contextMenuTargetTitle, StringComparison.Ordinal))
        {
            _lastContextMenuTargetTitle = contextMenuTargetTitle;
            OnPropertyChanged(nameof(ContextMenuTargetTitle));
        }

        if (isFirst || !string.Equals(_lastContextMenuTargetSubTitle, contextMenuTargetSubTitle, StringComparison.Ordinal))
        {
            _lastContextMenuTargetSubTitle = contextMenuTargetSubTitle;
            OnPropertyChanged(nameof(ContextMenuTargetSubTitle));
        }

        if (isFirst || _lastShowEmptyState != showEmptyState)
        {
            _lastShowEmptyState = showEmptyState;
            OnPropertyChanged(nameof(ShowEmptyState));
        }

        if (isFirst || !string.Equals(_lastEmptyStateTitle, emptyStateTitle, StringComparison.Ordinal))
        {
            _lastEmptyStateTitle = emptyStateTitle;
            OnPropertyChanged(nameof(EmptyStateTitle));
        }

        if (isFirst || !string.Equals(_lastEmptyStateSubtitle, emptyStateSubtitle, StringComparison.Ordinal))
        {
            _lastEmptyStateSubtitle = emptyStateSubtitle;
            OnPropertyChanged(nameof(EmptyStateSubtitle));
        }

        if (isFirst || _lastShowEmptyStateClearFilters != showEmptyStateClearFilters)
        {
            _lastShowEmptyStateClearFilters = showEmptyStateClearFilters;
            OnPropertyChanged(nameof(ShowEmptyStateClearFilters));
        }

        if (isFirst || _lastShowActionFooter != showActionFooter)
        {
            _lastShowActionFooter = showActionFooter;
            OnPropertyChanged(nameof(ShowActionFooter));
        }

        if (isFirst || !string.Equals(_lastFooterLeftText, footerLeftText, StringComparison.Ordinal))
        {
            _lastFooterLeftText = footerLeftText;
            OnPropertyChanged(nameof(FooterLeftText));
        }

        if (isFirst || !string.Equals(_lastFooterHintText, footerHintText, StringComparison.Ordinal))
        {
            _lastFooterHintText = footerHintText;
            OnPropertyChanged(nameof(FooterHintText));
        }
    }
}
