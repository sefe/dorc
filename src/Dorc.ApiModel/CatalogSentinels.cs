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
            @"(?:^vstfs:///Build/Build/(?<id>\d+)(?:$|[/?#])|/_apis/build/builds/(?<id>\d+)(?:$|[/?#])|/_build/results\?(?:[^&#]*&)*buildId=(?<id>\d+)(?:$|[&#]))",
            RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));

        public static bool TryParseBuildIdFromUri(string buildUri, out int buildId)
        {
            buildId = 0;
            if (string.IsNullOrWhiteSpace(buildUri))
            {
                return false;
            }

            var match = BuildIdUriRegex.Match(buildUri.Trim());
            return match.Success && int.TryParse(match.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out buildId);
        }
    }
}
