using Dorc.ApiModel;

namespace Dorc.Core.VariableResolution
{
    public sealed record TagTokenGroup(
        string TokenName,
        string NormalizedTag,
        IReadOnlyList<string> Values,
        string? CollisionDiagnostic);

    public static class TagTokenNamer
    {
        public static string NormalizeTag(string tag)
        {
            return (tag ?? string.Empty).Trim().Replace(" ", "_");
        }

        public static string BuildTokenName(string prefix, string tag)
        {
            return $"{prefix}{NormalizeTag(tag)}";
        }

        public static IReadOnlyList<TagTokenGroup> GroupByNormalizedTag(
            string prefix,
            IEnumerable<(string? Name, IEnumerable<string> Tags)> taggedItems,
            bool throwOnCollision)
        {
            var tagWithNames = new Dictionary<string, List<string>>(TagString.Comparer);
            foreach (var (name, tags) in taggedItems)
            {
                if (string.IsNullOrWhiteSpace(name))
                {
                    continue;
                }

                var seenRawTags = new HashSet<string>(TagString.Comparer);
                foreach (var rawTag in tags)
                {
                    if (string.IsNullOrWhiteSpace(rawTag))
                    {
                        continue;
                    }

                    var tag = rawTag.Trim();
                    if (!seenRawTags.Add(tag))
                    {
                        continue;
                    }

                    if (tagWithNames.TryGetValue(tag, out var names))
                    {
                        names.Add(name);
                    }
                    else
                    {
                        tagWithNames[tag] = new List<string> { name };
                    }
                }
            }

            var emittedKeys = new Dictionary<string, string>(TagString.Comparer);
            var groups = new Dictionary<string, TagTokenGroup>(TagString.Comparer);

            foreach (var kvp in tagWithNames)
            {
                var normalizedTag = NormalizeTag(kvp.Key);
                var tokenName = $"{prefix}{normalizedTag}";

                if (!VariableTokenRules.IsValidTokenName(tokenName))
                {
                    if (!throwOnCollision)
                    {
                        groups[normalizedTag] = new TagTokenGroup(
                            tokenName,
                            normalizedTag,
                            Array.Empty<string>(),
                            $"Tag '{kvp.Key}' contains characters not allowed in variable tokens ('{tokenName}'). Only letters, digits, '_', '.', and '-' are supported.");
                    }

                    continue;
                }

                if (emittedKeys.TryGetValue(normalizedTag, out var conflictingTag))
                {
                    var diagnostic =
                        $"Tags '{conflictingTag}' and '{kvp.Key}' both produce deployment variable '{tokenName}'. Rename one tag before deployment.";
                    if (throwOnCollision)
                    {
                        throw new InvalidOperationException(diagnostic);
                    }

                    groups[normalizedTag] = new TagTokenGroup(
                        tokenName,
                        normalizedTag,
                        Array.Empty<string>(),
                        diagnostic);
                    continue;
                }

                emittedKeys[normalizedTag] = kvp.Key;
                groups[normalizedTag] = new TagTokenGroup(
                    tokenName,
                    normalizedTag,
                    kvp.Value,
                    null);
            }

            return groups.Values.ToList();
        }
    }
}
