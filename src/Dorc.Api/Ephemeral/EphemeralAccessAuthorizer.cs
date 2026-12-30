using System.Security.Claims;
using Dorc.ApiModel;
using Dorc.Core.Interfaces;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Api.Ephemeral
{
    public interface IEphemeralAccessAuthorizer
    {
        bool IsAdmin(ClaimsPrincipal user);

        string GetUserFullDomainName(ClaimsPrincipal user);

        bool CanAccessProject(ClaimsPrincipal user, ProjectApiModel project);

        bool CanModifyProject(ClaimsPrincipal user, ProjectApiModel project);

        bool CanModifyEnvironment(ClaimsPrincipal user, string environmentName);

        EphemeralOutcome<bool>? ValidateBaseEnvironmentAccess(ClaimsPrincipal user, int? baseEnvironmentId);
    }

    public sealed class EphemeralAccessAuthorizer : IEphemeralAccessAuthorizer
    {
        private readonly ISecurityPrivilegesChecker _securityPrivilegesChecker;
        private readonly IEnvironmentsPersistentSource _environmentsPersistentSource;
        private readonly IProjectsPersistentSource _projectsPersistentSource;
        private readonly IRolePrivilegesChecker? _rolePrivilegesChecker;
        private readonly ISecurityObjectFilter? _securityObjectFilter;
        private readonly IClaimsPrincipalReader? _claimsPrincipalReader;

        public EphemeralAccessAuthorizer(
            ISecurityPrivilegesChecker securityPrivilegesChecker,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IRolePrivilegesChecker? rolePrivilegesChecker = null,
            ISecurityObjectFilter? securityObjectFilter = null,
            IClaimsPrincipalReader? claimsPrincipalReader = null)
        {
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _environmentsPersistentSource = environmentsPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _rolePrivilegesChecker = rolePrivilegesChecker;
            _securityObjectFilter = securityObjectFilter;
            _claimsPrincipalReader = claimsPrincipalReader;
        }

        public bool IsAdmin(ClaimsPrincipal user) =>
            _rolePrivilegesChecker is not null && _rolePrivilegesChecker.IsAdmin(user);

        public string GetUserFullDomainName(ClaimsPrincipal user) =>
            _claimsPrincipalReader is not null
                ? _claimsPrincipalReader.GetUserFullDomainName(user)
                : user.Identity?.Name ?? string.Empty;

        public bool CanAccessProject(ClaimsPrincipal user, ProjectApiModel project)
        {
            if (IsAdmin(user) || _securityPrivilegesChecker.CanModifyProject(user, project.ProjectName))
            {
                return true;
            }

            if (HasExplicitProjectAccessControl(user, project))
            {
                return true;
            }

            var writableEnvironments = _projectsPersistentSource.GetProjectEnvironments(
                project.ProjectName,
                user,
                includeRead: false);
            if (writableEnvironments?.Items?.Any() == true)
            {
                return true;
            }

            return HasReadSecretsOnAnyProjectEnvironment(user, project.ProjectId);
        }

        private bool HasExplicitProjectAccessControl(ClaimsPrincipal user, ProjectApiModel project)
        {
            if (_securityObjectFilter is null)
            {
                return false;
            }

            var securityProject = _projectsPersistentSource.GetSecurityObject(project.ProjectName);
            return securityProject is not null &&
                _securityObjectFilter.HasPrivilege(
                    securityProject,
                    user,
                    AccessLevel.ReadSecrets | AccessLevel.Write | AccessLevel.Owner);
        }

        private bool HasReadSecretsOnAnyProjectEnvironment(ClaimsPrincipal user, int projectId)
        {
            var mappedEnvironments = _projectsPersistentSource.GetProjectEnvironments(projectId, user);
            return mappedEnvironments is not null &&
                mappedEnvironments.Any(env =>
                    !string.IsNullOrWhiteSpace(env.EnvironmentName) &&
                    _securityPrivilegesChecker.CanReadSecrets(user, env.EnvironmentName));
        }

        public bool CanModifyProject(ClaimsPrincipal user, ProjectApiModel project) =>
            _securityPrivilegesChecker.CanModifyProject(user, project.ProjectName);

        public bool CanModifyEnvironment(ClaimsPrincipal user, string environmentName) =>
            _securityPrivilegesChecker.CanModifyEnvironment(user, environmentName);

        public EphemeralOutcome<bool>? ValidateBaseEnvironmentAccess(ClaimsPrincipal user, int? baseEnvironmentId)
        {
            if (!baseEnvironmentId.HasValue)
            {
                return null;
            }

            var baseEnvironment = _environmentsPersistentSource.GetEnvironment(baseEnvironmentId.Value, user)
                ?? _environmentsPersistentSource.GetEnvironment(baseEnvironmentId.Value);
            if (baseEnvironment is null || baseEnvironment.EnvironmentIsProd || baseEnvironment.IsEphemeral)
            {
                return EphemeralOutcome<bool>.BadRequest(
                    "Base environment must exist and must not be a production or ephemeral environment.");
            }

            var isAdmin = IsAdmin(user);
            if (!_securityPrivilegesChecker.CanModifyEnvironment(user, baseEnvironment.EnvironmentName) ||
                (!_securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(user, baseEnvironment.EnvironmentName) && !isAdmin))
            {
                return EphemeralOutcome<bool>.Forbidden();
            }

            if (baseEnvironment.EnvironmentSecure &&
                !_securityPrivilegesChecker.CanReadSecrets(user, baseEnvironment.EnvironmentName) &&
                !isAdmin)
            {
                return EphemeralOutcome<bool>.Forbidden();
            }

            return null;
        }
    }
}
