using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Dorc.ApiModel
{
    public static class CatalogSentinels
    {
        public const string BundledCatalogPrefix = "catalog://bundled";
        public const string CatalogSchemePrefix = "dorc-catalog://";

        private static readonly Regex BuildIdUriRegex = new Regex(
            @"builds/(\d+)(?:$|[/?#])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        public static bool TryParseBuildIdFromUri(string buildUri, out int buildId)
        {
            buildId = 0;
            if (string.IsNullOrWhiteSpace(buildUri))
            {
                return false;
            }

            var match = BuildIdUriRegex.Match(buildUri);
            return match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out buildId);
        }
    }
}
