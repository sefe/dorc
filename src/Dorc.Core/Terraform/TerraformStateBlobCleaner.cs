using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Microsoft.Extensions.Logging;

namespace Dorc.Core.Terraform
{
    public sealed class TerraformStateBlobCleaner : ITerraformStateBlobCleaner
    {
        public const string StorageAccountPropertyName = "TerraformStateStorageAccount";
        public const string ContainerNamePropertyName = "TerraformStateContainerName";
        public const string KeyPropertyName = "TerraformStateKey";
        private const string ClientIdPropertyName = "TerraformClientId";
        private const string ClientSecretPropertyName = "TerraformClientSecret";
        private const string TenantIdPropertyName = "TerraformTenantId";

        internal const int MaxDeleteAttempts = 3;
        internal static readonly TimeSpan CleanupTimeout = TimeSpan.FromSeconds(15);
        internal static readonly TimeSpan ImdsTimeout = TimeSpan.FromSeconds(3);
        internal static readonly TimeSpan CliTimeout = TimeSpan.FromSeconds(8);
        internal static readonly TimeSpan LeaseReleaseTimeout = TimeSpan.FromSeconds(5);
        internal static TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromMilliseconds(200);
        internal static string ResolveAzCliExecutableForPlatform(bool isWindows) =>
            isWindows ? "az.cmd" : "az";
        internal static Func<string> DefaultAzCliExecutableResolver { get; set; } =
            () => ResolveAzCliExecutableForPlatform(OperatingSystem.IsWindows());

        private static readonly Regex StorageAccountNamePattern = new(
            "^[a-z0-9]{3,24}$",
            RegexOptions.Compiled | RegexOptions.CultureInvariant);
        private static readonly char[] UnsafeCmdMetacharacters = { '&', '|', '<', '>', '^', '%', '!', '"', '\r', '\n' };
        private static readonly HttpClient SharedHttpClient = new();

        internal sealed record ArmCredentialSet(string ClientId, string ClientSecret, string TenantId);

        private enum AttemptOutcome
        {
            Deleted,
            NotFound,
            TransientFailure,
            PermanentFailure,
        }

        private readonly ILogger _logger;
        private readonly HttpClient _httpClient;
        private readonly Func<string, string, string, ArmCredentialSet?, CancellationToken, Task<TerraformStateBlobCleanupResult>> _deleteBlobAsync;
        private readonly Func<string, string?> _environmentVariableGetter;
        private readonly Func<CancellationToken, Task<string?>>? _cliTokenProvider;

        public TerraformStateBlobCleaner(
            ILogger<TerraformStateBlobCleaner> logger)
            : this((ILogger)logger, null, null, null, null)
        {
        }

        internal TerraformStateBlobCleaner(
            ILogger logger,
            Func<string, string, string, ArmCredentialSet?, CancellationToken, Task<TerraformStateBlobCleanupResult>>? deleteBlobAsync = null,
            HttpClient? httpClient = null,
            Func<string, string?>? environmentVariableGetter = null,
            Func<CancellationToken, Task<string?>>? cliTokenProvider = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _httpClient = httpClient ?? SharedHttpClient;
            _deleteBlobAsync = deleteBlobAsync ?? DefaultDeleteBlobAsync;
            _environmentVariableGetter = environmentVariableGetter ?? Environment.GetEnvironmentVariable;
            _cliTokenProvider = cliTokenProvider;
        }

        public TerraformStateBlobCleaner(
            ILogger logger,
            HttpClient httpClient)
            : this(logger, null, httpClient, null, null)
        {
        }

        public async Task<bool> DeleteStateBlobIfConfiguredAsync(
            ScriptGroup? scriptGroup,
            CancellationToken cancellationToken = default)
        {
            var result = await DeleteStateBlobAsync(
                scriptGroup?.TerraformStateStorageAccount,
                scriptGroup?.TerraformStateContainerName,
                scriptGroup?.TerraformStateKey,
                scriptGroup?.CommonProperties,
                cancellationToken).ConfigureAwait(false);
            return result.BlobRemoved;
        }

