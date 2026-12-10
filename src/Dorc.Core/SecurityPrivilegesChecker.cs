using System.Security.Claims;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Repositories;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Core
{
    public class SecurityPrivilegesChecker : ISecurityPrivilegesChecker
    {
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly ISecurityObjectFilter _securityObjectFilter;
        private readonly IRolePrivilegesChecker _rolePrivilegesChecker;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;

        public SecurityPrivilegesChecker(IProjectsPersistentSource projectsPersistentSource,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            ISecurityObjectFilter securityObjectFilter,
            IRolePrivilegesChecker rolePrivilegesChecker,
            IClaimsPrincipalReader claimsPrincipalReader
            )
        {
            _rolePrivilegesChecker = rolePrivilegesChecker;
            _securityObjectFilter = securityObjectFilter;
            _environmentsPersistentSource = environmentsPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _claimsPrincipalReader = claimsPrincipalReader;
        }

        public bool CanModifyProperty(ClaimsPrincipal user)
        {
            return _rolePrivilegesChecker.IsAdmin(user) || _rolePrivilegesChecker.IsPowerUser(user);
        }

        public bool CanModifyPropertyValue(ClaimsPrincipal user, string environmentName)
        {
            return string.IsNullOrEmpty(environmentName)
                ? CanModifyProperty(user)
                : CanModifyEnvironment(user, environmentName);
        }

        public bool IsEnvironmentOwnerOrAdmin(ClaimsPrincipal user, string environmentName)
        {
            return _rolePrivilegesChecker.IsAdmin(user) || _environmentsPersistentSource.IsEnvironmentOwner(environmentName, user);
        }

        public bool IsProjectOwnerOrAdmin(ClaimsPrincipal user, string projectName)
        {
            var project = _projectsPersistentSource.GetSecurityObject(projectName);
            return project == null
                ? _rolePrivilegesChecker.IsAdmin(user)
                : _rolePrivilegesChecker.IsAdmin(user) || _securityObjectFilter.HasPrivilege(project, user, AccessLevel.Owner);
        }

        public bool CanReadSecrets(ClaimsPrincipal user, string environmentName)
        {
            var env = _environmentsPersistentSource.GetSecurityObject(environmentName);
            // Only explicit "Read Secrets" permission grants access - no bypass for admins or owners
            return env != null && _securityObjectFilter.HasPrivilegeStrict(env, user, AccessLevel.ReadSecrets);
        }

        public bool CanModifyProject(ClaimsPrincipal user, string projectName)
        {
            if (string.IsNullOrEmpty(projectName))
                return CanModifyProperty(user);

            var project = _projectsPersistentSource.GetSecurityObject(projectName);
            if (project == null) throw new ApplicationException($"Unable to locate an project called {projectName}");
            return _rolePrivilegesChecker.IsAdmin(user) ||
                   _securityObjectFilter.HasPrivilege(project, user, AccessLevel.Write | AccessLevel.Owner);
        }

        public bool CanModifyProject(ClaimsPrincipal user, int projectId)
        {
            var project = _projectsPersistentSource.GetSecurityObject(projectId);
            if (project == null) throw new ApplicationException($"Unable to locate an project with ID {projectId}");
            return _rolePrivilegesChecker.IsAdmin(user) ||
                   _securityObjectFilter.HasPrivilege(project, user, AccessLevel.Write | AccessLevel.Owner);
        }

        public bool CanModifyEnvironment(ClaimsPrincipal user, string envName)
        {
            var env = _environmentsPersistentSource.GetSecurityObject(envName);
            if (env == null)
            {
                return _rolePrivilegesChecker.IsAdmin(user);
            }

            if (_rolePrivilegesChecker.IsAdmin(user))
                return true;

            var isEnvironmentOwner = _environmentsPersistentSource.IsEnvironmentOwner(envName, user);
            var canModify = _securityObjectFilter.HasPrivilege(env, user, AccessLevel.Write | AccessLevel.Owner);
            return canModify || isEnvironmentOwner;
        }
    }
}
