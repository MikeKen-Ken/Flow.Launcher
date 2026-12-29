using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Threading;
using Flow.Launcher.Core.Plugin;
using Flow.Launcher.History;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.Storage
{
    public class History
    {
        private readonly Lock _historyLock = new();
        private List<LastOpenedHistoryResult> _lastOpenedHistoryItems = [];

        [JsonInclude]
#pragma warning disable CS0618 // Type or member is obsolete
        public List<HistoryItem> Items { get; private set; } = [];
#pragma warning restore CS0618 // Type or member is obsolete

        [JsonInclude]
        public List<LastOpenedHistoryResult> LastOpenedHistoryItems
        {
            get => Volatile.Read(ref _lastOpenedHistoryItems);
            private set => Volatile.Write(ref _lastOpenedHistoryItems, value ?? []);
        }

        private readonly int _maxHistory = 300;

        /// <summary>
        /// Returns a point-in-time snapshot of <see cref="LastOpenedHistoryItems"/> safe for concurrent enumeration.
        /// </summary>
        public IReadOnlyList<LastOpenedHistoryResult> GetLastOpenedHistoryItemsSnapshot() =>
            Volatile.Read(ref _lastOpenedHistoryItems);

        /// <summary>
        /// Migrate legacy history data (stored in <see cref="Items"/>) into the new
        /// <see cref="LastOpenedHistoryResult"/> format and append them to
        /// <see cref="LastOpenedHistoryItems"/>.
        /// </summary>
        [Obsolete("For backwards compatibility. Remove after release v2.3.0")]
        public void PopulateHistoryFromLegacyHistory()
        {
            lock (_historyLock)
            {
                if (Items.Count == 0) return;

                var updated = new List<LastOpenedHistoryResult>(_lastOpenedHistoryItems);
                // Migrate old history items to new LastOpenedHistoryItems
                foreach (var item in Items)
                {
                    updated.Add(new LastOpenedHistoryResult
                    {
                        Title = Localize.executeQuery(item.Query),
                        OriginQuery = new Query { TrimmedQuery = item.Query },
                        Query = item.Query,
                        Action = _ =>
                        {
                            App.API.BackToQueryResults();
                            App.API.ChangeQuery(item.Query);
                            return false;
                        },
                        ExecutedDateTime = item.ExecutedDateTime
                    });
                }
                Items = [];
                Volatile.Write(ref _lastOpenedHistoryItems, updated);
            }
        }

        /// <summary>
        /// Records a result into the last-opened history list (<see cref="LastOpenedHistoryItems"/>).
        /// This will also update the IcoPath if existing history item has one that is different.
        /// Reusing a stored entry refreshes its execution time and moves it to the most recent position.
        /// </summary>
        /// <param name="result">The result to add to history. Must have a non-empty <see cref="Result.OriginQuery"/>.<see cref="Query.TrimmedQuery"/>.</param>
        /// <param name="fromContextMenu">True when <paramref name="result"/> describes a context-menu action on a source result.</param>
        /// <returns><see langword="true"/> when stored history changed.</returns>
        public bool Add(Result result, bool fromContextMenu = false, bool runAsAdministrator = false)
        {
            // Display copies have an empty plugin ID and may carry the home query.
            // Refresh their stored source without saving the presentation fields.
            if (result is LastOpenedHistoryResult { SourceHistoryItem: { } source })
            {
                lock (_historyLock)
                {
                    if (!_lastOpenedHistoryItems.Contains(source))
                        return false;

                    var updatedSourceList = new List<LastOpenedHistoryResult>(_lastOpenedHistoryItems);
                    MarkMostRecent(updatedSourceList, source);
                    Volatile.Write(ref _lastOpenedHistoryItems, updatedSourceList);
                    return true;
                }
            }

            if (string.IsNullOrEmpty(result.OriginQuery.TrimmedQuery)) return false;
            // History results triggered from homepage do not contain PluginID,
            // these are intentionally not saved otherwise cause duplicates due to subtitle
            // containing datetime string.
            if (string.IsNullOrEmpty(result.PluginID)) return false;

            var pluginMetadata = PluginManager.GetPluginForId(result.PluginID)?.Metadata;

            lock (_historyLock)
            {
                var updated = new List<LastOpenedHistoryResult>(_lastOpenedHistoryItems);

                // If the last item is the same as the current result, just update the timestamp and the icon path
                if (updated.Count > 0 &&
                    TryGetLastOpenedHistoryResult(updated, result, fromContextMenu, runAsAdministrator, out var existingHistoryItem))
                {
                    var provenance = HistoryProvenance.Capture(result, pluginMetadata);
                    provenance.FromContextMenu = fromContextMenu;
                    provenance.RunAsAdministrator = runAsAdministrator;
                    existingHistoryItem.Provenance = provenance;

                    if (existingHistoryItem.IcoPath != result.IcoPath)
                        existingHistoryItem.IcoPath = result.IcoPath;

                    if (existingHistoryItem.Glyph?.Glyph != result.Glyph?.Glyph
                        || existingHistoryItem.Glyph?.FontFamily != result.Glyph?.FontFamily)
                        existingHistoryItem.SetGlyph(result.Glyph);

                    MarkMostRecent(updated, existingHistoryItem);
                }
                else
                {
                    // Maintain the max history limit before inserting a new entry
                    while (updated.Count >= _maxHistory)
                    {
                        updated.RemoveAt(0);
                    }

                    var historyItem = new LastOpenedHistoryResult(result, pluginMetadata);
                    historyItem.Provenance.FromContextMenu = fromContextMenu;
                    historyItem.Provenance.RunAsAdministrator = runAsAdministrator;
                    updated.Add(historyItem);
                }

                while (updated.Count > _maxHistory)
                {
                    updated.RemoveAt(0);
                }

                Volatile.Write(ref _lastOpenedHistoryItems, updated);
                return true;
            }
        }

        /// <summary>
        /// Marks a stored entry as just used and places it last, which is the most recent slot.
        /// </summary>
        private static void MarkMostRecent(List<LastOpenedHistoryResult> items, LastOpenedHistoryResult historyItem)
        {
            historyItem.ExecutedDateTime = DateTime.Now;
            var index = items.IndexOf(historyItem);
            if (index < 0 || index == items.Count - 1)
                return;

            items.RemoveAt(index);
            items.Add(historyItem);
        }

        /// <summary>
        /// Removes an item from history.
        /// </summary>
        /// <param name="historyItem">The stored history item to remove.</param>
        /// <param name="removeAllMatchingResults">
        /// Whether to remove every entry representing the same result. This is used by the last-opened history
        /// style, which displays entries with different queries as a single result.
        /// </param>
        /// <returns>The number of removed history entries.</returns>
        public int Remove(LastOpenedHistoryResult historyItem, bool removeAllMatchingResults = false)
        {
            ArgumentNullException.ThrowIfNull(historyItem);

            lock (_historyLock)
            {
                var updated = new List<LastOpenedHistoryResult>(_lastOpenedHistoryItems);
                int removed;
                if (!removeAllMatchingResults)
                {
                    removed = updated.Remove(historyItem) ? 1 : 0;
                }
                else
                {
                    removed = updated.RemoveAll(item =>
                        item.Title == historyItem.Title
                        && item.SubTitle == historyItem.SubTitle
                        && item.PluginID == historyItem.PluginID
                        && item.RecordKey == historyItem.RecordKey
                        && (item.Provenance?.RunAsAdministrator == true) == (historyItem.Provenance?.RunAsAdministrator == true)
                        && (item.Provenance?.FromContextMenu == true) == (historyItem.Provenance?.FromContextMenu == true)
                        && string.Equals(item.Provenance?.ActionId ?? string.Empty, historyItem.Provenance?.ActionId ?? string.Empty, StringComparison.Ordinal));
                }

                if (removed > 0)
                {
                    Volatile.Write(ref _lastOpenedHistoryItems, updated);
                }

                return removed;
            }
        }

        /// <summary>
        /// Attempts to find an existing <see cref="LastOpenedHistoryResult"/> in <paramref name="items"/>
        /// that is considered equal to the supplied <paramref name="result"/>.
        /// </summary>
        private static bool TryGetLastOpenedHistoryResult(
            List<LastOpenedHistoryResult> items,
            Result result,
            bool fromContextMenu,
            bool runAsAdministrator,
            out LastOpenedHistoryResult historyItem)
        {
            historyItem = items.FirstOrDefault(x => x.Matches(result, fromContextMenu, runAsAdministrator));
            return historyItem is not null;
        }

        /// <summary>
        /// Flow uses IcoPathAbsolute property to display result the icons. This refreshes the IcoPathAbsolute
        /// property using current plugin metadata by updating the PluginDirectory property, which in turn also
        /// updates IcoPath. This keeps the saved icon paths of results updated correctly if flow is moved around.
        /// </summary>
        /// <remarks> Call this after plugins are loaded/initialized.</remarks>
        public void UpdateIcoPathAbsolute()
        {
            lock (_historyLock)
            {
                var current = _lastOpenedHistoryItems;
                if (current.Count == 0) return;

                foreach (var item in current)
                {
                    if (string.IsNullOrEmpty(item.PluginID)) continue;

                    var pluginPair = PluginManager.GetPluginForId(item.PluginID);
                    if (pluginPair == null) continue;

                    item.PluginDirectory = pluginPair.Metadata.PluginDirectory;
                    var provenance = item.Provenance ?? HistoryProvenance.FromLegacy(item.Query, pluginPair.Metadata);
                    if (string.IsNullOrEmpty(provenance.PluginName))
                    {
                        provenance.PluginName = pluginPair.Metadata.Name;
                    }
                    provenance.PluginIconPath = pluginPair.Metadata.IcoPath;
                    item.Provenance = provenance;
                }
            }
        }
    }
}
