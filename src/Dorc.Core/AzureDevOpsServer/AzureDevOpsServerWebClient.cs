using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.RegularExpressions;
using Dorc.Core.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Configuration;
using Org.OpenAPITools.Api;
using Org.OpenAPITools.Client;
using Dorc.AzureDevOps.Client;
using Dorc.AzureDevOps.Client.Auth;
using Org.OpenAPITools.Model;

namespace Dorc.Core.AzureDevOpsServer
{
    public class AzureDevOpsServerWebClient : IAzureDevOpsServerWebClient
    {
        private readonly string _serverUrl;
        private readonly ILogger _log;
        private const string ApiVersion = "6.0";

        // Build-filtering patterns come from project configuration
        // (ArtefactsBuildRegex and the caller-supplied filter list), so a
        // catastrophically backtracking pattern is a misconfiguration rather
        // than an attack — but without a bound it still pins a request thread
        // indefinitely against a large build list. Matching fails fast and
        // diagnosably instead.
        private static readonly TimeSpan RegexMatchTimeout = TimeSpan.FromSeconds(5);
        private readonly IAuthTokenGenerator _authTokenGenerator;
        private static readonly IConfigurationSection AppSettings = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build().GetSection("AppSettings");

        // The Client ID is used by the application to uniquely identify itself to Azure AD.
        // The Tenant is the name or Id of the Azure AD tenant in which this application is registered.
        // The Scopes are roles set within the App registration.

        private static string tenant = AppSettings["AadTenant"];
        private static string clientId = AppSettings["AadClientId"];
        private static string secret = AppSettings["AadSecret"];
        private static string[] scopes = { AppSettings["AadScopes"] };
        private static string azureEndpointUrl = AppSettings["AzureEndpoint"] ?? "dev.azure.com";
        

        public AzureDevOpsServerWebClient(string serverUrl, ILogger<AzureDevOpsServerWebClient> log)
        {
            var aadConnectionSettings = new AadConnectionSettings(clientId, scopes, secret, tenant);
            _log = log;
            _serverUrl = serverUrl;
            // Ideally for speed of queries we only want to retrieve the connection settings once at instantiation time.
            _authTokenGenerator = AuthTokenGeneratorFactory.GetAuthTokenGenerator(aadConnectionSettings);
        }

        public List<BuildDefinitionReference> GetBuildDefinitionsForProjects(string collection, string adosProjects, string projectRegex)
        {
            return GetBuildDefinitionsForProjectsAsync(collection, adosProjects, projectRegex)
                .GetAwaiter()
                .GetResult();
        }

