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
            GetPrincipalIdentifierByItemId(_onePasswordClient, _vaultId, itemId, entryLabel, cancellationToken);

        public string GetPrincipalIdentifierByItemId(
            DeploymentTier tier,
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken = default)
        {
            var (client, vaultId) = GetTierConnection(tier);
            return GetPrincipalIdentifierByItemId(client, vaultId, itemId, entryLabel, cancellationToken);
        }

        private string GetPrincipalIdentifierByItemId(
            OnePasswordClient? client,
            string? vaultId,
            string itemId,
            string entryLabel,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (client == null || string.IsNullOrWhiteSpace(vaultId) || string.IsNullOrWhiteSpace(itemId))
            {
                return string.Empty;
            }

            try
            {
                bool allowFallbackField = !SharesVaultEntryWithTierVerification(itemId);
                return client
                    .GetPrincipalIdentifierAsync(
                        vaultId,
                        itemId.Trim(),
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

        private bool SharesVaultEntryWithTierVerification(string itemId)
        {
            string trimmed = itemId.Trim();
            string? prodSecondaryItem = _config.GetDeploymentCredentialItemId(DeploymentTier.Production, true);
            string? nonProdSecondaryItem = _config.GetDeploymentCredentialItemId(DeploymentTier.NonProduction, true);

            return (!string.IsNullOrWhiteSpace(prodSecondaryItem)
                    && string.Equals(trimmed, prodSecondaryItem.Trim(), StringComparison.OrdinalIgnoreCase))
                || (!string.IsNullOrWhiteSpace(nonProdSecondaryItem)
                    && string.Equals(trimmed, nonProdSecondaryItem.Trim(), StringComparison.OrdinalIgnoreCase));
        }
    }
} 