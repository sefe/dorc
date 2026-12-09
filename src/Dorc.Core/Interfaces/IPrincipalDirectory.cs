using Dorc.ApiModel;

namespace Dorc.Core.Interfaces
{
    public interface IPrincipalDirectory
    {
        /// <summary>
        /// Searches directory principals matching <paramref name="objectName"/> (users, groups, and service principals in Graph).
        /// </summary>
        List<DirectoryPrincipalApiModel> Search(string objectName);

        /// <summary>
        /// Resolves a user principal by login/display name or UPN (Graph implementation queries users only).
        /// </summary>
        DirectoryPrincipalApiModel FindByName(string name);

        /// <summary>
        /// Resolves a user or group principal by directory identifier (Graph implementation queries users and groups, not service principals).
        /// </summary>
        DirectoryPrincipalApiModel FindById(string id);

        List<string> GetIdentifiersForUser(string username);
        string? FindGroupIfMember(string userName, string groupName, string domainName);
    }
}