        public async Task<TerraformStateBlobCleanupResult> DeleteStateBlobAsync(
            string? storageAccount,
            string? containerName,
            string? key,
            IDictionary<string, VariableValue>? commonProperties = null,
            CancellationToken cancellationToken = default)
        {
            var normalizedAccount = !string.IsNullOrWhiteSpace(storageAccount) ? storageAccount.Trim() : null;
            var normalizedContainer = !string.IsNullOrWhiteSpace(containerName) ? containerName.Trim() : null;
            var normalizedKey = !string.IsNullOrWhiteSpace(key) ? key.Trim() : null;

            if (normalizedAccount is null || normalizedContainer is null || normalizedKey is null)
            {
                _logger.LogInformation(
                    "Skipping Terraform state blob cleanup: backend configuration is not present.");
                return new TerraformStateBlobCleanupResult(
                    TerraformStateBlobCleanupOutcome.NotConfigured,
                    "Backend configuration is not present.");
            }

            if (!IsValidStorageAccountName(normalizedAccount))
            {
                _logger.LogWarning(
                    "Refusing to delete Terraform state blob with invalid storage account name {StorageAccount}. Storage account name must match ^[a-z0-9]{{3,24}}$.",
                    normalizedAccount);
                return new TerraformStateBlobCleanupResult(
                    TerraformStateBlobCleanupOutcome.Failed,
                    $"Invalid storage account name '{normalizedAccount}'.");
            }

            if (!IsValidStateBlobKey(normalizedKey))
            {
                _logger.LogWarning(
                    "Refusing to delete Terraform state blob with invalid state key {StateKey}. Key must match '{{project}}/{{component}}/{{env}}.tfstate' without path traversal segments.",
                    normalizedKey);
                return new TerraformStateBlobCleanupResult(
                    TerraformStateBlobCleanupOutcome.Failed,
                    $"Invalid state blob key '{normalizedKey}'.");
            }

            try
            {
                var credentials = ResolveArmCredentials(commonProperties);
                var result = await _deleteBlobAsync(normalizedAccount, normalizedContainer, normalizedKey, credentials, cancellationToken).ConfigureAwait(false);
                if (result.BlobRemoved)
                {
                    _logger.LogInformation(
                        "Terraform state blob cleanup for {StateKey} in container {ContainerName} (storage account {StorageAccount}) completed with outcome {Outcome}.",
                        normalizedKey,
                        normalizedContainer,
                        normalizedAccount,
                        result.Outcome);
                }
                else
                {
                    _logger.LogInformation(
                        "Terraform state blob {StateKey} in container {ContainerName} (storage account {StorageAccount}) was not deleted (outcome {Outcome}).",
                        normalizedKey,
                        normalizedContainer,
                        normalizedAccount,
                        result.Outcome);
                }

                return result;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to delete Terraform state blob {StateKey} from {StorageAccount}/{ContainerName}.",
                    normalizedKey,
                    normalizedAccount,
                    normalizedContainer);
                return new TerraformStateBlobCleanupResult(
                    TerraformStateBlobCleanupOutcome.Failed,
                    ex.Message);
            }
        }

        public static bool IsValidStorageAccountName(string? storageAccount) =>
            !string.IsNullOrEmpty(storageAccount) && StorageAccountNamePattern.IsMatch(storageAccount);

