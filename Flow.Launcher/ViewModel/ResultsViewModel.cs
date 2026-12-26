using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.ViewModel
{
    public class ResultsViewModel : BaseModel, IDisposable
    {
        #region Private Fields

        private readonly string ClassName = nameof(ResultsViewModel);

        public ResultCollection Results { get; }

        private readonly object _collectionLock = new();
        private readonly Settings _settings;
        private readonly MainViewModel _mainVM;
        private bool _disposed;
        private int MaxResults => _settings?.MaxResultsToShow ?? 6;

        public ResultsViewModel()
        {
            Results = new ResultCollection();
            BindingOperations.EnableCollectionSynchronization(Results, _collectionLock);
        }

        public ResultsViewModel(Settings settings, MainViewModel mainVM) : this()
        {
            _settings = settings;
            _mainVM = mainVM;
            if (_settings != null)
            {
                _settings.PropertyChanged += HandleSettingsPropertyChanged;
            }
        }

        private void HandleSettingsPropertyChanged(object s, PropertyChangedEventArgs e)
        {
            switch (e.PropertyName)
            {
                case nameof(_settings.MaxResultsToShow):
                    OnPropertyChanged(nameof(MaxHeight));
                    break;
                case nameof(_settings.ItemHeightSize):
                    OnPropertyChanged(nameof(ItemHeightSize));
                    OnPropertyChanged(nameof(MaxHeight));
                    break;
            }
        }

        #endregion

        #region Properties

        public bool IsPreviewOn { get; set; }

        public double MaxHeight
        {
            get
            {
                var newResultsCount = MaxResults;
                if (IsPreviewOn)
                {
                    newResultsCount = (int)Math.Ceiling(240 / _settings.ItemHeightSize);
                    if (newResultsCount < MaxResults)
                    {
                        newResultsCount = MaxResults;
                    }
                }
                return newResultsCount * _settings.ItemHeightSize;
            }
        }

        public void RemoveHistoryResult(Result result) => _mainVM?.RemoveHistoryItem(result);

        public double ItemHeightSize
        {
            get => _settings.ItemHeightSize;
            set => _settings.ItemHeightSize = value;
        }

        public int SelectedIndex { get; set; }

        public ResultViewModel SelectedItem { get; set; }
        public Thickness Margin { get; set; }
        public Visibility Visibility { get; set; } = Visibility.Collapsed;

        public ICommand RightClickResultCommand { get; init; }
        public ICommand LeftClickResultCommand { get; init; }

        #endregion

        #region Private Methods

        private static int InsertIndexOf(int newScore, IList<ResultViewModel> list)
        {
            int index = 0;
            for (; index < list.Count; index++)
            {
                var result = list[index];
                if (newScore > result.Result.Score)
                {
                    break;
                }
            }
            return index;
        }

        private int NewIndex(int i)
        {
            lock (_collectionLock)
            {
                var n = Results.Count;
                if (n > 0)
                {
                    i = (n + i) % n;
                    return i;
                }

                // SelectedIndex returns -1 if selection is empty.
                return -1;
            }
        }

        private void SelectPage(int offset)
        {
            lock (_collectionLock)
            {
                var count = Results.Count;
                SelectedIndex = count > 0 ? Math.Clamp(SelectedIndex + offset, 0, count - 1) : -1;
            }
        }

        #endregion

        #region Public Methods

        public void SelectNextResult()
        {
            SelectedIndex = NewIndex(SelectedIndex + 1);
        }

        public void SelectPrevResult()
        {
            SelectedIndex = NewIndex(SelectedIndex - 1);
        }

        public void SelectNextPage()
        {
            SelectPage(MaxResults);
        }

        public void SelectPrevPage()
        {
            SelectPage(-MaxResults);
        }

        public void SelectFirstResult()
        {
            SelectedIndex = NewIndex(0);
        }

        public void SelectLastResult()
        {
            lock (_collectionLock)
            {
                SelectedIndex = Results.Count > 0 ? Results.Count - 1 : -1;
            }
        }

        public void Clear()
        {
            lock (_collectionLock)
                Results.RemoveAll();
        }

        public void KeepResultsFor(PluginMetadata metadata)
        {
            lock (_collectionLock)
                Results.Update(Results.Where(r => r?.Result != null && r.Result.PluginID == metadata.ID).ToList());
        }

        public void KeepResultsExcept(PluginMetadata metadata)
        {
            lock (_collectionLock)
                Results.Update(Results.Where(r => r?.Result != null && r.Result.PluginID != metadata.ID).ToList());
        }

        /// <summary>
        /// To avoid deadlock, this method should not called from main thread
        /// </summary>
        public void AddResults(List<Result> newRawResults, string resultId)
        {
            var newResults = NewResults(newRawResults, resultId);

            UpdateResults(newResults);
        }

        /// <summary>
        /// To avoid deadlock, this method should not called from main thread
        /// </summary>
        public void AddResults(ICollection<ResultsForUpdate> resultsForUpdates, CancellationToken token, bool reselect = true)
        {
            // Since NewResults may need to clear existing results, do not check token cancellation after this point
            var newResults = NewResults(resultsForUpdates);

            UpdateResults(newResults, reselect, token);
        }

        private void UpdateResults(List<ResultViewModel> newResults, bool reselect = true, CancellationToken token = default)
        {
            lock (_collectionLock)
            {
                // update UI in one run, so it can avoid UI flickering
                Results.Update(newResults, token);
                if (reselect && Results.Any())
                    SelectedItem = Results[0];

                if (token.IsCancellationRequested)
                    return;

                // Keep initial selection and visibility in the refresh transaction,
                // so they cannot overwrite a page selection made after the refresh.
                switch (Visibility)
                {
                    case Visibility.Collapsed when Results.Count > 0:
                        if (_mainVM == null || // The results are for preview only in appearance page
                            _mainVM.ResultsSelected(this)) // The results are selected
                        {
                            SelectedIndex = 0;
                            Visibility = Visibility.Visible;
                        }
                        break;
                    case Visibility.Visible when Results.Count == 0:
                        Visibility = Visibility.Collapsed;
                        break;
                }
            }
        }

        private sealed class ScoreDescendingStableComparer : IComparer<(int Score, int Index, ResultViewModel Item)>
        {
            internal static readonly ScoreDescendingStableComparer Instance = new();

            public int Compare((int Score, int Index, ResultViewModel Item) x, (int Score, int Index, ResultViewModel Item) y)
            {
                var scoreCompare = y.Score.CompareTo(x.Score);
                return scoreCompare != 0 ? scoreCompare : x.Index.CompareTo(y.Index);
            }
        }

        internal static void StableSortByScoreDescending(List<ResultViewModel> list)
        {
            var count = list.Count;
            if (count <= 1)
                return;

            var alreadySorted = true;
            for (var i = 1; i < count; i++)
            {
                if (list[i - 1].Result.Score < list[i].Result.Score)
                {
                    alreadySorted = false;
                    break;
                }
            }

            if (alreadySorted)
                return;

            if (count <= 16)
            {
                for (var i = 1; i < count; i++)
                {
                    var key = list[i];
                    var keyScore = key.Result.Score;
                    var j = i - 1;
                    while (j >= 0 && list[j].Result.Score < keyScore)
                    {
                        list[j + 1] = list[j];
                        j--;
                    }

                    list[j + 1] = key;
                }

                return;
            }

            var rented = ArrayPool<(int Score, int Index, ResultViewModel Item)>.Shared.Rent(count);
            try
            {
                for (var i = 0; i < count; i++)
                {
                    var item = list[i];
                    rented[i] = (item.Result.Score, i, item);
                }

                Array.Sort(rented, 0, count, ScoreDescendingStableComparer.Instance);

                for (var i = 0; i < count; i++)
                {
                    list[i] = rented[i].Item;
                }
            }
            finally
            {
                Array.Clear(rented, 0, count);
                ArrayPool<(int Score, int Index, ResultViewModel Item)>.Shared.Return(rented);
            }
        }

        private List<ResultViewModel> NewResults(List<Result> newRawResults, string resultId)
        {
            List<ResultViewModel> combined;
            lock (_collectionLock)
            {
                if (newRawResults.Count == 0)
                {
                    return [.. Results];
                }

                combined = new List<ResultViewModel>(Results.Count + newRawResults.Count);
                foreach (var existing in Results)
                {
                    if (existing?.Result != null && existing.Result.PluginID != resultId)
                    {
                        combined.Add(existing);
                    }
                }
            }

            foreach (var raw in newRawResults)
            {
                combined.Add(new ResultViewModel(raw, _settings));
            }

            StableSortByScoreDescending(combined);
            return combined;
        }

        private List<ResultViewModel> NewResults(ICollection<ResultsForUpdate> resultsForUpdates)
        {
            if (resultsForUpdates.Count == 0)
            {
                App.API.LogDebug(ClassName, "No results for updates, returning existing results");
                lock (_collectionLock)
                {
                    return [.. Results];
                }
            }

            var shouldClear = false;
            var incomingTotal = 0;
            string singleUpdatedId = null;
            HashSet<string> updatedPluginIds = null;

            if (resultsForUpdates.Count == 1)
            {
                foreach (var u in resultsForUpdates)
                {
                    shouldClear = u.ShouldClearExistingResults;
                    incomingTotal = u.Results.Count;
                    singleUpdatedId = u.ID;
                }
            }
            else
            {
                updatedPluginIds = new HashSet<string>(resultsForUpdates.Count, StringComparer.Ordinal);
                foreach (var u in resultsForUpdates)
                {
                    shouldClear |= u.ShouldClearExistingResults;
                    incomingTotal += u.Results.Count;
                    updatedPluginIds.Add(u.ID);
                }
            }

            if (shouldClear)
            {
                App.API.LogDebug(ClassName, "Existing results are cleared for query");
                var clearedList = new List<ResultViewModel>(incomingTotal);
                foreach (var u in resultsForUpdates)
                {
                    foreach (var r in u.Results)
                    {
                        clearedList.Add(new ResultViewModel(r, _settings));
                    }
                }

                StableSortByScoreDescending(clearedList);
                return clearedList;
            }

            App.API.LogDebug(ClassName, $"Keeping existing results for {resultsForUpdates.Count} queries");
            List<ResultViewModel> merged;
            lock (_collectionLock)
            {
                merged = new List<ResultViewModel>(Results.Count + incomingTotal);
                foreach (var existing in Results)
                {
                    if (existing?.Result == null)
                        continue;

                    var pluginId = existing.Result.PluginID;
                    var isReplaced = pluginId != null && (updatedPluginIds != null
                        ? updatedPluginIds.Contains(pluginId)
                        : pluginId == singleUpdatedId);

                    if (!isReplaced)
                    {
                        merged.Add(existing);
                    }
                }
            }

            foreach (var u in resultsForUpdates)
            {
                foreach (var r in u.Results)
                {
                    merged.Add(new ResultViewModel(r, _settings));
                }
            }

            StableSortByScoreDescending(merged);
            return merged;
        }
        #endregion

        #region FormattedText Dependency Property

        public static readonly DependencyProperty FormattedTextProperty = DependencyProperty.RegisterAttached(
            "FormattedText",
            typeof(Inline),
            typeof(ResultsViewModel),
            new PropertyMetadata(null, FormattedTextPropertyChanged));

        public static void SetFormattedText(DependencyObject textBlock, IList<int> value)
        {
            textBlock.SetValue(FormattedTextProperty, value);
        }

        public static Inline GetFormattedText(DependencyObject textBlock)
        {
            return (Inline)textBlock.GetValue(FormattedTextProperty);
        }

        private static void FormattedTextPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            if (d is not TextBlock textBlock) return;

            if (e.NewValue is null)
            {
                textBlock.Inlines.Clear();
                textBlock.Text = string.Empty;
                return;
            }

            if (e.NewValue is Run plainRun && plainRun.Style is null)
            {
                textBlock.Text = plainRun.Text;
                return;
            }

            var inline = (Inline)e.NewValue;
            textBlock.ClearValue(TextBlock.TextProperty);
            textBlock.Inlines.Clear();
            textBlock.Inlines.Add(inline);
        }

        #endregion

        protected virtual void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                if (disposing && _settings != null)
                {
                    _settings.PropertyChanged -= HandleSettingsPropertyChanged;
                }

                _disposed = true;
            }
        }

        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

        public class ResultCollection : List<ResultViewModel>, INotifyCollectionChanged
        {
            public event NotifyCollectionChangedEventHandler CollectionChanged;

            protected void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
            {
                CollectionChanged?.Invoke(this, e);
            }

            private void BulkAddAll(List<ResultViewModel> resultViews, CancellationToken token = default)
            {
                AddRange(resultViews);

                // Do not leave rows from a cancelled query in the list; the view is notified below either way.
                if (token.IsCancellationRequested)
                    Clear();

                // manually update event
                // wpf use DirectX / double buffered already, so just reset all won't cause ui flickering
                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }

            public void RemoveAll(int Capacity = 512)
            {
                Clear();
                if (this.Capacity > 8000 && Capacity < this.Capacity)
                    this.Capacity = Capacity;

                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
            }

            /// <summary>
            /// Update the results collection with new results, try to keep identical results
            /// </summary>
            /// <param name="newItems"></param>
            public void Update(List<ResultViewModel> newItems, CancellationToken token = default)
            {
                // Since NewResults may need to clear existing results, so we cannot check token cancellation here
                if (Count == 0 && newItems.Count == 0)
                    return;

                Clear();

                // After results are removed, we need to check the token cancellation
                // so that we will not add new items from the cancelled queries.
                // The view still has to learn that the old rows are gone.
                if (token.IsCancellationRequested)
                {
                    OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                    return;
                }

                BulkAddAll(newItems, token);
                if (Capacity > 8000 && newItems.Count < 3000)
                {
                    Capacity = newItems.Count;
                }
            }
        }
    }
}
