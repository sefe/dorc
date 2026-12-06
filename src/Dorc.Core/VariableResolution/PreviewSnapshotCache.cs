using System.Collections.Concurrent;
using System.Linq;

namespace Dorc.Core.VariableResolution
{
    public interface IPreviewSnapshotCache
    {
        bool TryGet<T>(string key, out T? value);

        void Set<T>(string key, T value, TimeSpan ttl);

        void InvalidateEnvironment(string? environmentName);

        void InvalidateAll();
    }

    public sealed class PreviewSnapshotCache : IPreviewSnapshotCache
    {
        internal const int DefaultMaxEntries = 256;

        private sealed record CacheEntry(object Value, DateTimeOffset ExpiresAt);

        private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);
        private readonly int _maxEntries;

        public PreviewSnapshotCache()
            : this(DefaultMaxEntries)
        {
        }

        internal PreviewSnapshotCache(int maxEntries)
        {
            _maxEntries = Math.Max(1, maxEntries);
        }

        public bool TryGet<T>(string key, out T? value)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.ExpiresAt > DateTimeOffset.UtcNow && entry.Value is T typed)
                {
                    value = typed;
                    return true;
                }

                _entries.TryRemove(key, out _);
            }

            value = default;
            return false;
        }

        public void Set<T>(string key, T value, TimeSpan ttl)
        {
            if (value == null || ttl <= TimeSpan.Zero)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            EvictExpired(now);

            if (_entries.Count >= _maxEntries && !_entries.ContainsKey(key))
            {
                var overflow = _entries.Count - _maxEntries + 1;
                foreach (var oldest in _entries.OrderBy(kvp => kvp.Value.ExpiresAt).Take(overflow))
                {
                    _entries.TryRemove(oldest.Key, out _);
                }
            }

            _entries[key] = new CacheEntry(value, now.Add(ttl));
        }

        public void InvalidateEnvironment(string? environmentName)
        {
            // Environment snapshots inherit values from ancestor environments, so any
            // scoped edit can affect descendant previews; clear all snapshots conservatively.
            InvalidateAll();
        }

        public void InvalidateAll()
        {
            _entries.Clear();
        }

        private void EvictExpired(DateTimeOffset now)
        {
            foreach (var expired in _entries.Where(kvp => kvp.Value.ExpiresAt <= now))
            {
                _entries.TryRemove(expired.Key, out _);
            }
        }
    }
}
