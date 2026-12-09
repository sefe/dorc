using Dorc.ApiModel;

namespace Dorc.Core.Interfaces
{
    /// <summary>
    /// Resolves Entra directory principals by object ID independently of whether
    /// <see cref="IActiveDirectorySearcher"/> is configured for on-premises AD or Graph.
    /// </summary>
    public interface IEntraUserResolver
    {
        UserElementApiModel GetUserDataById(string id);
    }
}
