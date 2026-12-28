using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using System.Threading;
using Flow.Launcher.Plugin;

namespace Flow.Launcher.Storage
{
    public class UserSelectedRecord
    {
        private const int HASH_MULTIPLIER = 31;
        private const int HASH_INITIAL = 23;
        internal const int MaxCapacity = 4096;

        private readonly Lock _legacyMigrationLock = new();
        private int _evicting;

        [JsonInclude]
        public ConcurrentDictionary<int, int> recordsWithQuery { get; private set; }

        [JsonInclude, JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, int> records { get; private set; }

        public UserSelectedRecord()
        {
            recordsWithQuery = new ConcurrentDictionary<int, int>();
        }

        private static int GenerateStaticHashCode(string s, int start = HASH_INITIAL)
        {
            if (s == null)
            {
                return start;
            }

            unchecked
            {
                // skip the empty space
                // https://stackoverflow.com/a/5155015 31 prime and is 2^5 - 1 which allows fast
                //    optimization without information lost when int overflow

                for (int i = 0; i < s.Length; i++)
                {
                    start = start * HASH_MULTIPLIER + s[i];
                }

                return start;
            }
        }

        private static int GenerateResultHashCode(Result result)
        {
            if (string.IsNullOrEmpty(result.RecordKey))
            {
                int hashcode = GenerateStaticHashCode(result.Title);
                return GenerateStaticHashCode(result.SubTitle, hashcode);
            }
            else
            {
                return GenerateStaticHashCode(result.RecordKey);
            }
        }

        private static int GenerateQueryAndResultHashCode(Query query, Result result)
        {
            // query is null when user select the context menu item directly of one item from query list
            // so we only need to consider the result
            if (query == null)
            {
                return GenerateResultHashCode(result);
            }

            int hashcode = GenerateStaticHashCode(query.ActionKeyword);
            hashcode = GenerateStaticHashCode(query.Search, hashcode);

            if (string.IsNullOrEmpty(result.RecordKey))
            {
                hashcode = GenerateStaticHashCode(result.Title, hashcode);
                hashcode = GenerateStaticHashCode(result.SubTitle, hashcode);
            }
            else
            {
                hashcode = GenerateStaticHashCode(result.RecordKey, hashcode);
            }

            return hashcode;
        }

        private void TransformOldRecords()
        {
            if (records == null)
                return;

            lock (_legacyMigrationLock)
            {
                if (records == null)
                    return;

                var localRecords = records;
                records = null;

                foreach (var pair in localRecords)
                {
                    recordsWithQuery.TryAdd(GenerateStaticHashCode(pair.Key), pair.Value);
                }
            }
        }

        public void Add(Result result)
        {
            TransformOldRecords();

            var keyWithQuery = GenerateQueryAndResultHashCode(result.OriginQuery, result);
            recordsWithQuery.AddOrUpdate(keyWithQuery, 1, static (_, existing) => existing + 1);

            var keyWithoutQuery = GenerateResultHashCode(result);
            recordsWithQuery.AddOrUpdate(keyWithoutQuery, 1, static (_, existing) => existing + 1);

            if (recordsWithQuery.Count > MaxCapacity)
            {
                TrimIfNeeded();
            }
        }

        private void TrimIfNeeded()
        {
            if (Interlocked.CompareExchange(ref _evicting, 1, 0) != 0)
                return;

            try
            {
                var targetCount = MaxCapacity * 3 / 4;
                var excess = recordsWithQuery.Count - targetCount;
                if (excess <= 0)
                    return;

                // Evict lowest-count entries first so frequently selected items remain preserved.
                var minThreshold = 1;
                while (excess > 0 && recordsWithQuery.Count > targetCount)
                {
                    var removedAny = false;
                    foreach (var kvp in recordsWithQuery)
                    {
                        if (kvp.Value <= minThreshold)
                        {
                            if (recordsWithQuery.TryRemove(kvp))
                            {
                                removedAny = true;
                                if (--excess <= 0)
                                    break;
                            }
                        }
                    }

                    if (!removedAny)
                    {
                        if (minThreshold >= int.MaxValue / 2)
                            break;
                        minThreshold *= 2;
                    }
                }
            }
            finally
            {
                Volatile.Write(ref _evicting, 0);
            }
        }

        public int GetSelectedCount(Result result)
        {
            var selectedCount = 0;

            recordsWithQuery.TryGetValue(GenerateQueryAndResultHashCode(result.OriginQuery, result), out int value);
            selectedCount += value * 5;

            recordsWithQuery.TryGetValue(GenerateResultHashCode(result), out value);
            selectedCount += value;

            return selectedCount;
        }
    }
}
