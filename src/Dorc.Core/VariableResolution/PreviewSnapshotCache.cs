using System.Collections.Concurrent;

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
        private sealed record CacheEntry(object Value, DateTimeOffset ExpiresAt, string? EnvironmentName);

        private readonly ConcurrentDictionary<string, CacheEntry> _entries = new(StringComparer.OrdinalIgnoreCase);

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

            var envName = ExtractEnvironmentTag(key);
            _entries[key] = new CacheEntry(value, DateTimeOffset.UtcNow.Add(ttl), envName);
        }

        public void InvalidateEnvironment(string? environmentName)
        {
            if (string.IsNullOrWhiteSpace(environmentName))
            {
                InvalidateAll();
                return;
            }

            foreach (var kvp in _entries)
            {
                if (string.Equals(kvp.Value.EnvironmentName, environmentName, StringComparison.OrdinalIgnoreCase) ||
                    kvp.Value.EnvironmentName == null)
                {
                    _entries.TryRemove(kvp.Key, out _);
                }
            }
        }

        public void InvalidateAll()
        {
            _entries.Clear();
        }

        private static string? ExtractEnvironmentTag(string key)
        {
            const string prefix = "env:";
            if (!key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var rest = key.Substring(prefix.Length);
            var sep = rest.IndexOf('|');
            return sep >= 0 ? rest.Substring(0, sep) : rest;
        }
    }
}
