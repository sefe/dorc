using Dorc.Core.Configuration;
using Dorc.Core.Security;
using Microsoft.Extensions.Logging;
using System.IO;
using System.Net.Http;
using System.Security;
using System.Text.Json;
using Dorc.Core.Secrets.OnePassword;

namespace Dorc.Core.Secrets
{
    /// <summary>
    /// Reads secrets from 1Password.
    ///
    /// Relocated out of the API assembly, where it could not be reached by the Monitor at all,
    /// and out of a `Services` namespace, which the repository's naming standard names as a
    /// dumping ground to avoid. Credential resolution needs it in both processes, so leaving it
    /// where it was would have meant a second copy.
    /// </summary>
    public class OnePasswordSecretsReader : IConfigurationSecretsReader
    {
        private readonly ILogger _log;
        private readonly IConfigurationSettings _config;
        private readonly OnePasswordClient? _onePasswordClient;
        private readonly string? _vaultId;
        private readonly OnePasswordClient? _prodClient;
        private readonly string? _prodVaultId;
        private readonly OnePasswordClient? _nonProdClient;
        private readonly string? _nonProdVaultId;

        public OnePasswordSecretsReader(IConfigurationSettings config, ILogger<OnePasswordSecretsReader> logger)
        {
            _log = logger;
            _config = config;
            _vaultId = config.GetOnePasswordVaultId();
            var baseUrl = config.GetOnePasswordBaseUrl();
            var apiKey = config.GetOnePasswordApiKey();
            _onePasswordClient = TryCreateClient(baseUrl, apiKey);

            (_prodClient, _prodVaultId) = ResolveTierConnection(baseUrl, apiKey, DeploymentTier.Production);
            (_nonProdClient, _nonProdVaultId) = ResolveTierConnection(baseUrl, apiKey, DeploymentTier.NonProduction);
        }

        internal OnePasswordSecretsReader(
            IConfigurationSettings config,
            OnePasswordClient? onePasswordClient,
            ILogger<OnePasswordSecretsReader> logger)
        {
            _log = logger;
            _config = config;
            _vaultId = config.GetOnePasswordVaultId();
            _onePasswordClient = onePasswordClient;
            _prodClient = onePasswordClient;
            var prodVaultId = config.GetOnePasswordVaultId(DeploymentTier.Production);
            _prodVaultId = !string.IsNullOrWhiteSpace(prodVaultId) ? prodVaultId : _vaultId;
            _nonProdClient = onePasswordClient;
            var nonProdVaultId = config.GetOnePasswordVaultId(DeploymentTier.NonProduction);
            _nonProdVaultId = !string.IsNullOrWhiteSpace(nonProdVaultId) ? nonProdVaultId : _vaultId;
        }

        private (OnePasswordClient? Client, string? VaultId) ResolveTierConnection(
            string? baseUrl,
            string? defaultApiKey,
            DeploymentTier tier)
        {
            var tierVaultId = _config.GetOnePasswordVaultId(tier);
            if (string.IsNullOrWhiteSpace(tierVaultId))
            {
                tierVaultId = _vaultId;
            }

            var tierApiKey = _config.GetOnePasswordApiKey(tier);
            if (string.IsNullOrWhiteSpace(tierApiKey))
            {
                tierApiKey = defaultApiKey;
            }

            var client = string.Equals(tierApiKey, defaultApiKey, StringComparison.Ordinal)
                ? _onePasswordClient
                : TryCreateClient(baseUrl, tierApiKey);
            return (client, tierVaultId);
        }

        private OnePasswordClient? TryCreateClient(string? baseUrl, string? apiKey)
        {
            if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(apiKey))
            {
                return null;
            }

            try
            {
                return new OnePasswordClient(baseUrl, apiKey);
            }
            catch (ArgumentException ex)
            {
                LogClientInitializationFailure(ex);
            }
            catch (FormatException ex)
            {
                LogClientInitializationFailure(ex);
            }
            catch (InvalidOperationException ex)
            {
                LogClientInitializationFailure(ex);
            }

            return null;
        }

        private (OnePasswordClient? Client, string? VaultId) GetTierConnection(DeploymentTier tier) =>
            tier == DeploymentTier.Production
                ? (_prodClient, _prodVaultId)
                : (_nonProdClient, _nonProdVaultId);

        public string GetIdentityServerApiSecret()
        {
            var itemId = _config.GetOnePasswordIdentityServerApiSecretItemId();
            return GetSecretByItemId(itemId ?? string.Empty, "IdentityServer API entry");
        }

        public string GetDorcApiSecret()
        {
            var itemId = _config.GetOnePasswordItemId();
            return GetSecretByItemId(itemId ?? string.Empty, "DORC API entry");
        }

        public SecureString GetSecureSecret(string itemId, string entryLabel) =>
            GetSecureSecret(itemId, entryLabel, CancellationToken.None);

        public SecureString GetSecureSecret(
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken) =>
            GetSecureSecret(_onePasswordClient, _vaultId, itemId, entryLabel, cancellationToken);

        public SecureString GetSecureSecret(
            DeploymentTier tier,
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken = default)
        {
            var (client, vaultId) = GetTierConnection(tier);
            return GetSecureSecret(client, vaultId, itemId, entryLabel, cancellationToken);
        }

