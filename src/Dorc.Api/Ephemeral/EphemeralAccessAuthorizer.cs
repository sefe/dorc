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

        public EphemeralAccessAuthorizer(
            ISecurityPrivilegesChecker securityPrivilegesChecker,
            IEnvironmentsPersistentSource environmentsPersistentSource,
            IProjectsPersistentSource projectsPersistentSource,
            IRolePrivilegesChecker? rolePrivilegesChecker = null)
        {
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _environmentsPersistentSource = environmentsPersistentSource;
            _projectsPersistentSource = projectsPersistentSource;
            _rolePrivilegesChecker = rolePrivilegesChecker;
        }

        public bool IsAdmin(ClaimsPrincipal user) =>
            _rolePrivilegesChecker is not null && _rolePrivilegesChecker.IsAdmin(user);

        public bool CanAccessProject(ClaimsPrincipal user, ProjectApiModel project)
        {
            if (IsAdmin(user) || _securityPrivilegesChecker.CanModifyProject(user, project.ProjectName))
            {
                return true;
            }

            var environments = _projectsPersistentSource.GetProjectEnvironments(
                project.ProjectName,
                user,
                includeRead: true);
            return environments?.Items?.Any() == true;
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
