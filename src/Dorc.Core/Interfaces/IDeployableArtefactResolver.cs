using Dorc.ApiModel;
using Dorc.Core.Models;

namespace Dorc.Core.Interfaces
{
    public interface IDeployableArtefactResolver
    {
        IEnumerable<DeployableComponent> GetComponents(int? projectId, int? parentId);
        IEnumerable<DeployableArtefact> GetBuildDefinitions(ProjectApiModel project);
        Task<IEnumerable<DeployableArtefact>> GetBuildsAsync(int? projectId, string environment, string buildDefinitionName, CancellationToken cancellationToken = default);
        IEnumerable<DeployableComponent> GetComponents(int? projectId);
        Task<IReadOnlyList<string>> GetBundleComponentsAsync(int projectId, string? buildDefinitionName, string buildUrl);
    }
}