        public static bool IsValidStateBlobKey(string? key)
        {
            if (string.IsNullOrWhiteSpace(key)
                || key.Contains('\\', StringComparison.Ordinal)
                || !key.EndsWith(".tfstate", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var segments = key.Split('/');
            if (segments.Length < 3)
            {
                return false;
            }

            foreach (var segment in segments)
            {
                if (string.IsNullOrWhiteSpace(segment)
                    || segment == "."
                    || segment.Contains("..", StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return segments[^1].Length > ".tfstate".Length;
        }

        internal static ArmCredentialSet? ResolveArmCredentials(IDictionary<string, VariableValue>? properties)
        {
            var clientId = GetPropertyValue(properties, ClientIdPropertyName);
            var clientSecret = GetPropertyValue(properties, ClientSecretPropertyName);
            var tenantId = GetPropertyValue(properties, TenantIdPropertyName);

            if (clientId is null && clientSecret is null && tenantId is null)
            {
                return null;
            }

            if (clientId is null || clientSecret is null || tenantId is null)
            {
                throw new InvalidOperationException(
                    $"Partial Terraform credential configuration: set all of {ClientIdPropertyName}, {ClientSecretPropertyName}, and {TenantIdPropertyName}, or none.");
            }

            if (!Guid.TryParse(clientId, out _) || !Guid.TryParse(tenantId, out _))
            {
                throw new InvalidOperationException(
                    $"'{ClientIdPropertyName}' and '{TenantIdPropertyName}' must be valid GUIDs.");
            }

            return new ArmCredentialSet(clientId, clientSecret, tenantId);
        }

        private static string? GetPropertyValue(IDictionary<string, VariableValue>? properties, string name)
        {
            if (properties is null || !properties.TryGetValue(name, out var variable))
            {
                return null;
            }

            var value = variable?.Value?.ToString();
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private async Task<TerraformStateBlobCleanupResult> DefaultDeleteBlobAsync(
            string storageAccount,
            string containerName,
            string key,
            ArmCredentialSet? credentials,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(CleanupTimeout);
            var boundedToken = timeoutCts.Token;

            var accessToken = credentials is not null
                ? await AcquireClientSecretAccessTokenAsync(
                      credentials.TenantId,
                      credentials.ClientId,
                      credentials.ClientSecret,
                      boundedToken).ConfigureAwait(false)
                  ?? await AcquireAmbientAccessTokenAsync(boundedToken).ConfigureAwait(false)
                : await AcquireAmbientAccessTokenAsync(boundedToken).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                _logger.LogWarning(
                    "Unable to acquire Azure Storage access token for state blob cleanup via SPN, Workload Identity, Managed Identity, or Azure CLI; failing state blob cleanup.");
                return new TerraformStateBlobCleanupResult(
                    TerraformStateBlobCleanupOutcome.Failed,
                    "Unable to acquire Azure Storage access token.");
            }

            var escapedKey = Uri.EscapeDataString(key).Replace("%2F", "/", StringComparison.OrdinalIgnoreCase);
            var blobUri = $"https://{storageAccount}.blob.core.windows.net/{Uri.EscapeDataString(containerName)}/{escapedKey}";

            return await InspectLeaseAndDeleteBlobAsync(
                storageAccount,
                containerName,
                key,
                blobUri,
                accessToken,
                boundedToken).ConfigureAwait(false);
        }

        private async Task<TerraformStateBlobCleanupResult> InspectLeaseAndDeleteBlobAsync(
            string storageAccount,
            string containerName,
            string key,
            string blobUri,
            string accessToken,
            CancellationToken cancellationToken)
        {
            var attempt = 0;
            while (true)
            {
                attempt++;
                AttemptOutcome outcome;
                Exception? transientException = null;
                try
                {
                    outcome = await InspectLeaseAndDeleteBlobOnceAsync(
                        storageAccount,
                        containerName,
                        key,
                        blobUri,
                        accessToken,
                        cancellationToken).ConfigureAwait(false);
                }
                catch (HttpRequestException ex)
                {
                    transientException = ex;
                    outcome = AttemptOutcome.TransientFailure;
                }

                if (outcome == AttemptOutcome.Deleted)
                {
                    return new TerraformStateBlobCleanupResult(TerraformStateBlobCleanupOutcome.Deleted);
                }

                if (outcome == AttemptOutcome.NotFound)
                {
                    return new TerraformStateBlobCleanupResult(TerraformStateBlobCleanupOutcome.NotFound);
                }

                if (outcome == AttemptOutcome.PermanentFailure || attempt >= MaxDeleteAttempts)
                {
                    if (transientException is not null)
                    {
                        _logger.LogWarning(
                            transientException,
                            "Azure Blob Storage cleanup for {StorageAccount}/{ContainerName}/{StateKey} failed after {Attempts} attempt(s).",
                            storageAccount,
                            containerName,
                            key,
                            attempt);
                    }

                    return new TerraformStateBlobCleanupResult(
                        TerraformStateBlobCleanupOutcome.Failed,
                        transientException?.Message ?? "Blob cleanup failed.");
                }

                var delay = TimeSpan.FromMilliseconds(RetryBaseDelay.TotalMilliseconds * attempt);
                _logger.LogWarning(
                    transientException,
                    "Transient failure during Terraform state blob cleanup for {StorageAccount}/{ContainerName}/{StateKey} on attempt {Attempt}/{MaxAttempts}; retrying after {DelayMs}ms.",
                    storageAccount,
                    containerName,
                    key,
                    attempt,
                    MaxDeleteAttempts,
                    (int)delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
        }

        private async Task<AttemptOutcome> InspectLeaseAndDeleteBlobOnceAsync(
            string storageAccount,
            string containerName,
            string key,
            string blobUri,
            string accessToken,
            CancellationToken cancellationToken)
        {
            using var getRequest = new HttpRequestMessage(HttpMethod.Get, blobUri);
            getRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            getRequest.Headers.TryAddWithoutValidation("x-ms-version", "2021-12-02");

            using var getResponse = await _httpClient.SendAsync(getRequest, cancellationToken).ConfigureAwait(false);
            if (getResponse.StatusCode == HttpStatusCode.NotFound)
            {
                return AttemptOutcome.NotFound;
            }

            if (!getResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Azure Blob Storage GET for {StorageAccount}/{ContainerName}/{StateKey} returned HTTP {StatusCode}.",
                    storageAccount,
                    containerName,
                    key,
                    (int)getResponse.StatusCode);
                return IsTransientStatusCode(getResponse.StatusCode)
                    ? AttemptOutcome.TransientFailure
                    : AttemptOutcome.PermanentFailure;
            }

            var stateContent = await getResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (HasRemainingResourcesInState(stateContent))
            {
                _logger.LogWarning(
                    "Refusing to delete Terraform state blob {StorageAccount}/{ContainerName}/{StateKey} because state is invalid or still contains active resources.",
                    storageAccount,
                    containerName,
                    key);
                return AttemptOutcome.PermanentFailure;
            }

            var etag = getResponse.Headers.ETag?.Tag;
            if (string.IsNullOrWhiteSpace(etag))
            {
                _logger.LogWarning(
                    "Refusing to delete Terraform state blob {StorageAccount}/{ContainerName}/{StateKey} because GET response did not include an ETag.",
                    storageAccount,
                    containerName,
                    key);
                return AttemptOutcome.PermanentFailure;
            }

            using var leaseRequest = new HttpRequestMessage(HttpMethod.Put, $"{blobUri}?comp=lease");
            leaseRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
            leaseRequest.Headers.TryAddWithoutValidation("x-ms-version", "2021-12-02");
            leaseRequest.Headers.TryAddWithoutValidation("x-ms-lease-action", "acquire");
            leaseRequest.Headers.TryAddWithoutValidation("x-ms-lease-duration", "15");
            leaseRequest.Headers.TryAddWithoutValidation("If-Match", etag);

            using var leaseResponse = await _httpClient.SendAsync(leaseRequest, cancellationToken).ConfigureAwait(false);
            if (!leaseResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Unable to acquire lease on Terraform state blob {StorageAccount}/{ContainerName}/{StateKey} before deletion (HTTP {StatusCode}).",
                    storageAccount,
                    containerName,
                    key,
                    (int)leaseResponse.StatusCode);
                return IsTransientStatusCode(leaseResponse.StatusCode)
                    ? AttemptOutcome.TransientFailure
                    : AttemptOutcome.PermanentFailure;
            }

            string? leaseId = leaseResponse.Headers.TryGetValues("x-ms-lease-id", out var leaseValues)
                ? leaseValues.FirstOrDefault()
                : null;
            if (string.IsNullOrWhiteSpace(leaseId))
            {
                _logger.LogWarning(
                    "Refusing to delete Terraform state blob {StorageAccount}/{ContainerName}/{StateKey} because lease acquisition did not return x-ms-lease-id.",
                    storageAccount,
                    containerName,
                    key);
                return AttemptOutcome.PermanentFailure;
            }

            var deleted = false;
            try
            {
                using var deleteRequest = new HttpRequestMessage(HttpMethod.Delete, blobUri);
                deleteRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                deleteRequest.Headers.TryAddWithoutValidation("x-ms-version", "2021-12-02");
                deleteRequest.Headers.TryAddWithoutValidation("x-ms-delete-snapshots", "include");
                deleteRequest.Headers.TryAddWithoutValidation("If-Match", etag);
                deleteRequest.Headers.TryAddWithoutValidation("x-ms-lease-id", leaseId);

                using var deleteResponse = await _httpClient.SendAsync(deleteRequest, cancellationToken).ConfigureAwait(false);
                if (deleteResponse.StatusCode is HttpStatusCode.OK
                    or HttpStatusCode.Accepted
                    or HttpStatusCode.NoContent)
                {
                    deleted = true;
                    return AttemptOutcome.Deleted;
                }

                if (deleteResponse.StatusCode == HttpStatusCode.NotFound)
                {
                    deleted = true;
                    return AttemptOutcome.NotFound;
                }

                _logger.LogWarning(
                    "Azure Blob Storage DELETE for {StorageAccount}/{ContainerName}/{StateKey} returned HTTP {StatusCode}.",
                    storageAccount,
                    containerName,
                    key,
                    (int)deleteResponse.StatusCode);
                return IsTransientStatusCode(deleteResponse.StatusCode)
                    ? AttemptOutcome.TransientFailure
                    : AttemptOutcome.PermanentFailure;
            }
            finally
            {
                if (!deleted)
                {
                    await ReleaseLeaseBestEffortAsync(storageAccount, containerName, key, blobUri, accessToken, leaseId).ConfigureAwait(false);
                }
            }
        }

        private async Task ReleaseLeaseBestEffortAsync(
            string storageAccount,
            string containerName,
            string key,
            string blobUri,
            string accessToken,
            string leaseId)
        {
            try
            {
                using var releaseCts = new CancellationTokenSource(LeaseReleaseTimeout);
                using var releaseRequest = new HttpRequestMessage(HttpMethod.Put, $"{blobUri}?comp=lease");
                releaseRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
                releaseRequest.Headers.TryAddWithoutValidation("x-ms-version", "2021-12-02");
                releaseRequest.Headers.TryAddWithoutValidation("x-ms-lease-action", "release");
                releaseRequest.Headers.TryAddWithoutValidation("x-ms-lease-id", leaseId);
                using var _ = await _httpClient.SendAsync(releaseRequest, releaseCts.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(
                    ex,
                    "Failed to release lease {LeaseId} on Terraform state blob {StorageAccount}/{ContainerName}/{StateKey}.",
                    leaseId,
                    storageAccount,
                    containerName,
                    key);
            }
        }

        private static bool IsTransientStatusCode(HttpStatusCode statusCode) =>
            statusCode == HttpStatusCode.RequestTimeout
            || statusCode == (HttpStatusCode)429
            || (int)statusCode >= 500;

        public static bool HasRemainingResourcesInState(string? stateContent)
        {
            if (string.IsNullOrWhiteSpace(stateContent))
            {
                return true;
            }

            try
            {
                using var doc = JsonDocument.Parse(stateContent);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                {
                    return true;
                }

                if (!doc.RootElement.TryGetProperty("version", out var version)
                    || version.ValueKind != JsonValueKind.Number
                    || !version.TryGetInt32(out var stateVersion)
                    || stateVersion < 1
                    || stateVersion > 4)
                {
                    return true;
                }

                if (!doc.RootElement.TryGetProperty("resources", out var resources)
                    || resources.ValueKind != JsonValueKind.Array)
                {
                    return true;
                }

                foreach (var resource in resources.EnumerateArray())
                {
                    if (resource.ValueKind != JsonValueKind.Object)
                    {
                        return true;
                    }

                    if (!resource.TryGetProperty("mode", out var mode)
                        || mode.ValueKind != JsonValueKind.String)
                    {
                        return true;
                    }

                    var modeValue = mode.GetString();
                    if (string.Equals(modeValue, "data", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (string.Equals(modeValue, "managed", StringComparison.OrdinalIgnoreCase)
                        && resource.TryGetProperty("instances", out var instances)
                        && instances.ValueKind == JsonValueKind.Array
                        && instances.GetArrayLength() == 0)
                    {
                        continue;
                    }

                    return true;
                }

                return false;
            }
            catch (JsonException)
            {
                return true;
            }
        }

        private async Task<string?> AcquireClientSecretAccessTokenAsync(
            string tenantId,
            string clientId,
            string clientSecret,
            CancellationToken cancellationToken)
        {
            var tokenEndpoint = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenantId.Trim())}/oauth2/v2.0/token";
            using var tokenRequestContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId.Trim(),
                ["client_secret"] = clientSecret,
                ["scope"] = "https://storage.azure.com/.default",
            });

            using var tokenResponse = await _httpClient.PostAsync(tokenEndpoint, tokenRequestContent, cancellationToken).ConfigureAwait(false);
            return await TryReadAccessTokenAsync(tokenResponse, cancellationToken).ConfigureAwait(false);
        }

        internal async Task<string?> AcquireAmbientAccessTokenAsync(
            CancellationToken cancellationToken)
        {
            var directToken = FirstNonEmptyEnv("ARM_ACCESS_TOKEN", "AZURE_STORAGE_AUTH_TOKEN");
            if (directToken is not null)
            {
                return directToken;
            }

            var tenantId = FirstNonEmptyEnv("ARM_TENANT_ID", "AZURE_TENANT_ID");
            var clientId = FirstNonEmptyEnv("ARM_CLIENT_ID", "AZURE_CLIENT_ID");
            var clientSecret = FirstNonEmptyEnv("ARM_CLIENT_SECRET", "AZURE_CLIENT_SECRET");

            if (tenantId is not null && clientId is not null && clientSecret is not null)
            {
                var spnToken = await AcquireClientSecretAccessTokenAsync(tenantId, clientId, clientSecret, cancellationToken).ConfigureAwait(false);
                if (spnToken is not null)
                {
                    return spnToken;
                }
            }

            var directOidcAssertion = FirstNonEmptyEnv("ARM_OIDC_TOKEN", "AZURE_FEDERATED_TOKEN");
            var federatedTokenFile = FirstNonEmptyEnv("AZURE_FEDERATED_TOKEN_FILE", "ARM_OIDC_TOKEN_FILE_PATH");
            if (tenantId is not null && clientId is not null && (directOidcAssertion is not null || federatedTokenFile is not null))
            {
                var oidcToken = await TryAcquireOidcAccessTokenAsync(
                    tenantId,
                    clientId,
                    directOidcAssertion,
                    federatedTokenFile,
                    cancellationToken).ConfigureAwait(false);
                if (oidcToken is not null)
                {
                    return oidcToken;
                }
            }

            var identityEndpoint = FirstNonEmptyEnv("IDENTITY_ENDPOINT", "MSI_ENDPOINT");
            var identityHeader = FirstNonEmptyEnv("IDENTITY_HEADER", "MSI_SECRET");
            if (identityEndpoint is not null && identityHeader is not null)
            {
                var separator = identityEndpoint.Contains('?', StringComparison.Ordinal) ? "&" : "?";
                var requestUri = $"{identityEndpoint}{separator}resource=https://storage.azure.com/&api-version=2019-08-01";

                using var miRequest = new HttpRequestMessage(HttpMethod.Get, requestUri);
                miRequest.Headers.TryAddWithoutValidation("X-IDENTITY-HEADER", identityHeader);

                using var miResponse = await _httpClient.SendAsync(miRequest, cancellationToken).ConfigureAwait(false);
                var miToken = await TryReadAccessTokenAsync(miResponse, cancellationToken).ConfigureAwait(false);
                if (miToken is not null)
                {
                    return miToken;
                }
            }

            var imdsUri = "http://169.254.169.254/metadata/identity/oauth2/token?api-version=2018-02-01&resource=https%3A%2F%2Fstorage.azure.com%2F";
            if (clientId is not null)
            {
                imdsUri += $"&client_id={Uri.EscapeDataString(clientId)}";
            }

            try
            {
                using var imdsCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                imdsCts.CancelAfter(ImdsTimeout);
                using var imdsRequest = new HttpRequestMessage(HttpMethod.Get, imdsUri);
                imdsRequest.Headers.TryAddWithoutValidation("Metadata", "true");

                using var imdsResponse = await _httpClient.SendAsync(imdsRequest, imdsCts.Token).ConfigureAwait(false);
                var imdsToken = await TryReadAccessTokenAsync(imdsResponse, imdsCts.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(imdsToken))
                {
                    return imdsToken;
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogInformation(ex, "IMDS token probe did not succeed.");
            }

            if (_cliTokenProvider is not null)
            {
                var providedToken = await _cliTokenProvider(cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(providedToken))
                {
                    return providedToken;
                }
            }

            var cliExe = DefaultAzCliExecutableResolver();
            return await TryAcquireCliTokenFromProcessAsync(
                cliExe,
                new[] { "account", "get-access-token", "--resource", "https://storage.azure.com/", "--query", "accessToken", "-o", "tsv" },
                cancellationToken,
                _logger).ConfigureAwait(false);
        }

        private async Task<string?> TryAcquireOidcAccessTokenAsync(
            string tenantId,
            string clientId,
            string? directOidcAssertion,
            string? federatedTokenFile,
            CancellationToken cancellationToken)
        {
            string? assertion = directOidcAssertion;
            if (assertion is null)
            {
                var fullTokenPath = Path.GetFullPath(federatedTokenFile!);
                var tokenDir = Path.GetDirectoryName(fullTokenPath);
                var tokenFileName = Path.GetFileName(fullTokenPath);
                var tokenFile = !string.IsNullOrEmpty(tokenDir) && !string.IsNullOrEmpty(tokenFileName) && Directory.Exists(tokenDir)
                    ? new DirectoryInfo(tokenDir).EnumerateFiles(tokenFileName).FirstOrDefault()
                    : null;
                if (tokenFile is null)
                {
                    _logger.LogWarning(
                        "Azure Workload Identity federated token file {TokenFile} was not found for state blob cleanup.",
                        federatedTokenFile);
                    return null;
                }

                using var reader = tokenFile.OpenText();
                assertion = (await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false)).Trim();
                if (string.IsNullOrWhiteSpace(assertion))
                {
                    _logger.LogWarning(
                        "Azure Workload Identity federated token file {TokenFile} is empty.",
                        federatedTokenFile);
                    return null;
                }
            }

            var tokenEndpoint = $"https://login.microsoftonline.com/{Uri.EscapeDataString(tenantId)}/oauth2/v2.0/token";
            using var tokenRequestContent = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = clientId,
                ["client_assertion_type"] = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer",
                ["client_assertion"] = assertion,
                ["scope"] = "https://storage.azure.com/.default",
            });

            using var tokenResponse = await _httpClient.PostAsync(tokenEndpoint, tokenRequestContent, cancellationToken).ConfigureAwait(false);
            return await TryReadAccessTokenAsync(tokenResponse, cancellationToken).ConfigureAwait(false);
        }

        internal static async Task<string?> TryAcquireCliTokenFromProcessAsync(
            string fileName,
            IReadOnlyList<string> arguments,
            CancellationToken cancellationToken,
            ILogger? logger = null)
        {
            string resolvedFileName;
            bool useCmdWrapper;
            if (string.Equals(fileName, "az", StringComparison.OrdinalIgnoreCase))
            {
                resolvedFileName = "az";
                useCmdWrapper = false;
            }
            else if (string.Equals(fileName, "az.cmd", StringComparison.OrdinalIgnoreCase))
            {
                resolvedFileName = "az.cmd";
                useCmdWrapper = true;
            }
            else
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();

            using var process = new Process();
            try
            {
                using var psiCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                psiCts.CancelAfter(CliTimeout);
                ConfigureCliProcessStartInfo(process.StartInfo, resolvedFileName, useCmdWrapper, arguments);
                if (!process.Start())
                {
                    return null;
                }

                var stdoutTask = process.StandardOutput.ReadToEndAsync(psiCts.Token);
                var stderrTask = process.StandardError.ReadToEndAsync(psiCts.Token);
                await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
                await process.WaitForExitAsync(psiCts.Token).ConfigureAwait(false);
                if (process.ExitCode != 0)
                {
                    logger?.LogWarning(
                        "Azure CLI token acquisition via {Executable} exited with code {ExitCode}: {StdErr}.",
                        resolvedFileName,
                        process.ExitCode,
                        stderrTask.Result.Trim());
                    return null;
                }

                var trimmed = stdoutTask.Result.Trim();
                return string.IsNullOrWhiteSpace(trimmed) ? null : trimmed;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryKillProcess(process);
                throw;
            }
            catch (Exception ex)
            {
                TryKillProcess(process);
                logger?.LogWarning(
                    ex,
                    "Failed to acquire Azure CLI access token using {Executable}.",
                    resolvedFileName);
                return null;
            }
        }

        internal static void ConfigureCliProcessStartInfo(
            ProcessStartInfo startInfo,
            string resolvedFileName,
            bool useCmdWrapper,
            IReadOnlyList<string> arguments)
        {
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.UseShellExecute = false;
            startInfo.CreateNoWindow = true;

            if (useCmdWrapper)
            {
                startInfo.FileName = "cmd.exe";
                startInfo.ArgumentList.Add("/d");
                startInfo.ArgumentList.Add("/s");
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add("az");
            }
            else
            {
                startInfo.FileName = resolvedFileName;
            }

            foreach (var argument in arguments)
            {
                if (useCmdWrapper && argument.IndexOfAny(UnsafeCmdMetacharacters) >= 0)
                {
                    throw new ArgumentException("Azure CLI argument contains disallowed shell metacharacters.", nameof(arguments));
                }

                startInfo.ArgumentList.Add(argument);
            }
        }

        private static void TryKillProcess(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                }
            }
            catch (InvalidOperationException)
            {
                // Process never started.
            }
        }

