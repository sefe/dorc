using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;

namespace Dorc.Core.Terraform
{
    public enum TerraformStateBlobCleanupOutcome
    {
        Deleted,
        NotFound,
        NotConfigured,
        Failed,
    }

    public sealed record TerraformStateBlobCleanupResult(
        TerraformStateBlobCleanupOutcome Outcome,
        string? Reason = null)
    {
        public bool Succeeded => Outcome is TerraformStateBlobCleanupOutcome.Deleted
            or TerraformStateBlobCleanupOutcome.NotFound
            or TerraformStateBlobCleanupOutcome.NotConfigured;

        public bool BlobRemoved => Outcome is TerraformStateBlobCleanupOutcome.Deleted
            or TerraformStateBlobCleanupOutcome.NotFound;
    }

    public interface ITerraformStateBlobCleaner
    {
        Task<bool> DeleteStateBlobIfConfiguredAsync(
            ScriptGroup? scriptGroup,
            CancellationToken cancellationToken = default);

        Task<TerraformStateBlobCleanupResult> DeleteStateBlobAsync(
            string? storageAccount,
            string? containerName,
            string? key,
            IDictionary<string, VariableValue>? commonProperties = null,
            CancellationToken cancellationToken = default);
    }
}
