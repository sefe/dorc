using System.Collections.Concurrent;
using System.Linq;
using System.Threading;

namespace Dorc.Core.VariableResolution
{
    public interface IPreviewSnapshotCache
    {
        long Version { get; }

        bool TryGet<T>(string key, out T? value);

        void Set<T>(string key, T value, TimeSpan ttl);

        void SetIfVersion<T>(string key, T value, TimeSpan ttl, long expectedVersion);

        void InvalidateEnvironment(string? environmentName);

        void InvalidateAll();
    }

    public sealed class PreviewSnapshotCache : IPreviewSnapshotCache
    {
        internal const int DefaultMaxEntries = 256;

        private sealed record CacheEntry(object Value, DateTimeOffset ExpiresAt);

        private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.Ordinal);
        private readonly object _evictionLock = new();
        private readonly int _maxEntries;
        private long _version;

        public static string? BuildGlobalPrincipalCacheKey(System.Security.Claims.ClaimsPrincipal? user, bool isAdmin)
        {
            if (user == null)
            {
                return null;
            }

            var claim = user.FindFirst("oid")
                ?? user.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")
                ?? user.FindFirst("sub")
                ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier);

            if (claim == null || string.IsNullOrWhiteSpace(claim.Value))
            {
                return null;
            }

            var issuer = string.IsNullOrWhiteSpace(claim.Issuer) ? "local" : claim.Issuer;
            return $"{issuer.Length}:{issuer}|{claim.Type.Length}:{claim.Type}|{claim.Value.Length}:{claim.Value}|admin:{isAdmin}";
        }

        public PreviewSnapshotCache()
            : this(DefaultMaxEntries)
        {
        }

        internal PreviewSnapshotCache(int maxEntries)
        {
            _maxEntries = Math.Max(1, maxEntries);
        }

        public long Version => Volatile.Read(ref _version);

        public bool TryGet<T>(string key, out T? value)
        {
            if (_entries.TryGetValue(key, out var entry))
            {
                if (entry.ExpiresAt <= DateTimeOffset.UtcNow)
                {
                    _entries.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
                    value = default;
                    return false;
                }

                if (entry.Value is T typed)
                {
                    value = typed;
                    return true;
                }
            }

            value = default;
            return false;
        }

        public void Set<T>(string key, T value, TimeSpan ttl)
        {
            SetInternal(key, value, ttl, expectedVersion: null);
        }

        public void SetIfVersion<T>(string key, T value, TimeSpan ttl, long expectedVersion)
        {
            SetInternal(key, value, ttl, expectedVersion);
        }

        public void InvalidateEnvironment(string? environmentName)
        {
            // Environment snapshots inherit values from ancestor environments, so any
            // scoped edit can affect descendant previews; clear all snapshots conservatively.
            InvalidateAll();
        }

        public void InvalidateAll()
        {
            lock (_evictionLock)
            {
                Interlocked.Increment(ref _version);
                _entries.Clear();
            }
        }

        private void SetInternal<T>(string key, T value, TimeSpan ttl, long? expectedVersion)
        {
            if (value == null || ttl <= TimeSpan.Zero)
            {
                return;
            }

            var now = DateTimeOffset.UtcNow;
            lock (_evictionLock)
            {
                if (expectedVersion.HasValue && Volatile.Read(ref _version) != expectedVersion.Value)
                {
                    return;
                }

                EvictExpired(now);

                if (_entries.Count >= _maxEntries && !_entries.ContainsKey(key))
                {
                    var overflow = _entries.Count - _maxEntries + 1;
                    foreach (var oldest in _entries.OrderBy(kvp => kvp.Value.ExpiresAt).Take(overflow))
                    {
                        _entries.TryRemove(oldest);
                    }
                }

                _entries[key] = new CacheEntry(value, now.Add(ttl));
            }
        }

        private void EvictExpired(DateTimeOffset now)
        {
            foreach (var expired in _entries.Where(kvp => kvp.Value.ExpiresAt <= now))
            {
                _entries.TryRemove(expired);
            }
        }
    }
}
