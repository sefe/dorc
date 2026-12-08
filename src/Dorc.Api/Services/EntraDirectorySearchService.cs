using Dorc.ApiModel;
using Dorc.Core.Interfaces;

namespace Dorc.Api.Services
{
    // Graph-backed implementation of the search surface DirectorySearchController exposes.
    // Replaces ActiveDirectorySearchService (which depended on System.DirectoryServices).
    public class EntraDirectorySearchService : IDirectorySearchService
    {
        private readonly IActiveDirectorySearcher _searcher;

        public EntraDirectorySearchService(IActiveDirectorySearcher searcher)
        {
            _searcher = searcher;
        }

        public IList<UserSearchResult> FindUsers(string searchCriteria, string domainName)
        {
            // Only return verified on-prem identities with an explicit sAMAccountName.
            // Cloud-only users/guests have no Windows logon; synthesizing DOMAIN\<upn-local>
            // would persist an invented LoginId/LanId that names a nonexistent or different account.
            return _searcher.Search(searchCriteria)
                .Where(e => !e.IsGroup && !IsServicePrincipal(e) && !string.IsNullOrWhiteSpace(e.SamAccountName))
                .Select(e => new UserSearchResult
                {
                    DisplayName = e.DisplayName,
                    FullLogonName = $@"{domainName}\{e.SamAccountName}"
                })
                .ToList();
        }

        public IList<GroupSearchResult> FindGroups(string searchCriteria, string domainName)
        {
            // Only return verified on-prem groups with an explicit sAMAccountName;
            // cloud-only groups carry only a mail alias / display name, not a Windows SAM name.
            return _searcher.Search(searchCriteria)
                .Where(e => e.IsGroup && !string.IsNullOrWhiteSpace(e.SamAccountName))
                .Select(e => new GroupSearchResult
                {
                    DisplayName = e.DisplayName,
                    FullLogonName = $@"{domainName}\{e.SamAccountName}"
                })
                .ToList();
        }

        public bool IsUserInGroup(string groupName, string account, string domainName)
        {
            var groupId = _searcher.GetGroupSidIfUserIsMemberRecursive(account, groupName, domainName);
            return !string.IsNullOrEmpty(groupId);
        }

        // The underlying searcher also surfaces service principals (for the ACL picker,
        // where machine clients are legitimate grantees). They have no meaningful
        // DOMAIN\logonName, so keep them out of this controller's people picker. A GUID
        // Username is the service-principal signature: users carry a UPN there.
        private static bool IsServicePrincipal(UserElementApiModel e)
        {
            return Guid.TryParse(e.Username, out _);
        }
    }
}
