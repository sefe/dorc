using System.Net;
using Microsoft.VisualStudio.Services.Common;
using Microsoft.VisualStudio.Services.OAuth;
using Microsoft.VisualStudio.Services.WebApi;

namespace Dorc.AzureDevOps.Client
{
    /// <summary>
    /// Creates <see cref="VssConnection"/> instances for Azure DevOps Services
    /// (Entra ID bearer token) or on-premises Azure DevOps Server (default Windows credentials).
    /// </summary>
    public static class AzureDevOpsConnectionFactory
    {
        public static VssConnection CreateConnection(string collectionUrl, string? bearerToken)
        {
            if (string.IsNullOrWhiteSpace(collectionUrl))
            {
                throw new ArgumentException("Azure DevOps collection URL must be specified.", nameof(collectionUrl));
            }

            if (!Uri.TryCreate(collectionUrl, UriKind.Absolute, out var collectionUri))
            {
                throw new ArgumentException($"Invalid Azure DevOps collection URL: '{collectionUrl}'.", nameof(collectionUrl));
            }

            VssCredentials credentials = !string.IsNullOrEmpty(bearerToken)
                ? new VssOAuthAccessTokenCredential(bearerToken)
                : new VssCredentials(new WindowsCredential(CredentialCache.DefaultCredentials));

            return new VssConnection(collectionUri, credentials);
        }
    }
}
