using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using Flow.Launcher.Infrastructure.UserSettings;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.ViewModel
{
    public class ResultsViewModel : BaseModel, IDisposable
    {
        #region Private Fields

        private readonly string ClassName = nameof(ResultsViewModel);

        public ResultCollection Results { get; }

        internal event Action BatchUpdateCompleted;

        private readonly object _collectionLock = new();
        private readonly Dispatcher _uiDispatcher;
        private readonly Settings _settings;
        private readonly MainViewModel _mainVM;
        private bool _disposed;
        private int MaxResults => _settings?.MaxResultsToShow ?? 6;

        public ResultsViewModel()
        {
            Results = new ResultCollection();
            BindingOperations.EnableCollectionSynchronization(Results, _collectionLock);

            if (SynchronizationContext.Current is DispatcherSynchronizationContext)
            {
                var currentDispatcher = Dispatcher.FromThread(Thread.CurrentThread);
                if (currentDispatcher is { HasShutdownStarted: false, HasShutdownFinished: false })
                {
                    _uiDispatcher = currentDispatcher;
                }
            }
            else if (Application.Current is App { Dispatcher: { HasShutdownStarted: false, HasShutdownFinished: false } appDispatcher })
            {
                _uiDispatcher = appDispatcher;
            }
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

        private bool ShouldDispatchToUiThread(out Dispatcher dispatcher)
        {
            dispatcher = _uiDispatcher;
            return dispatcher != null &&
                   !dispatcher.CheckAccess() &&
                   !dispatcher.HasShutdownStarted &&
                   !dispatcher.HasShutdownFinished &&
                   dispatcher.Thread.IsAlive;
        }

        private void DispatchToUiThreadLocked(Dispatcher dispatcher, Action action)
        {
            try
            {
                dispatcher.Invoke(() =>
                {
                    lock (_collectionLock)
                    {
                        action();
                    }
                });
            }
            catch (TaskCanceledException) when (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
            }
        }

        public void Clear()
        {
            if (ShouldDispatchToUiThread(out var dispatcher))
            {
                DispatchToUiThreadLocked(dispatcher, ClearLocked);
                return;
            }

            lock (_collectionLock)
            {
                ClearLocked();
            }
        }

        private void ClearLocked()
        {
            if (Results.RemoveAllBatch())
                BatchUpdateCompleted?.Invoke();
        }

        public void KeepResultsFor(PluginMetadata metadata)
        {
            if (ShouldDispatchToUiThread(out var dispatcher))
            {
                DispatchToUiThreadLocked(dispatcher, () => KeepResultsForLocked(metadata));
                return;
            }

            lock (_collectionLock)
            {
                KeepResultsForLocked(metadata);
            }
        }

        private void KeepResultsForLocked(PluginMetadata metadata)
        {
            var filtered = Results.Where(r => r?.Result != null && r.Result.PluginID == metadata.ID).ToList();
            if (Results.UpdateBatch(filtered))
                BatchUpdateCompleted?.Invoke();
        }

        public void KeepResultsExcept(PluginMetadata metadata)
        {
            if (ShouldDispatchToUiThread(out var dispatcher))
            {
                DispatchToUiThreadLocked(dispatcher, () => KeepResultsExceptLocked(metadata));
                return;
            }

            lock (_collectionLock)
            {
                KeepResultsExceptLocked(metadata);
            }
        }

        private void KeepResultsExceptLocked(PluginMetadata metadata)
        {
            var filtered = Results.Where(r => r?.Result != null && r.Result.PluginID != metadata.ID).ToList();
            if (Results.UpdateBatch(filtered))
                BatchUpdateCompleted?.Invoke();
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
            if (ShouldDispatchToUiThread(out var dispatcher))
            {
                DispatchToUiThreadLocked(dispatcher, () => UpdateResultsLocked(newResults, reselect, token));
                return;
            }

            lock (_collectionLock)
            {
                UpdateResultsLocked(newResults, reselect, token);
            }
        }

        private void UpdateResultsLocked(List<ResultViewModel> newResults, bool reselect, CancellationToken token)
        {
            // update UI in one run, so it can avoid UI flickering
            var changed = Results.UpdateBatch(newResults, token);
            if (token.IsCancellationRequested)
            {
                if (changed)
                    BatchUpdateCompleted?.Invoke();
                return;
            }

            if (reselect && Results.Count > 0)
            {
                if (SelectedIndex != 0)
                    SelectedIndex = 0;

                if (!ReferenceEquals(SelectedItem, Results[0]))
                    SelectedItem = Results[0];
            }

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

            if (changed)
                BatchUpdateCompleted?.Invoke();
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

            internal bool IsBatchUpdating { get; private set; }

            protected void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
            {
                CollectionChanged?.Invoke(this, e);
            }

            public void RemoveAll(int Capacity = 512) => _ = RemoveAllCore(Capacity);

            internal bool RemoveAllBatch(int capacity = 512)
            {
                IsBatchUpdating = true;
                try
                {
                    return RemoveAllCore(capacity);
                }
                finally
                {
                    IsBatchUpdating = false;
                }
            }

            private bool RemoveAllCore(int capacity)
            {
                var hadItems = Count > 0;
                Clear();
                if (Capacity > 8000 && capacity < Capacity)
                    Capacity = capacity;

                if (CollectionChanged != null)
                    OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));

                return hadItems;
            }

            /// <summary>
            /// Update the results collection with new results in-place to preserve recycled UI containers
            /// </summary>
            /// <param name="newItems"></param>
            /// <param name="token"></param>
            public void Update(List<ResultViewModel> newItems, CancellationToken token = default) => _ = UpdateCore(newItems, token);

            internal bool UpdateBatch(List<ResultViewModel> newItems, CancellationToken token = default)
            {
                IsBatchUpdating = true;
                try
                {
                    return UpdateCore(newItems, token);
                }
                finally
                {
                    IsBatchUpdating = false;
                }
            }

            private bool UpdateCore(List<ResultViewModel> newItems, CancellationToken token)
            {
                var newCount = newItems?.Count ?? 0;

                // Since NewResults may need to clear existing results, we cannot check token cancellation before checking empty state.
                if (Count == 0 && newCount == 0)
                    return false;

                // After results are invalidated, check token cancellation so cancelled query items are not added,
                // while still notifying the view that old rows are gone.
                if (token.IsCancellationRequested)
                {
                    var hadItems = Count > 0;
                    Clear();
                    if (CollectionChanged != null)
                        OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                    return hadItems;
                }

                // Update slot ordinals before emitting collection change notifications so bindings see final values immediately.
                for (var i = 0; i < newCount; i++)
                {
                    newItems[i]?.SetSlotIndex(i);
                }

                var changed = false;
                var oldCount = Count;
                var overlap = Math.Min(oldCount, newCount);
                for (var i = 0; i < overlap; i++)
                {
                    var oldItem = this[i];
                    var newItem = newItems[i];
                    if (!ReferenceEquals(oldItem, newItem))
                    {
                        this[i] = newItem;
                        changed = true;
                        if (CollectionChanged != null)
                            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Replace, newItem, oldItem, i));
                    }
                }

                if (oldCount > newCount)
                {
                    changed = true;
                    if (newCount == 0 && oldCount > 32)
                    {
                        Clear();
                        if (CollectionChanged != null)
                            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
                    }
                    else
                    {
                        for (var i = oldCount - 1; i >= newCount; i--)
                        {
                            var removed = this[i];
                            RemoveAt(i);
                            if (CollectionChanged != null)
                                OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Remove, removed, i));
                        }
                    }
                }
                else if (newCount > oldCount)
                {
                    changed = true;
                    EnsureCapacity(newCount);
                    for (var i = oldCount; i < newCount; i++)
                    {
                        var added = newItems[i];
                        Add(added);
                        if (CollectionChanged != null)
                            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Add, added, i));
                    }
                }

                if (Capacity > 8000 && newCount < 3000)
                {
                    Capacity = newCount;
                }

                return changed;
            }
        }
    }
}