        private string? FirstNonEmptyEnv(string primaryName, string fallbackName)
        {
            var primary = _environmentVariableGetter(primaryName);
            if (!string.IsNullOrWhiteSpace(primary))
            {
                return primary.Trim();
            }

            var fallback = _environmentVariableGetter(fallbackName);
            return !string.IsNullOrWhiteSpace(fallback) ? fallback.Trim() : null;
        }

        private async Task<string?> TryReadAccessTokenAsync(
            HttpResponseMessage tokenResponse,
            CancellationToken cancellationToken)
        {
            if (!tokenResponse.IsSuccessStatusCode)
            {
                _logger.LogWarning(
                    "Failed to acquire Azure Storage OAuth token for state blob cleanup (HTTP {StatusCode}).",
                    (int)tokenResponse.StatusCode);
                return null;
            }

            var tokenPayload = await tokenResponse.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            string? accessToken = null;
            using (var tokenJson = JsonDocument.Parse(tokenPayload))
            {
                if (tokenJson.RootElement.TryGetProperty("access_token", out var tokenElement))
                {
                    accessToken = tokenElement.GetString();
                }
            }

            if (string.IsNullOrWhiteSpace(accessToken))
            {
                _logger.LogWarning(
                    "Failed to acquire Azure Storage OAuth token for state blob cleanup: response did not contain an access_token.");
                return null;
            }

            return accessToken;
        }
    }
}