        public async Task<List<BuildDefinitionReference>> GetBuildDefinitionsForProjectsAsync(
            string collection,
            string adosProjects,
            string projectRegex,
            CancellationToken cancellationToken = default)
        {
            var coll = GetAzureOrgAndUrl(collection, out var azureEndpoint);

            var (config, apiClient) = ConnectTo(azureEndpoint);
            var instance = new DefinitionsApi(apiClient, apiClient, config);

            var projects = adosProjects.Split(new[] { ";" }, StringSplitOptions.RemoveEmptyEntries);
            var output = new List<BuildDefinitionReference>();

            var buildDefinitions = new List<BuildDefinitionReference>();

            foreach (var project in projects)
            {
                string? continuationToken = null;
                do
                {
                    var response = await instance.DefinitionsListWithHttpInfoAsync(
                        coll,
                        project,
                        ApiVersion,
                        continuationToken: continuationToken,
                        includeLatestBuilds: true,
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                    if (response.Data == null)
                    {
                        throw new InvalidOperationException(
                            $"Failed to retrieve Azure DevOps build definitions for project '{project}' (HTTP {(int)response.StatusCode}): {response.ErrorText}");
                    }

                    continuationToken = ExtractContinuationToken(response.Headers);

                    buildDefinitions.AddRange(response.Data);

                } while (!string.IsNullOrEmpty(continuationToken));

                output.AddRange(FilterDefinitionsByRegex(buildDefinitions, projectRegex));
                buildDefinitions.Clear();
            }

            return output;
        }

        internal static IEnumerable<BuildDefinitionReference> FilterDefinitionsByRegex(
            IEnumerable<BuildDefinitionReference> buildDefinitions,
            string? projectRegex)
        {
            if (string.IsNullOrWhiteSpace(projectRegex))
            {
                return buildDefinitions;
            }

            var regex = new Regex(projectRegex, RegexOptions.IgnoreCase, RegexMatchTimeout);
            return buildDefinitions.Where(x => x?.Name != null && regex.IsMatch(x.Name));
        }

        /// <summary>
        /// Builds the configuration and API client for one Azure DevOps
        /// endpoint. Azure DevOps Services authenticates with an AAD token;
        /// an on-premises Azure DevOps Server takes the process's Windows
        /// credentials instead. The client carries the converter that unwraps
        /// Azure DevOps's count/value list envelope, so every API must be
        /// constructed from it.
        /// </summary>
        private (Org.OpenAPITools.Client.Configuration Configuration, ApiClient Client) ConnectTo(string azureEndpoint)
        {
            var configuration = azureEndpoint.Contains(azureEndpointUrl)
                ? new Org.OpenAPITools.Client.Configuration
                {
                    BasePath = azureEndpoint,
                    AccessToken = _authTokenGenerator.GetToken()
                }
                : new Org.OpenAPITools.Client.Configuration
                {
                    BasePath = azureEndpoint,
                    UseDefaultCredentials = true
                };

            return (configuration, AzureDevOpsApiClientFactory.Create(configuration.BasePath));
        }

        private static bool IsBuildDefinitionCompletedSuccessfully(BuildDefinitionReference buildDefinition)
        {
            var latestBuild = buildDefinition.LatestBuild;
            if (latestBuild == null)
                return true;
            return latestBuild.Status == Build.StatusEnum.Completed &&
                (latestBuild.Result == Build.ResultEnum.Succeeded || latestBuild.Result == Build.ResultEnum.PartiallySucceeded);
        }

        private static string GetAzureOrgAndUrl(string collection, out string azureEndpoint)
        {
            if (collection.EndsWith("/"))
            {
                collection = collection.Remove(collection.Length - 1);
            }

            var lastIndexOf = collection.LastIndexOf("/", StringComparison.InvariantCultureIgnoreCase);
            var coll = collection.Substring(lastIndexOf + 1);
            azureEndpoint = collection.Substring(0, lastIndexOf + 1);
            return coll;
        }

        public async Task<List<Build>> GetBuildsFromDefinitionsAsync(string collection, List<BuildDefinitionReference> buildDefinitions, int requestSize = 10, CancellationToken cancellationToken = default)
        {
            var coll = GetAzureOrgAndUrl(collection, out var azureEndpoint);

            var (config, apiClient) = ConnectTo(azureEndpoint);
            var instance = new BuildsApi(apiClient, apiClient, config);

            var projects = buildDefinitions.Select(def => def.Project.Name).Distinct().ToList();

            var builds = new List<Build>();

            foreach (var project in projects)
            {
                var defsForProject = buildDefinitions.Where(def => def.Project.Name.Equals(project));
                var defIds = defsForProject.Select(d => d.Id);

                string? continuationToken = null;
                do
                {
                    var response = await instance.BuildsListWithHttpInfoAsync(coll, project, ApiVersion,
                        definitions: string.Join(",", defIds),
                        continuationToken: continuationToken,
                        cancellationToken: cancellationToken);
                    if (response.Data == null)
                    {
                        throw new InvalidOperationException(
                            $"Failed to retrieve Azure DevOps builds for project '{project}' (HTTP {(int)response.StatusCode}): {response.ErrorText}");
                    }

                    continuationToken = ExtractContinuationToken(response.Headers);

                    builds.AddRange(response.Data);

                } while (!string.IsNullOrEmpty(continuationToken));
            }
            return builds;
        }


        public async Task<List<Build>> GetBuildsFromBuildNumberAsync(string collection, string buildNumber, string projectName, int requestSize = 10, CancellationToken cancellationToken = default)
        {
            var coll = GetAzureOrgAndUrl(collection, out var azureEndpoint);

            var (config, apiClient) = ConnectTo(azureEndpoint);
            var instance = new BuildsApi(apiClient, apiClient, config);

            var builds = new List<Build>();

            var buildStatusResultFilters = new List<BuildApiFilter>
                {
                    new BuildApiFilter(null, Build.ResultEnum.Succeeded ),
                    new BuildApiFilter(null, Build.ResultEnum.PartiallySucceeded),
                    new BuildApiFilter(Build.StatusEnum.InProgress, null)
                };

            foreach (var filter in buildStatusResultFilters)
            {
                string? continuationToken = null;
                do
                {
                    var response = await instance.BuildsListWithHttpInfoAsync(coll, projectName, ApiVersion,
                        buildNumber: buildNumber + "*",
                        statusFilter: filter.Status != null ? filter.Status.ToString() : null,
                        resultFilter: filter.Result != null ? filter.Result.ToString() : null,
                        continuationToken: continuationToken,
                        cancellationToken: cancellationToken);
                    if (response.Data == null)
                    {
                        throw new InvalidOperationException(
                            $"Failed to retrieve Azure DevOps builds for '{buildNumber}' in project '{projectName}' (HTTP {(int)response.StatusCode}): {response.ErrorText}");
                    }

                    continuationToken = ExtractContinuationToken(response.Headers);

                    builds.AddRange(response.Data);

                } while (!string.IsNullOrEmpty(continuationToken));
            }
            return builds;
        }

        internal static string? ExtractContinuationToken(Org.OpenAPITools.Client.Multimap<string, string>? headers)
        {
            if (headers == null)
            {
                return null;
            }

            foreach (var header in headers)
            {
                if (header.Key.Equals("X-MS-ContinuationToken", StringComparison.OrdinalIgnoreCase))
                {
                    return header.Value.FirstOrDefault();
                }
            }

            return null;
        }

        public List<Build> FilterBuildsByRegex(List<string> regexList, List<Build> buildsForProject)
        {
            var regexes = regexList.Select(x => new Regex(x, RegexOptions.None, RegexMatchTimeout)).ToArray();

            var buildNames = buildsForProject.Select(x => x.BuildNumber).Where(x => regexes.Any(r => r.IsMatch(x)));

            var buildValues = buildsForProject.AsParallel().Where(x => buildNames.Contains(x.BuildNumber));

            var buildValuesList = buildValues.ToList();
            return buildValuesList;
        }

        public List<BuildArtifact> GetBuildArtifacts(string collection, string project, string buildUri)
        {
            return GetBuildArtifacts(collection, project, ExtractBuildId(buildUri));
        }

        public List<BuildArtifact> GetBuildArtifacts(string collection, string project, int buildId)
        {
            var coll = GetAzureOrgAndUrl(collection, out var azureEndpoint);
            var (config, apiClient) = ConnectTo(azureEndpoint);
            var instance = new ArtifactsApi(apiClient, apiClient, config);

            string apiVersion = ApiVersion;
            return instance.ArtifactsList(coll, project, buildId, apiVersion);
        }

        public int ExtractBuildId(string buildUri)
        {
            var uri = new Uri(buildUri);
            return Convert.ToInt32(uri.LocalPath.Split('/').Last());
        }

        public async Task<string?> TryReadArtifactFileTextAsync(string artifactDownloadUrl, string fileName)
        {
            if (string.IsNullOrWhiteSpace(artifactDownloadUrl) || string.IsNullOrWhiteSpace(fileName))
                return null;

            var sanitizedFileName = Path.GetFileName(fileName);
            if (string.IsNullOrWhiteSpace(sanitizedFileName))
                return null;

            if (artifactDownloadUrl.StartsWith("file", StringComparison.OrdinalIgnoreCase) ||
                artifactDownloadUrl.StartsWith(@"\\", StringComparison.Ordinal))
            {
                if (artifactDownloadUrl.Contains("..", StringComparison.Ordinal) ||
                    fileName.Contains("..", StringComparison.Ordinal) ||
                    fileName.Contains('/', StringComparison.Ordinal) ||
                    fileName.Contains('\\', StringComparison.Ordinal))
                {
                    return null;
                }

                var localPath = Security.PathConfinement.Canonicalise(artifactDownloadUrl);
                if (string.IsNullOrWhiteSpace(localPath) || localPath.Contains("..", StringComparison.Ordinal))
                    return null;

                var targetPath = localPath.EndsWith($"\\{sanitizedFileName}", StringComparison.OrdinalIgnoreCase)
                    ? localPath
                    : Path.Combine(localPath, sanitizedFileName);

                var dirInfo = new DirectoryInfo(Path.GetDirectoryName(targetPath) ?? string.Empty);
                if (!dirInfo.Exists)
                    return null;

                var matchingFile = dirInfo.EnumerateFiles(sanitizedFileName, SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (matchingFile == null)
                    return null;

                using var reader = matchingFile.OpenText();
                return await reader.ReadToEndAsync().ConfigureAwait(false);
            }

            if (!Uri.TryCreate(artifactDownloadUrl, UriKind.Absolute, out var downloadUri) ||
                (downloadUri.Scheme != Uri.UriSchemeHttp && downloadUri.Scheme != Uri.UriSchemeHttps))
            {
                return null;
            }

            using var handler = new HttpClientHandler();
            var isCloudAdo = downloadUri.Host.Contains(azureEndpointUrl, StringComparison.OrdinalIgnoreCase);
            if (!isCloudAdo)
            {
                handler.UseDefaultCredentials = true;
            }

            using var httpClient = new HttpClient(handler);
            if (isCloudAdo)
            {
                var token = _authTokenGenerator.GetToken();
                if (!string.IsNullOrEmpty(token))
                {
                    httpClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                }
            }

            using var response = await httpClient.GetAsync(downloadUri, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                _log.LogWarning("Failed to download Azure DevOps artifact (HTTP {StatusCode}).", (int)response.StatusCode);
                return null;
            }

            await using var responseStream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var memoryStream = new MemoryStream();
            await responseStream.CopyToAsync(memoryStream).ConfigureAwait(false);
            memoryStream.Position = 0;

            return TryExtractTextFromZipOrRawStream(memoryStream, sanitizedFileName);
        }

        internal static string? TryExtractTextFromZipOrRawStream(Stream stream, string targetFileName)
        {
            const long maxEntryBytes = 1024 * 1024; // 1 MB guard for bundle metadata files

            try
            {
                using var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: true);
                var entry = archive.Entries.FirstOrDefault(e =>
                    string.Equals(e.Name, targetFileName, StringComparison.OrdinalIgnoreCase));

                if (entry == null || entry.Length > maxEntryBytes)
                    return null;

                using var entryStream = entry.Open();
                using var reader = new StreamReader(entryStream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                return reader.ReadToEnd();
            }
            catch (InvalidDataException)
            {
                // Not a zip archive — ignore unless caller explicitly pointed at a raw file URL.
                return null;
            }
        }
    }
}