        private SecureString GetSecureSecret(
            OnePasswordClient? client,
            string? vaultId,
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (client == null || string.IsNullOrWhiteSpace(vaultId) || string.IsNullOrWhiteSpace(itemId))
            {
                return DeploymentCredential.ToSecureString(string.Empty);
            }

            try
            {
                return client
                    .GetSecureSecretAsync(vaultId, itemId.Trim(), cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (OperationCanceledException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (IOException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (JsonException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (InvalidOperationException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (ArgumentException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (FormatException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (SecurityException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }

            return DeploymentCredential.ToSecureString(string.Empty);
        }

        public string GetPrincipalIdentifierByItemId(string itemId, string entryLabel) =>
            GetPrincipalIdentifierByItemId(itemId, entryLabel, CancellationToken.None);

        public string GetPrincipalIdentifierByItemId(
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken) =>
            GetPrincipalIdentifierByItemId(
                _onePasswordClient,
                _vaultId,
                itemId,
                entryLabel,
                allowLegacyCredentialFallback: true,
                cancellationToken: cancellationToken);

        public string GetPrincipalIdentifierByItemId(
            string itemId,
            string entryLabel,
            bool allowLegacyCredentialFallback,
            CancellationToken cancellationToken = default) =>
            GetPrincipalIdentifierByItemId(
                _onePasswordClient,
                _vaultId,
                itemId,
                entryLabel,
                allowLegacyCredentialFallback,
                cancellationToken);

        public string GetPrincipalIdentifierByItemId(
            DeploymentTier tier,
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken = default)
        {
            var (client, vaultId) = GetTierConnection(tier);
            return GetPrincipalIdentifierByItemId(
                client,
                vaultId,
                itemId,
                entryLabel,
                allowLegacyCredentialFallback: true,
                cancellationToken: cancellationToken);
        }

        private string GetPrincipalIdentifierByItemId(
            OnePasswordClient? client,
            string? vaultId,
            string itemId,
            string entryLabel,
            bool allowLegacyCredentialFallback,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (client == null || string.IsNullOrWhiteSpace(vaultId) || string.IsNullOrWhiteSpace(itemId))
            {
                return string.Empty;
            }

            try
            {
                string trimmedPrimary = itemId.Trim();
                string? resolvedPrimaryId = client
                    .ResolveItemIdAsync(vaultId, trimmedPrimary, cancellationToken)
                    .GetAwaiter()
                    .GetResult();
                if (string.IsNullOrWhiteSpace(resolvedPrimaryId))
                {
                    return string.Empty;
                }

                bool allowFallbackField = allowLegacyCredentialFallback
                    && !SharesVaultEntryWithTierVerification(
                        trimmedPrimary,
                        resolvedPrimaryId,
                        cancellationToken);

                return client
                    .GetPrincipalIdentifierAsync(
                        vaultId,
                        resolvedPrimaryId,
                        allowFallbackField: allowFallbackField,
                        cancellationToken: cancellationToken)
                    .GetAwaiter()
                    .GetResult();
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (HttpRequestException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (OperationCanceledException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (IOException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (JsonException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (InvalidOperationException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (ArgumentException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (FormatException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (SecurityException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }

            return string.Empty;
        }

        public string GetSecretByItemId(string itemId, string entryLabel)
        {
            if (_onePasswordClient == null || string.IsNullOrWhiteSpace(_vaultId) || string.IsNullOrWhiteSpace(itemId))
            {
                return string.Empty;
            }

            try
            {
                return _onePasswordClient.GetSecretValueAsync(_vaultId, itemId.Trim()).GetAwaiter().GetResult();
            }
            catch (HttpRequestException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (OperationCanceledException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (IOException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (JsonException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (InvalidOperationException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (ArgumentException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (FormatException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }
            catch (SecurityException ex)
            {
                LogRetrievalFailure(ex, entryLabel);
            }

            return string.Empty;
        }

        private void LogClientInitializationFailure(Exception ex)
        {
            _log.LogWarning(ex, "Failed to initialize OnePasswordClient.");
        }

        private void LogRetrievalFailure(Exception ex, string entryLabel)
        {
            string safeLabel = (entryLabel ?? string.Empty)
                .Replace("\r", string.Empty)
                .Replace("\n", string.Empty);
            _log.LogError(ex, "Failed to retrieve {EntryLabel} from 1Password.", safeLabel);
        }

        private bool SharesVaultEntryWithTierVerification(
            string configuredPrimary,
            string resolvedPrimaryId,
            CancellationToken cancellationToken)
        {
            return MatchesSecondaryVaultEntry(
                    configuredPrimary,
                    resolvedPrimaryId,
                    _config.GetDeploymentCredentialItemId(DeploymentTier.Production, true),
                    cancellationToken)
                || MatchesSecondaryVaultEntry(
                    configuredPrimary,
                    resolvedPrimaryId,
                    _config.GetDeploymentCredentialItemId(DeploymentTier.NonProduction, true),
                    cancellationToken);
        }

        private bool MatchesSecondaryVaultEntry(
            string configuredPrimary,
            string resolvedPrimaryId,
            string? configuredSecondary,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(configuredSecondary))
            {
                return false;
            }

            string trimmedSecondary = configuredSecondary.Trim();
            if (string.Equals(configuredPrimary, trimmedSecondary, StringComparison.OrdinalIgnoreCase)
                || string.Equals(resolvedPrimaryId, trimmedSecondary, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            if (OnePasswordClient.IsVaultItemUuid(trimmedSecondary) || _onePasswordClient == null || string.IsNullOrWhiteSpace(_vaultId))
            {
                return false;
            }

            try
            {
                string? resolvedSecondaryId = _onePasswordClient
                    .ResolveItemIdAsync(_vaultId, trimmedSecondary, cancellationToken)
                    .GetAwaiter()
                    .GetResult();
                return !string.IsNullOrWhiteSpace(resolvedSecondaryId)
                    && string.Equals(resolvedPrimaryId, resolvedSecondaryId.Trim(), StringComparison.OrdinalIgnoreCase);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Fail closed on secondary title-resolution errors so a shared API_CREDENTIAL item
                // without a username field can never fall back to exposing its credential as UserName.
                return true;
            }
        }
    }
} 