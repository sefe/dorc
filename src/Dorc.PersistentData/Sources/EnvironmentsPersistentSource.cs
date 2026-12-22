using Dorc.ApiModel;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Extensions;
using Dorc.PersistentData.Model;
using Dorc.PersistentData.Sources.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using System;
using System.Data;
using System.Security.Claims;
using System.Security.Principal;
using System.Xml;
using System.Xml.Linq;
using System.Xml.XPath;
using Environment = Dorc.PersistentData.Model.Environment;

namespace Dorc.PersistentData.Sources
{
    public class EnvironmentsPersistentSource : IEnvironmentsPersistentSource
    {
        /// <summary>
        /// Deleting an environment touches every table that references it, and the property value
        /// cleanup has to scan PropertyValueFilter because its Value column is NVARCHAR(MAX) and so
        /// cannot be indexed. On a large installation that legitimately takes longer than the 60
        /// second default configured on <see cref="DeploymentContext"/>, and aborting half way round
        /// leaves the environment undeleted.
        /// </summary>
        private const int DeleteEnvironmentCommandTimeoutSeconds = 120;

        /// <summary>
        /// Removes the environment scoped property values in a single pass over PropertyValueFilter:
        /// the ids of the property values to remove are captured by the same statement that deletes
        /// the filters, rather than scanning once to read them, scanning again to delete the filters
        /// and then sending the ids back to the server as parameters.
        /// </summary>
        private static readonly string DeleteEnvironmentPropertyValuesSql = @"
DECLARE @DeletedPropertyValues TABLE ([Id] BIGINT NOT NULL);

DELETE FROM [deploy].[PropertyValueFilter]
OUTPUT deleted.[PropertyValueId] INTO @DeletedPropertyValues ([Id])
WHERE [Value] COLLATE " + DeploymentContext.CaseInsensitiveCollation + @" = @environmentName;

DELETE FROM [deploy].[PropertyValue]
WHERE [Id] IN (SELECT [Id] FROM @DeletedPropertyValues);";

        private readonly IDeploymentContextFactory contextFactory;
        private readonly ISecurityObjectFilter objectFilter;
        private readonly IRolePrivilegesChecker _rolePrivilegesChecker;
        private readonly IPropertyValuesPersistentSource propertyValuesPersistentSource;
        private readonly ILogger logger;
        private readonly IClaimsPrincipalReader _claimsPrincipalReader;
        private readonly IAccessControlPersistentSource _accessControlPersistentSource;

        public EnvironmentsPersistentSource(
            IDeploymentContextFactory contextFactory,
            ISecurityObjectFilter objectFilter,
            IRolePrivilegesChecker rolePrivilegesChecker,
            IPropertyValuesPersistentSource propertyValuesPersistentSource,
            ILogger<EnvironmentsPersistentSource> logger,
            IClaimsPrincipalReader claimsPrincipalReader,
            IAccessControlPersistentSource accessControlPersistentSource
            )
        {
            this.propertyValuesPersistentSource = propertyValuesPersistentSource;
            _rolePrivilegesChecker = rolePrivilegesChecker;
            this.objectFilter = objectFilter;
            this.contextFactory = contextFactory;
            this.logger = logger;
            this._claimsPrincipalReader = claimsPrincipalReader;
            this._accessControlPersistentSource = accessControlPersistentSource;
        }

        public EnvironmentApiModel GetEnvironment(string environmentName)
        {
            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetEnvironment(context, environmentName);
                return MapToEnvironmentApiModel(environment, false, false);
            }
        }

        public EnvironmentApiModel? GetEnvironment(int environmentId)
        {
            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetEnvironment(context, environmentId);
                return environment is null ? null : MapToEnvironmentApiModel(environment, false, false);
            }
        }

        public IEnumerable<ProjectApiModel> GetMappedProjects(string envName)
        {
            using (var context = contextFactory.GetContext())
            {
                var env = context.Environments
                    .Include(e => e.Projects)
                    .SingleOrDefault(environment =>
                    EF.Functions.Collate(environment.Name, DeploymentContext.CaseInsensitiveCollation)
                        == EF.Functions.Collate(envName, DeploymentContext.CaseInsensitiveCollation));
                return env?.Projects
                    .OrderBy(p => p.Name)
                    .Select(ProjectsPersistentSource.MapToProjectApiModel)
                    .ToList();
            }
        }

        public IEnumerable<EnvironmentApiModel> GetEnvironmentsForDatabase(string databaseName, string serverName, IPrincipal user)
        {
            string username = _claimsPrincipalReader.GetUserLogin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user);
            using (var context = contextFactory.GetContext())
            {
                var accessibleEnvironments = _rolePrivilegesChecker.IsAdmin(user)
                    ? AccessibleEnvironmentsAdmin(context)
                    : AccessibleEnvironmentsAccessLevel(context, userSids, username);

                var accessibleEnvIds = accessibleEnvironments.Select(e => e.Environment.Id).ToHashSet();

                var envsFilteredByDb = context.Databases
                    .Include(e => e.Environments)
                    .Where(d => d.Name == databaseName && d.ServerName == serverName)
                    .SelectMany(d => d.Environments)
                    .Distinct()
                    .Select(e => e.Id)
                    .ToHashSet();

                return accessibleEnvironments
                    .Where(e => envsFilteredByDb.Contains(e.Environment.Id))
                    .ToList()
                    .Select(e => MapToEnvironmentApiModel(e)).ToList();
            }
        }

        public IEnumerable<string> GetEnvironmentNames(IPrincipal principal)
        {
            return GetEnvironments(principal).Select(e => e.EnvironmentName);
        }

        public bool EnvironmentExists(string rowEnvironment)
        {
            using (var context = contextFactory.GetContext())
            {
                return context.Environments.Any(x => x.Name == rowEnvironment);
            }
        }

        public string GetEnvironmentOwnerId(int envId)
        {
            using (var context = contextFactory.GetContext())
            {
                var env = EnvironmentUnifier.GetEnvironment(context, envId);

                if (env == null) return string.Empty;

                var permissions = _accessControlPersistentSource.GetAccessControls(env.ObjectId);
                var ownerAccess = permissions.FirstOrDefault(p => p.Allow.HasAccessLevel(AccessLevel.Owner));

                var owner = ownerAccess?.Pid ?? ownerAccess?.Sid;

                return owner;
            }
        }

        public List<string> GetEnvironmentOwnerIds(int envId)
        {
            using (var context = contextFactory.GetContext())
            {
                var env = EnvironmentUnifier.GetEnvironment(context, envId);

                if (env == null) return [];

                var permissions = _accessControlPersistentSource.GetAccessControls(env.ObjectId);
                return permissions
                    .Where(p => p.Allow.HasAccessLevel(AccessLevel.Owner))
                    .Select(p => p.Pid ?? p.Sid)
                    .Where(id => !string.IsNullOrEmpty(id))
                    .ToList()!;
            }
        }

        public bool IsEnvironmentOwner(string envName, ClaimsPrincipal user)
        {
            if (string.IsNullOrEmpty(envName) || user is null) return false;

            using (var context = contextFactory.GetContext())
            {
                var env = EnvironmentUnifier.GetEnvironment(context, envName);
                if (env == null) return false;

                var permissions = _accessControlPersistentSource.GetAccessControls(env.ObjectId);
                if (!permissions.Any(p => p.Allow.HasAccessLevel(AccessLevel.Owner)))
                    return false;

                var userSids = _claimsPrincipalReader.GetSidsForUser(user) ?? [];
                string userId = _claimsPrincipalReader.GetUserId(user);
                string userlogin = _claimsPrincipalReader.GetUserLogin(user);
                // Direct OID from token, unaffected by IsUseAdSidsForAccessControl config
                string userOid = user.FindFirst("oid")?.Value ?? string.Empty;

                bool MatchesPrincipal(AccessControlApiModel ac) =>
                    (!string.IsNullOrEmpty(ac.Pid) && (
                        ac.Pid == userId ||      // 1. oauth user, permission was added via oauth with pid
                        ac.Pid == userOid ||     // 2. oauth user, GetUserId returned AD SID due to config, but Pid stores OID
                        userSids.Contains(ac.Pid))) || // 3. AD/Entra group or principal OID/SID from GetSidsForUser
                    (!string.IsNullOrEmpty(ac.Sid) && (
                        ac.Sid == userId ||      // 4. winauth user, permission was added via AD with sid
                        ac.Sid == userlogin ||   // 5. oauth user, permission was added via AD and sid was set as loginId
                        userSids.Contains(ac.Sid)));   // 6. AD group SID from GetSidsForUser

                var matchingControls = permissions.Where(MatchesPrincipal).ToList();
                if (matchingControls.Any(ac => ac.Deny != 0))
                    return false;

                return matchingControls.Any(ac => ac.Allow.HasAccessLevel(AccessLevel.Owner));
            }
        }

        public bool SetEnvironmentOwner(IPrincipal updatedBy, int envId, UserElementApiModel user)
        {
            if (string.IsNullOrEmpty(user.Username) || envId <= 0) return false;

            using (var context = contextFactory.GetContext())
            {
                var envDetail = EnvironmentUnifier.GetEnvironment(context, envId);

                if (envDetail == null)
                    return false;
                var existingAccessControl = getOwnerAccessControl(envDetail);

                string userFullDomainName = _claimsPrincipalReader.GetUserFullDomainName(updatedBy);
                EnvironmentHistoryPersistentSource.AddHistoryAction(envDetail, existingAccessControl?.Name,
                    user.DisplayName, userFullDomainName, "Env Owner Update",
                    "Owner Updated to " + user.DisplayName + " from " + existingAccessControl?.Name,
                    context);

                if (existingAccessControl != null)
                {
                    // Remove only the Owner flag for old user while preserving all other access levels
                    existingAccessControl.Allow &= ~(int)AccessLevel.Owner;

                    // If no access levels remain, remove the AccessControl record
                    if (existingAccessControl.Allow == 0 && existingAccessControl.Deny == 0)
                    {
                        context.AccessControls.Remove(existingAccessControl);
                    }
                }

                // Check if new owner already has an AccessControl record
                var newOwnerAccessControl = context.AccessControls.FirstOrDefault(ac =>
                    ac.ObjectId == envDetail.ObjectId &&
                    ((!string.IsNullOrEmpty(user.Sid) && ac.Sid == user.Sid) || (!string.IsNullOrEmpty(user.Pid) && ac.Pid == user.Pid)));

                if (newOwnerAccessControl != null)
                {
                    // Add Owner flag to existing access levels
                    newOwnerAccessControl.Allow |= (int)AccessLevel.Owner;
                    newOwnerAccessControl.Name = user.DisplayName;
                }
                else
                {
                    // Create new access control entry if none exists
                    newOwnerAccessControl = new AccessControl
                    {
                        ObjectId = envDetail.ObjectId,
                        Name = user.DisplayName,
                        Sid = user.Sid,
                        Pid = user.Pid,
                        Allow = (int)AccessLevel.Owner
                    };
                    context.AccessControls.Add(newOwnerAccessControl);
                }

                context.SaveChanges();

                return true;
            }
        }

        public EnvironmentApiModel AttachServerToEnv(int envId, int serverId, ClaimsPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                try
                {
                    var envDetail = EnvironmentUnifier.GetEnvironment(context, envId);
                    var server = context.Servers
                        .Include(s => s.Environments)
                        .FirstOrDefault(s => s.Id == serverId);

                    if (server == null)
                        throw new ArgumentOutOfRangeException(nameof(serverId), "Invalid or unknown server Id specified.");

                    server.Environments.Add(envDetail);

                    string username = _claimsPrincipalReader.GetUserName(user);
                    EnvironmentHistoryPersistentSource.AddHistoryAction(envDetail, string.Empty,
                        string.Empty, username, "Attach Server To Env",
                        "Server " + server.Name + " attached to environment",
                        context);
                    context.SaveChanges();
                    return GetEnvironment(envId, user);
                }
                catch
                {
                    return new EnvironmentApiModel();
                }
            }
        }

        public EnvironmentApiModel DetachServerFromEnv(int envId, int serverId, ClaimsPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                try
                {
                    var envDetail = EnvironmentUnifier.GetEnvironment(context, envId);
                    var server = context.Servers
                        .Include(s => s.Environments)
                        .FirstOrDefault(s => s.Id == serverId);

                    if (server == null)
                        throw new ArgumentOutOfRangeException(nameof(serverId), "Invalid or unknown server Id specified.");

                    server.Environments.Remove(envDetail);

                    string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                    EnvironmentHistoryPersistentSource.AddHistoryAction(envDetail, string.Empty,
                        string.Empty, username, "Detach Server From Env",
                        "Server " + server.Name + " detached from environment",
                        context);
                    context.SaveChanges();
                    return GetEnvironment(envId, user);
                }
                catch
                {
                    return new EnvironmentApiModel();
                }
            }
        }

        public EnvironmentApiModel AttachDatabaseToEnv(int envId, int databaseId, ClaimsPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                GetEnvironmentAndDatabase(context, envId, databaseId, out var envDetail, out var db);
                if (db.Environments.Any(e => e.Id == envId))
                {
                    throw new ArgumentException(
                        "The specified database is already attached to the specified environment.");
                }

                string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                envDetail.Databases.Add(db);
                EnvironmentHistoryPersistentSource.AddHistoryAction(envDetail, string.Empty,
                    string.Empty, username, "Attach Database To Env",
                    "Database " + db.ServerName + ":" + db.Name + " attached to environment",
                    context);
                context.SaveChanges();
                return GetEnvironment(envId, user);
            }
        }

        public EnvironmentApiModel DetachDatabaseFromEnv(int envId, int databaseId, ClaimsPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                GetEnvironmentAndDatabase(context, envId, databaseId, out var envDetail, out var db);
                var envToRemove = db.Environments.FirstOrDefault(e => e.Id == envId);
                if (envToRemove is null)
                {
                    throw new ArgumentException(
                        "The specified database is not attached to the specified environment.");

                }

                db.Environments.Remove(envToRemove);
                string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                EnvironmentHistoryPersistentSource.AddHistoryAction(envDetail, string.Empty,
                    string.Empty, username, "Detach Database From Env",
                    "Database " + db.ServerName + ":" + db.Name + " detached from environment",
                    context);
                context.SaveChanges();
                return GetEnvironment(envId, user);
            }
        }

        public IEnumerable<EnvironmentApiModel> GetEnvironments(IPrincipal user)
        {
            string username = _claimsPrincipalReader.GetUserLogin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user);
            using (var context = contextFactory.GetContext())
            {
                var accessibleEnvNames = _rolePrivilegesChecker.IsAdmin(user)
                    ? AccessibleEnvironmentsAdmin(context)
                    : AccessibleEnvironmentsAccessLevel(context, userSids, username);

                var environments = from environment in accessibleEnvNames.ToList().GroupBy(e => e.Environment.Name)
                        .Select(x => x.FirstOrDefault())
                                   select MapToEnvironmentApiModel(environment);

                return environments.OrderBy(env => env.EnvironmentName).ToList();
            }
        }

        public IEnumerable<EnvironmentData> AccessibleEnvironmentsAccessLevel(IDeploymentContext context,
            string projectName, IPrincipal user, AccessLevel accessLevel)
        {
            string username = _claimsPrincipalReader.GetUserLogin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user);
            var isAdmin = _rolePrivilegesChecker.IsAdmin(user);

            var output = (
                from project in context.Projects.Include(p => p.Environments).ThenInclude(e => e.AccessControls)
                from environment in project.Environments
                join ac in context.AccessControls on environment.ObjectId equals ac.ObjectId
                    into accessControlEnvironments
                from allAccessControlEnvironments in accessControlEnvironments.DefaultIfEmpty()
                where project.Name == projectName
                let permissions = (from env in context.Environments
                                   join ac in context.AccessControls on env.ObjectId equals ac.ObjectId
                                   where env.Name == environment.Name && (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid))
                                   select new { ac.Allow, ac.Deny }).ToList()
                let hasDeny = permissions.Any(a => a.Deny != 0)
                let hasPermission = !hasDeny && permissions.Any(a =>
                    accessLevel == AccessLevel.ReadSecrets
                        ? (a.Allow & (int)AccessLevel.ReadSecrets) != 0
                        : (a.Allow & (int)(accessLevel | AccessLevel.Owner)) != 0)
                let isOwner = !hasDeny && permissions.Any(a => (a.Allow & (int)AccessLevel.Owner) != 0)
                select new EnvironmentData
                {
                    Environment = environment,
                    UserEditable = isOwner || hasPermission || isAdmin,
                    IsModify = hasPermission,
                    IsOwner = isOwner,
                });

            var environmentData = output.ToList().DistinctBy(e => e.Environment.Id);

            if (isAdmin && accessLevel != AccessLevel.ReadSecrets)
                return environmentData;

            return environmentData.Where(e =>
            {
                switch (accessLevel)
                {
                    case AccessLevel.ReadSecrets:
                        return e.IsModify;
                    case AccessLevel.Write:
                        return e.UserEditable;
                    case AccessLevel.None:
                    default:
                        return true;
                }
            });
        }

        public EnvironmentApiModel GetEnvironment(string environmentName, IPrincipal user)
        {
            if (string.IsNullOrEmpty(environmentName))
                return null;

            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetEnvironmentWithParentChild(context, environmentName);
                if (environment == null)
                    return null;

                var result = MapToEnvironmentApiModel(environment);
                if (user is null)
                    return result;

                var userSids = _claimsPrincipalReader.GetSidsForUser(user);
                if (userSids == null)
                    return result;

                var envPermissions = context.AccessControls
                    .Where(ac => ac.ObjectId == environment.ObjectId && (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid)))
                    .ToList();

                var hasDeny = envPermissions.Any(ac => ac.Deny != 0);

                var isOwner = !hasDeny && envPermissions
                    .Any(ac => ac.Allow.HasAccessLevel(AccessLevel.Owner));

                result.IsOwner = isOwner;

                if (_rolePrivilegesChecker.IsAdmin(user))
                {
                    result.UserEditable = true;
                }
                else
                {
                    var isModify = !hasDeny && envPermissions
                        .Any(p => (p.Allow & (int)(AccessLevel.Write | AccessLevel.Owner)) != 0);

                    result.UserEditable = isOwner || isModify;
                }
                return result;
            }
        }

        public EnvironmentApiModel? GetEnvironment(int environmentId, ClaimsPrincipal? user = null)
        {
            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetFullEnvironment(context, environmentId);
                if (environment == null)
                    return null;

                if (user is null)
                    return MapToEnvironmentApiModel(environment, false, false);

                var isOwner = IsEnvironmentOwner(environment.Name, user);
                var isEditable = _rolePrivilegesChecker.IsAdmin(user) ||
                                 objectFilter.HasPrivilege(environment, user, AccessLevel.Write | AccessLevel.Owner) ||
                                 isOwner;

                return MapToEnvironmentApiModel(environment, isEditable, isOwner);
            }
        }

        public IEnumerable<EnvironmentContentBuildsApiModel> GetEnvironmentComponentStatuses(string environmentName,
            DateTime cutoffDate)
        {
            var result = new List<EnvironmentContentBuildsApiModel>();

            using (var context = contextFactory.GetContext())
            {
                context.Database.SetCommandTimeout(0);

                var request = context.EnvironmentComponentStatuses
                    .Include("Component")
                    .Include("Environment")
                    .Include("DeploymentRequest")
                    .Where(e => e.Environment.Name == environmentName && e.DeploymentRequest.CompletedTime < cutoffDate)
                    .OrderByDescending(e => e.UpdateDate)
                    .Select(o => new
                    {
                        ComponentName = o.Component.Name,
                        ComponentId = o.Component.Id,
                        RequestDetailsXml = o.DeploymentRequest.RequestDetails,
                        o.UpdateDate,
                        o.Status,
                        o.DeploymentRequest.Id
                    }).ToList();
                var requestIds = request.Select(b => b.Id).Distinct().ToList();
                var latestResultIds = context.DeploymentResults
                    .Where(r => requestIds.Contains(r.DeploymentRequest.Id))
                    .GroupBy(r => new { RequestId = r.DeploymentRequest.Id, ComponentId = r.Component.Id })
                    .Select(g => new { g.Key.RequestId, g.Key.ComponentId, ResultId = g.Max(r => r.Id) })
                    .ToDictionary(x => (x.RequestId, x.ComponentId), x => (int?)x.ResultId);
                var evidenceByKey = DeploymentSourceEvidence.ReadMany(context, request.Select(b =>
                    new DeploymentSourceEvidence.Key(b.Id, b.ComponentId, latestResultIds.GetValueOrDefault((b.Id, b.ComponentId)))));
                foreach (var build in request)
                    try
                    {
                        var evidence = evidenceByKey.GetValueOrDefault(new DeploymentSourceEvidence.Key(
                            build.Id, build.ComponentId, latestResultIds.GetValueOrDefault((build.Id, build.ComponentId))));
                        result.Add(new EnvironmentContentBuildsApiModel
                        {
                            ComponentId = build.ComponentId,
                            ProjectId = evidence?.ProjectId,
                            DefinitionRevision = evidence?.Revision,
                            SourceRevisionLabel = evidence?.Label,
                            State = build.Status,
                            UpdateDate = build.UpdateDate.DateTime.ToString("o"),
                            ComponentName = !string.IsNullOrEmpty(evidence?.ComponentName)
                                ? evidence.ComponentName
                                : build.ComponentName,
                            RequestBuildNum = xPathToString(build.RequestDetailsXml),
                            RequestId = build.Id
                        });
                    }
                    catch
                    {
                    }

                return result;
            }
        }

        public IEnumerable<EnvironmentComponentStatusModel> GetEnvironmentComponentStatuses(int environmentId)
        {
            using (var context = contextFactory.GetContext())
            {
                var environmentComponentStatus = context.EnvironmentComponentStatuses.Include(e => e.Environment)
                    .Include(cs => cs.Component)
                    .Include(c => c.DeploymentRequest)
                    .Where(e => e.Environment.Id == environmentId)
                    .ToList();
                var requestIds = environmentComponentStatus.Select(s => s.DeploymentRequest.Id).Distinct().ToList();
                var pinnedNames = requestIds.Count == 0
                    ? new Dictionary<(int RequestId, int ComponentId), string>()
                    : context.DeploymentRequestDefinitions.AsNoTracking()
                        .Where(d => requestIds.Contains(d.DeploymentRequestId))
                        .ToDictionary(d => (d.DeploymentRequestId, d.ComponentId), d => d.ComponentName);
                return environmentComponentStatus
                    .Select(s => MapToEnvironmentComponentStatusModel(
                        s, pinnedNames.GetValueOrDefault((s.DeploymentRequest.Id, s.Component.Id))))
                    .ToList();
            }
        }

        public Environment GetSecurityObject(string environmentName)
        {
            using (var context = contextFactory.GetContext())
            {
                return context.Environments.FirstOrDefault(environment => environment.Name.Equals(environmentName));
            }
        }

        public EnvironmentApiModel CreateEnvironment(EnvironmentApiModel env, ClaimsPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                if (string.IsNullOrWhiteSpace(env.EnvironmentName))
                {
                    throw new ArgumentException("EnvironmentName not set");
                }

                ExecuteSerializable(context, () =>
                {
                    var environment = EnvironmentUnifier.GetEnvironment(context, env.EnvironmentName);
                    if (environment is not null && env.IsEphemeral)
                    {
                        throw new InvalidOperationException($"Environment '{env.EnvironmentName}' already exists.");
                    }

                    if (environment is null)
                    {
                        var e = new Environment()
                        {
                            ObjectId = Guid.NewGuid()
                        };

                        env.Details ??= new EnvironmentDetailsApiModel();
                        string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                        string fallbackOwnerId = user is not null ? _claimsPrincipalReader.GetUserId(user) : string.Empty;
                        if (string.IsNullOrWhiteSpace(fallbackOwnerId) && user is not null)
                        {
                            fallbackOwnerId = user.FindFirst(ClaimTypes.Sid)?.Value ?? user.FindFirst("oid")?.Value ?? string.Empty;
                        }
                        if (string.IsNullOrWhiteSpace(env.Details.EnvironmentOwnerId) && !string.IsNullOrWhiteSpace(fallbackOwnerId))
                        {
                            env.Details.EnvironmentOwnerId = fallbackOwnerId;
                        }
                        string fallbackOwnerName = user is not null ? _claimsPrincipalReader.GetUserLogin(user) : string.Empty;
                        if (string.IsNullOrWhiteSpace(fallbackOwnerName))
                        {
                            fallbackOwnerName = username;
                        }

                        int maxTtlMinutes = EphemeralEnvironmentPolicy.MaxTtlMinutes;
                        int defaultTtlMinutes = EphemeralEnvironmentPolicy.DefaultTtlMinutes;
                        if (env.IsEphemeral && env.TemplateId.HasValue)
                        {
                            var template = context.EnvironmentTemplates
                                .AsNoTracking()
                                .FirstOrDefault(t => t.Id == env.TemplateId.Value);
                            if (template is null)
                            {
                                throw new InvalidOperationException($"Environment template with ID {env.TemplateId.Value} no longer exists.");
                            }

                            maxTtlMinutes = Math.Clamp(template.MaxTtlMinutes, EphemeralEnvironmentPolicy.MinTtlMinutes, EphemeralEnvironmentPolicy.AbsoluteMaxTtlMinutes);
                            defaultTtlMinutes = Math.Clamp(template.DefaultTtlMinutes, EphemeralEnvironmentPolicy.MinTtlMinutes, maxTtlMinutes);
                        }

                        MapToEnvironment(env, e, isNewEnvironment: true, maxTtlMinutes, defaultTtlMinutes, fallbackOwnerName, fallbackOwnerId);

                        context.Environments.Add(e);

                        EnvironmentHistoryPersistentSource.AddHistory(e, string.Empty,
                            "Environment created",
                            username, "Create Environment", context);

                        context.SaveChanges();
                    }

                    return true;
                });

                return GetEnvironment(env.EnvironmentName, user);
            }
        }

        public EnvironmentApiModel UpdateEnvironment(EnvironmentApiModel env, IPrincipal user)
        {
            if (string.IsNullOrWhiteSpace(env.EnvironmentName))
            {
                throw new ArgumentException("EnvironmentName not set");
            }

            using (var context = contextFactory.GetContext())
            {
                ExecuteSerializable(context, () =>
                {
                    var environment = EnvironmentUnifier.GetFullEnvironment(context, env.EnvironmentId)
                        ?? throw new InvalidOperationException($"Environment {env.EnvironmentId} not found.");
                    if (env.EnvironmentName != environment.Name)
                    {
                        if (environment.IsEphemeral)
                            throw new InvalidOperationException($"Ephemeral environment '{environment.Name}' cannot be renamed because its Terraform state key is bound to its name.");

                        string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                        EnvironmentHistoryPersistentSource.AddHistoryAction(environment, environment.Name,
                            env.EnvironmentName, username, "Env Name Update", "Environment Name Updated to " + env.EnvironmentName + " from " + environment.Name, context);

                        // Need to also update the env properties
                        propertyValuesPersistentSource.ReassignPropertyValues(context, environment, env.EnvironmentName);
                    }
                    if (env.EnvironmentSecure != environment.Secure)
                    {
                        string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                        EnvironmentHistoryPersistentSource.AddHistoryAction(environment, environment.Secure.ToString(),
                            env.EnvironmentSecure.ToString(), username, "Env Secure Update", "Environment IsSecure Updated to " + env.EnvironmentSecure + " from " + environment.Secure, context);
                    }
                    if (env.EnvironmentIsProd != environment.IsProd)
                    {
                        if (env.EnvironmentIsProd && !environment.IsEphemeral &&
                            context.Environments.Any(e =>
                                e.ParentId == environment.Id &&
                                e.IsEphemeral &&
                                e.EphemeralState != EphemeralEnvironmentStates.TornDown))
                        {
                            throw new InvalidOperationException(
                                $"Environment '{environment.Name}' cannot be marked as production while it has active ephemeral child environments.");
                        }

                        string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                        EnvironmentHistoryPersistentSource.AddHistoryAction(environment, environment.IsProd.ToString(),
                            env.EnvironmentIsProd.ToString(), username, "Env IsProd Update", "Environment IsProd Updated to " + env.EnvironmentIsProd + " from " + environment.IsProd, context);
                    }

                    MapToEnvironment(env, environment);

                    context.SaveChanges();
                    return true;
                });

                return GetEnvironment(env.EnvironmentName, user);
            }
        }

        public bool DeleteEnvironment(EnvironmentApiModel env, IPrincipal principal)
        {
            using (var context = contextFactory.GetContext())
            {
                context.Database.SetCommandTimeout(DeleteEnvironmentCommandTimeoutSeconds);

                // Use the execution strategy to wrap the transaction
                var strategy = context.Database.CreateExecutionStrategy();

                return strategy.Execute(() =>
                {
                    // The execution strategy replays this delegate after a transient failure. The
                    // previous attempt was rolled back in the database but its entities are still
                    // tracked, so start from a clean slate to avoid replaying them - a retained
                    // deletion history entry would otherwise be written once per attempt.
                    context.ChangeTracker.Clear();

                    using (var transaction = context.Database.BeginTransaction())
                    {
                        try
                        {
                            var environment = context.Environments
                                .SingleOrDefault(e =>
                                    EF.Functions.Collate(e.Name, DeploymentContext.CaseInsensitiveCollation)
                                    == EF.Functions.Collate(env.EnvironmentName, DeploymentContext.CaseInsensitiveCollation));

                            if (environment == null)
                                return false;

                            if (!(principal is ClaimsPrincipal claimsPrincipal && IsEnvironmentOwner(environment.Name, claimsPrincipal)) &&
                                !objectFilter.HasPrivilege(environment, principal, AccessLevel.Owner) &&
                                !_rolePrivilegesChecker.IsAdmin(principal))
                                throw new UnauthorizedAccessException($"User does not have permission to delete environment '{environment.Name}'");

                            if (environment.IsEphemeral &&
                                !string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TornDown, StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException($"Active ephemeral environment '{environment.Name}' cannot be deleted directly without running ephemeral teardown first.");

                            var username = _claimsPrincipalReader.GetUserFullDomainName(principal);
                            var environmentDetails = $"Environment ID: {environment.Id}, Name: {environment.Name}, Secure: {environment.Secure}, IsProd: {environment.IsProd}";
                            EnvironmentHistoryPersistentSource.AddDeletionHistory(environmentDetails, username, "DELETION", context);

                            context.Database.ExecuteSqlRaw(DeleteEnvironmentPropertyValuesSql,
                                new SqlParameter("environmentName", environment.Name));

                            context.AccessControls
                                .Where(ac => ac.ObjectId == environment.ObjectId)
                                .ExecuteDelete();

                            context.Database.ExecuteSqlInterpolated(
                                $"DELETE FROM [deploy].[EnvironmentDatabase] WHERE [EnvId] = {environment.Id}");

                            context.Database.ExecuteSqlInterpolated(
                                $"DELETE FROM [deploy].[EnvironmentServer] WHERE [EnvId] = {environment.Id}");

                            context.Database.ExecuteSqlInterpolated(
                                $"DELETE FROM [deploy].[ProjectEnvironment] WHERE [EnvironmentId] = {environment.Id}");

                            context.EnvironmentComponentStatuses
                                .Where(ecs => EF.Property<int>(ecs, "EnvironmentId") == environment.Id)
                                .ExecuteDelete();

                            context.Database.ExecuteSqlInterpolated(
                                $"DELETE FROM [deploy].[EnvironmentContainer] WHERE [EnvId] = {environment.Id}");

                            context.Database.ExecuteSqlInterpolated(
                                $"DELETE FROM [deploy].[EnvironmentCloudResource] WHERE [EnvId] = {environment.Id}");

                            context.Database.ExecuteSqlInterpolated(
                                $"DELETE FROM [deploy].[EnvironmentApiRegistration] WHERE [EnvId] = {environment.Id}");

                            DetachChildEnvironments(environment, username, context);

                            context.Environments.Remove(environment);

                            context.SaveChanges();

                            transaction.Commit();

                            logger.LogInformation("Environment '{EnvironmentName}' (Id: {EnvironmentId}) deleted successfully", environment.Name, environment.Id);

                            return true;
                        }
                        catch (Exception ex)
                        {
                            transaction.Rollback();
                            var safeEnvironmentName = env.EnvironmentName?
                                .Replace("\r", string.Empty)
                                .Replace("\n", string.Empty);
                            logger.LogError(ex, $"Failed to delete environment '{safeEnvironmentName}'");
                            throw;
                        }
                    }
                });
            }
        }

        /// <summary>
        /// Releases the environments grouped under the one being deleted. They are children of it,
        /// not owned by it, so they survive the delete as environments in their own right - and
        /// until they are released the Environment.ParentId self reference refuses the delete
        /// outright, so a parent environment could not be deleted at all.
        /// </summary>
        private void DetachChildEnvironments(Environment environment, string username, IDeploymentContext context)
        {
            var childEnvironmentIds = context.Environments
                .Where(e => e.ParentId == environment.Id)
                .Select(e => e.Id)
                .ToList();

            if (!childEnvironmentIds.Any())
                return;

            foreach (var childEnvironmentId in childEnvironmentIds)
            {
                EnvironmentHistoryPersistentSource.AddHistoryAction(childEnvironmentId, environment.Name, string.Empty,
                    username, "Detach Child Environment",
                    $"Child environment detached because its parent environment {environment.Name} was deleted.",
                    context);
            }

            DateTime? detachedAt = DateTime.Now;
            context.Environments
                .Where(e => childEnvironmentIds.Contains(e.Id))
                .ExecuteUpdate(setters => setters
                    .SetProperty(e => e.ParentId, (int?)null)
                    .SetProperty(e => e.LastUpdate, detachedAt));

            logger.LogInformation($"Detached {childEnvironmentIds.Count} child environment(s) from '{environment.Name}' before deleting it");
        }

        public bool EnvironmentIsProd(string envName)
        {
            using (var context = contextFactory.GetContext())
            {
                var env = EnvironmentUnifier.GetEnvironment(context, envName);
                return env != null && env.IsProd;
            }
        }

        public bool EnvironmentIsSecure(string envName)
        {
            using (var context = contextFactory.GetContext())
            {
                var env = EnvironmentUnifier.GetEnvironment(context, envName);
                return !(env is null) && env.Secure;
            }
        }

        private static void GetEnvironmentAndDatabase(IDeploymentContext context, int envId, int databaseId,
            out Environment environment,
            out Database database)
        {
            var envDetail = EnvironmentUnifier.GetFullEnvironment(context, envId);
            if (envDetail is null)
            {
                throw new ArgumentOutOfRangeException(nameof(envId), "Invalid or unknown environment Id specified.");
            }

            var db = context.Databases
                .Include(d => d.Environments)
                .FirstOrDefault(d => d.Id == databaseId);
            if (db == null)
            {
                throw new ArgumentOutOfRangeException(nameof(databaseId), "Invalid or unknown database Id specified.");
            }

            environment = envDetail;
            database = db;
        }

        private static IQueryable<EnvironmentData> AccessibleEnvironmentsAdmin(IDeploymentContext context)
        {
            return context.Environments
                .Include(e => e.AccessControls)
                .Select(env => new EnvironmentData { Environment = env, UserEditable = true });
        }

        private static IQueryable<EnvironmentData> AccessibleEnvironmentsAccessLevel(IDeploymentContext context,
            ICollection<string> userSids, string username)
        {
            var output = (from environment in context.Environments.Include(e => e.AccessControls)
                          join ac in context.AccessControls on environment.ObjectId equals ac.ObjectId into
                              accessControlEnvironments
                          from allAccessControlEnvironments in accessControlEnvironments.DefaultIfEmpty()
                          let permissions = (from env in context.Environments
                                             join ac in context.AccessControls on env.ObjectId equals ac.ObjectId
                                             where env.Name == environment.Name && (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid))
                                             select new { ac.Allow, ac.Deny }).ToList()
                          let hasDeny = permissions.Any(p => p.Deny != 0)
                          let isModify = !hasDeny && permissions.Any(p => (p.Allow & (int)(AccessLevel.Write | AccessLevel.Owner)) != 0)
                          let isOwner = !hasDeny && permissions.Any(a => (a.Allow & (int)AccessLevel.Owner) != 0)
                          select new EnvironmentData
                          {
                              Environment = environment,
                              UserEditable = isOwner || isModify,
                              IsModify = isModify,
                              IsOwner = isOwner
                          });

            return output;
        }

        private string xPathToString(string value)
        {
            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using var reader = XmlReader.Create(new StringReader(value), settings);
            var doc = XDocument.Load(reader);
            var query = "/DeploymentRequestDetail//BuildDetail//BuildNumber";
            var xPathSelectElement = doc.XPathSelectElement(query);
            return xPathSelectElement != null ? xPathSelectElement.Value : string.Empty;
        }

        private static EnvironmentComponentStatusModel MapToEnvironmentComponentStatusModel(
            EnvironmentComponentStatus s, string? pinnedComponentName = null)
        {
            return new EnvironmentComponentStatusModel
            {
                Component = !string.IsNullOrEmpty(pinnedComponentName) ? pinnedComponentName : s.Component.Name,
                Status = s.Status,
                UpdateDate = s.UpdateDate,
                BuildNumber = s.DeploymentRequest.BuildNumber,
                DropLocation = s.DeploymentRequest.DropLocation,
                Uri = s.DeploymentRequest.BuildUri,
                Project = s.DeploymentRequest.Project
            };
        }

        /// <summary>
        /// Maps the EnvironmentApiModel to the Environment entity. Does not updates ownership, but creates for new environment
        /// </summary>
        /// <param name="env">model to set values from</param>
        /// <param name="e">model to set values to. DTO for DB</param>
        public bool DeleteEnvironmentInternal(int environmentId, bool onlyIfProvisioningWithoutRequests = false)
        {
            if (environmentId <= 0)
                return false;

            using (var context = contextFactory.GetContext())
            {
                var strategy = context.Database.CreateExecutionStrategy();
                return strategy.Execute(() =>
                {
                    context.ChangeTracker.Clear();
                    using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

                    var environment = context.Environments
                        .Include(e => e.AccessControls)
                        .Include(e => e.CloudResources)
                        .Include(e => e.Databases)
                        .Include(e => e.Projects)
                        .Include(e => e.Servers)
                        .Include(e => e.Containers)
                        .Include(e => e.ApiRegistrations)
                        .SingleOrDefault(e => e.Id == environmentId);

                    if (environment is null)
                        return false;

                    if (!environment.IsEphemeral || environment.IsProd)
                    {
                        throw new InvalidOperationException(
                            $"DeleteEnvironmentInternal is only permitted for non-production ephemeral environments (EnvironmentId: {environmentId}).");
                    }

                    if (onlyIfProvisioningWithoutRequests)
                    {
                        if (!string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Provisioning, StringComparison.OrdinalIgnoreCase) &&
                            !string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.Testing, StringComparison.OrdinalIgnoreCase))
                        {
                            return false;
                        }

                        var candidateDetails = context.DeploymentRequests
                            .Where(r => r.Environment == environment.Name &&
                                        r.RequestDetails != null &&
                                        r.RequestDetails.Contains(TerraformDestroyOperationConstants.EphemeralEnvironmentIdPropertyName))
                            .Select(r => r.RequestDetails)
                            .ToList();
                        if (candidateDetails.Any(details =>
                                RequestsPersistentSource.TryGetExpectedEphemeralEnvironmentId(details) == environment.Id))
                        {
                            environment.EphemeralState = EphemeralEnvironmentStates.ProvisionFailed;
                            environment.LastUpdate = DateTime.UtcNow;
                            context.SaveChanges();
                            transaction.Commit();
                            return false;
                        }
                    }

                    var environmentDetails = $"Environment ID: {environment.Id}, Name: {environment.Name}, Secure: {environment.Secure}, IsProd: {environment.IsProd}";
                    EnvironmentHistoryPersistentSource.AddDeletionHistory(environmentDetails, "system:ephemeral-teardown", "DELETION", context);

                    context.Database.ExecuteSqlRaw(
                        DeleteEnvironmentPropertyValuesSql,
                        new SqlParameter("@environmentName", SqlDbType.NVarChar) { Value = environment.Name });

                    var filtersToRemove = context.PropertyValueFilters
                        .Where(pvf => EF.Functions.Collate(pvf.Value, DeploymentContext.CaseInsensitiveCollation)
                            == EF.Functions.Collate(environment.Name, DeploymentContext.CaseInsensitiveCollation))
                        .ToList();
                    var valuesToRemove = filtersToRemove
                        .Select(pvf => pvf.PropertyValue)
                        .Distinct()
                        .ToList();
                    context.PropertyValueFilters.RemoveRange(filtersToRemove);
                    context.PropertyValues.RemoveRange(valuesToRemove);

                    var catalogInputs = context.CatalogEnvironmentInputs
                        .Where(c => c.EnvironmentId == environment.Id)
                        .ToList();
                    context.CatalogEnvironmentInputs.RemoveRange(catalogInputs);

                    var provenanceRows = context.TerraformInventoryProvenance
                        .Where(p => p.EnvironmentId == environment.Id)
                        .ToList();
                    var provenancedCloudResourceIds = provenanceRows
                        .Where(p => p.CloudResourceId > 0)
                        .Select(p => p.CloudResourceId)
                        .ToHashSet();
                    var provenancedDatabaseIds = provenanceRows
                        .Where(p => p.DatabaseId.HasValue && p.DatabaseId.Value > 0)
                        .Select(p => p.DatabaseId!.Value)
                        .ToHashSet();
                    context.TerraformInventoryProvenance.RemoveRange(provenanceRows);

                    var accessControls = context.AccessControls
                        .Where(ac => ac.ObjectId == environment.ObjectId)
                        .ToList();
                    context.AccessControls.RemoveRange(accessControls);
                    environment.AccessControls.Clear();

                    var candidateCloudResources = environment.CloudResources.ToList();
                    var candidateDatabases = environment.Databases.ToList();
                    environment.CloudResources.Clear();
                    environment.Databases.Clear();
                    foreach (var cr in candidateCloudResources)
                    {
                        if (provenancedCloudResourceIds.Contains(cr.Id) &&
                            !context.Environments.Any(e => e.Id != environment.Id && e.CloudResources.Any(c => c.Id == cr.Id)) &&
                            !context.TerraformInventoryProvenance.Any(p => p.EnvironmentId != environment.Id && p.CloudResourceId == cr.Id))
                        {
                            context.CloudResources.Remove(cr);
                        }
                    }
                    foreach (var db in candidateDatabases)
                    {
                        if (provenancedDatabaseIds.Contains(db.Id) &&
                            !context.Environments.Any(e => e.Id != environment.Id && e.Databases.Any(d => d.Id == db.Id)) &&
                            !context.Projects.Any(p => p.SourceDatabaseId == db.Id) &&
                            !context.EnvironmentUsers.Any(eu => eu.DbId == db.Id) &&
                            !context.TerraformInventoryProvenance.Any(p => p.EnvironmentId != environment.Id && p.DatabaseId == db.Id))
                        {
                            context.Databases.Remove(db);
                        }
                    }
                    environment.Projects.Clear();
                    environment.Servers.Clear();
                    environment.Containers.Clear();
                    environment.ApiRegistrations.Clear();

                    var statuses = context.EnvironmentComponentStatuses
                        .Where(ecs => ecs.Environment.Id == environment.Id)
                        .ToList();
                    context.EnvironmentComponentStatuses.RemoveRange(statuses);

                    var childEnvironments = context.Environments
                        .Where(e => e.ParentId == environment.Id)
                        .ToList();
                    foreach (var child in childEnvironments)
                    {
                        child.ParentId = environment.ParentId;
                    }

                    context.Environments.Remove(environment);
                    context.SaveChanges();
                    transaction.Commit();
                    return true;
                });
            }
        }

        private static void MapToEnvironment(
            EnvironmentApiModel env,
            Environment e,
            bool isNewEnvironment = false,
            int maxTtlMinutes = EphemeralEnvironmentPolicy.MaxTtlMinutes,
            int defaultTtlMinutes = EphemeralEnvironmentPolicy.DefaultTtlMinutes,
            string? fallbackOwnerName = null,
            string? fallbackOwnerId = null)
        {
            bool isCreation = isNewEnvironment && e.Id == 0;
            if (((isCreation && env.IsEphemeral) || e.IsEphemeral) && env.EnvironmentIsProd)
            {
                throw new ArgumentException("Ephemeral environments cannot be marked as production (IsProd = true).");
            }

            e.Name = env.EnvironmentName;
            e.Secure = env.EnvironmentSecure;
            e.IsProd = env.EnvironmentIsProd;
            if (isCreation)
            {
                e.IsEphemeral = env.IsEphemeral;
                e.EnvironmentTier = env.EnvironmentTier;
                e.TemplateId = env.TemplateId;
                var nowUtc = DateTime.UtcNow;
                var maxExpiresUtc = nowUtc.AddMinutes(maxTtlMinutes);
                e.ExpiresAtUtc = env.IsEphemeral
                    ? (env.ExpiresAtUtc.HasValue && env.ExpiresAtUtc.Value > nowUtc
                        ? (env.ExpiresAtUtc.Value <= maxExpiresUtc ? env.ExpiresAtUtc.Value : maxExpiresUtc)
                        : nowUtc.AddMinutes(defaultTtlMinutes))
                    : env.ExpiresAtUtc;
                e.EphemeralState = env.EphemeralState;
            }

            if (env.Details != null)
            {
                e.Description = env.Details.Description;
                e.FileShare = env.Details.FileShare;
                e.LastUpdate = !string.IsNullOrEmpty(env.Details.LastUpdated)
                    ? DateTime.Parse(env.Details.LastUpdated)
                    : DateTime.Now;
                e.ThinClientServer = env.Details.ThinClient;
                e.RestoredFromBackup = env.Details.RestoredFromSourceDb;
                e.EnvNote = env.Details.Notes;
            }
            else
            {
                e.LastUpdate = DateTime.Now;
            }

            var ownerAccess = e.AccessControls.FirstOrDefault(ac => ac.Allow.HasAccessLevel(AccessLevel.Owner));

            // for new environment we have to add owner access control, for old env ownership is not changing via update method
            if (isNewEnvironment && ownerAccess == null)
            {
                var ownerId = !string.IsNullOrWhiteSpace(env.Details?.EnvironmentOwnerId)
                    ? env.Details.EnvironmentOwnerId
                    : fallbackOwnerId;
                var ownerName = !string.IsNullOrWhiteSpace(env.Details?.EnvironmentOwner)
                    ? env.Details.EnvironmentOwner
                    : fallbackOwnerName;

                // TODO: remove this together with supporting AD and Sids
                bool isSid = !string.IsNullOrEmpty(ownerId) &&
                    ownerId.StartsWith("S-1-5-");

                e.AccessControls.Add(new AccessControl
                {
                    ObjectId = e.ObjectId,
                    Name = ownerName,
                    Pid = isSid ? null : ownerId,
                    Sid = isSid ? ownerId : null,
                    Allow = (int)AccessLevel.Owner
                });
            }
        }

        private EnvironmentApiModel MapToEnvironmentApiModel(EnvironmentData ed)
        {
            if (ed.Environment == null)
                return null;

            return MapToEnvironmentApiModel(ed.Environment, ed.UserEditable, ed.IsOwner);
        }

        private static EnvironmentApiModel MapToParentEnvironmentApiModel(Environment? parentEnv)
        {
            if (parentEnv is null)
                return null;

            return new EnvironmentApiModel
            {
                EnvironmentName = parentEnv.Name,
                EnvironmentSecure = parentEnv.Secure,
                EnvironmentIsProd = parentEnv.IsProd,
                EnvironmentId = parentEnv.Id,
                IsEphemeral = parentEnv.IsEphemeral,
                EnvironmentTier = parentEnv.EnvironmentTier,
                TemplateId = parentEnv.TemplateId,
                ExpiresAtUtc = parentEnv.ExpiresAtUtc,
                EphemeralState = parentEnv.EphemeralState,
                ParentId = parentEnv.ParentId,
                IsParent = true,
                ParentEnvironment = MapToParentEnvironmentApiModel(parentEnv.ParentEnvironment)
            };
        }

        private static EnvironmentApiModel? MapToChildEnvironmentApiModel(Environment? childEnv)
        {
            if (childEnv is null)
                return null;

            return new EnvironmentApiModel
            {
                EnvironmentName = childEnv.Name,
                EnvironmentSecure = childEnv.Secure,
                EnvironmentIsProd = childEnv.IsProd,
                EnvironmentId = childEnv.Id,
                IsEphemeral = childEnv.IsEphemeral,
                EnvironmentTier = childEnv.EnvironmentTier,
                TemplateId = childEnv.TemplateId,
                ExpiresAtUtc = childEnv.ExpiresAtUtc,
                EphemeralState = childEnv.EphemeralState,
                ParentId = childEnv.ParentId,
                IsParent = childEnv.ChildEnvironments.Any(),
                ChildEnvironments = childEnv.ChildEnvironments.Select(MapToChildEnvironmentApiModel).ToList()
            };
        }

        public EnvironmentApiModel MapToEnvironmentApiModel(Environment env,
            bool userEditable, bool isOwner)
        {
            if (env == null)
                return null;

            var resEnv = MapToEnvironmentApiModel(env);
            resEnv.UserEditable = userEditable;
            resEnv.IsOwner = isOwner;

            return resEnv;
        }

        public EnvironmentApiModel MapToEnvironmentApiModel(Environment? env)
        {
            if (env is null)
                return null!;

            return new EnvironmentApiModel
            {
                EnvironmentName = env.Name,
                EnvironmentSecure = env.Secure,
                EnvironmentIsProd = env.IsProd,
                EnvironmentId = env.Id,
                IsEphemeral = env.IsEphemeral,
                EnvironmentTier = env.EnvironmentTier,
                TemplateId = env.TemplateId,
                ExpiresAtUtc = env.ExpiresAtUtc,
                EphemeralState = env.EphemeralState,
                Details = MapToEnvironmentDetailsApiModel(env),
                ParentId = env.ParentId,
                IsParent = env.ChildEnvironments.Any(),
                ParentEnvironment = MapToParentEnvironmentApiModel(env.ParentEnvironment),
                ChildEnvironments = env.ChildEnvironments.Select(MapToChildEnvironmentApiModel).ToList()
            };
        }

        public EnvironmentDetailsApiModel MapToEnvironmentDetailsApiModel(Environment details)
        {
            if (details == null)
                return null;

            AccessControl ownerAc = getOwnerAccessControl(details);

            return new EnvironmentDetailsApiModel
            {
                Description = details.Description,
                EnvironmentOwner = ownerAc?.Name,
                EnvironmentOwnerId = ownerAc?.Pid ?? ownerAc?.Sid,
                FileShare = details.FileShare,
                LastUpdated = details.LastUpdate.ToString(),
                ThinClient = details.ThinClientServer,
                RestoredFromSourceDb = details.RestoredFromBackup,
                Notes = details.EnvNote
            };
        }

        private AccessControl? getOwnerAccessControl(Environment env)
        {
            var ownerAc = env.AccessControls.FirstOrDefault(ac => ac.Allow.HasAccessLevel(AccessLevel.Owner));
            if (ownerAc == null)
                logger.LogWarning($"Owner access control was not found for Environment '{env.Name}', ObjecId:{env.ObjectId}. Check that code has Include(e => e.AccessControls) and Distinct() is not used upper in IQueryable for unnamed object containing Environment");
            return ownerAc;
        }

        public IEnumerable<EnvironmentApiModel> GetPossibleEnvironmentChildren(int id, IPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                var userSids = _claimsPrincipalReader.GetSidsForUser(user);

                var accessLevelRequired = AccessLevel.Write | AccessLevel.Owner;

                var allRelatedEnvs = context.Environments
                    .Include(e => e.AccessControls)
                    .Include(e => e.Projects)
                    .ThenInclude(p => p.Environments)
                    .Where(e => e.Id == id)
                    .SelectMany(e => e.Projects.SelectMany(p => p.Environments)) // Get all environments from all related projects
                    .Where(e => e.Id != id && e.ParentId == null && !e.ChildEnvironments.Any()); // Exclude the parent, children, and environments that already have children

                var filteredByAccessLevelEnvs = allRelatedEnvs
                    .Where(environment =>
                        !environment.AccessControls.Any(ac =>
                            (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid)) &&
                            ac.Deny != 0) &&
                        environment.AccessControls.Any(ac =>
                            (EF.Constant(userSids).Contains(ac.Sid) || ac.Pid != null && EF.Constant(userSids).Contains(ac.Pid)) &&
                            (ac.Allow & (int)accessLevelRequired) != 0));

                var mappedEnvironments = _rolePrivilegesChecker.IsAdmin(user) ? allRelatedEnvs.ToList() : filteredByAccessLevelEnvs.ToList();

                var envChain = context.GetFullEnvironmentChain(id);

                mappedEnvironments = mappedEnvironments.Where(e => !envChain.Any(ec => ec.Id == e.Id)).ToList().DistinctBy(e => e.Id).ToList(); // filter all envs already in chain

                var possibleChildren = mappedEnvironments.Select(MapToEnvironmentApiModel);
                return possibleChildren;
            }
        }

        public void SetParentForEnvironment(int? parentEnvId, int childEnvId, IPrincipal user)
        {
            using (var context = contextFactory.GetContext())
            {
                ExecuteSerializable(context, () =>
                {
                    var childEnv = EnvironmentUnifier.GetEnvironment(context, childEnvId);

                    if (childEnv is null)
                        throw new ArgumentException("Child environment not found.");

                    string username = _claimsPrincipalReader.GetUserFullDomainName(user);
                    if (parentEnvId.HasValue)
                    {
                        var envChain = context.GetFullEnvironmentChain(parentEnvId.Value);

                        var parentEnv = envChain.FirstOrDefault(e => e.Id == parentEnvId);
                        if (parentEnv is null)
                            throw new ArgumentException("Parent environment not found.");

                        if (EnvironmentUnifier.GetEnvironment(context, parentEnvId.Value)!.IsEphemeral)
                            throw new ArgumentException("Ephemeral environments cannot be used as a parent environment.");

                        if (childEnv.IsEphemeral && parentEnv.IsProd)
                            throw new ArgumentException("Ephemeral environments cannot use a Production environment as their parent.");

                        if (childEnv.ParentId == parentEnvId)
                        {
                            logger.LogDebug($"Environment {childEnv.Name} is already a child of {parentEnv.Name}");
                            return false;
                        }

                        if (envChain.FirstOrDefault(e => e.Id == childEnvId) is not null)
                        {
                            throw new ArgumentException($"Environment {childEnv.Name} is already in the chain of the environment {parentEnv.Name}.");
                        }

                        if (parentEnv.ParentId is not null)
                        {
                            throw new ArgumentException($"Not allowed to have more than 1 level of environment hierarchy. Environment {parentEnv.Name} is already a child ");
                        }

                        if (childEnv.ChildEnvironments?.Any() == true || context.Environments.Any(e => e.ParentId == childEnvId))
                        {
                            throw new ArgumentException($"Not allowed to have more than 1 level of environment hierarchy. Environment {childEnv.Name} cannot have both parent and children.");
                        }

                        childEnv.ParentId = parentEnvId;
                        EnvironmentHistoryPersistentSource.AddHistoryAction(childEnv, string.Empty,
                            string.Empty, username, "Attach Child Environment", "Attached as a child to parent environment " + parentEnv.Name, context);

                    }
                    else
                    {
                        if (!childEnv.ParentId.HasValue)
                        {
                            logger.LogDebug($"Environment {childEnv.Name} is not a child");
                            return false;
                        }

                        childEnv.ParentId = null;
                        EnvironmentHistoryPersistentSource.AddHistoryAction(childEnv, string.Empty,
                             string.Empty, username, "Detach Child Environment", "Child environment detached from its parent.", context);
                    }

                    context.SaveChanges();
                    return true;
                });
            }
        }

        public EnvironmentApiModel CloneEnvironment(CloneEnvironmentRequest request, ClaimsPrincipal user)
        {
            if (string.IsNullOrWhiteSpace(request.NewEnvironmentName))
            {
                throw new ArgumentException("NewEnvironmentName is required.");
            }

            using (var context = contextFactory.GetContext())
            {
                // Use execution strategy to handle retries with transactions
                var strategy = context.Database.CreateExecutionStrategy();
                return strategy.Execute(() =>
                {
                    using (var dbContextTransaction = context.Database.BeginTransaction())
                    {
                        // Get the source environment with all related data
                        var sourceEnv = context.Environments
                            .Include(e => e.AccessControls)
                            .Include(e => e.Servers)
                            .Include(e => e.Databases)
                            .Include(e => e.Projects)
                            .Include(e => e.Containers)
                            .Include(e => e.CloudResources)
                            .Include(e => e.ApiRegistrations)
                            .SingleOrDefault(e => e.Id == request.SourceEnvironmentId);

                        if (sourceEnv == null)
                        {
                            throw new ArgumentException($"Source environment with ID {request.SourceEnvironmentId} not found.");
                        }

                        var copiesInfrastructureMappings = request.CopyServerMappings ||
                                                           request.CopyDatabaseMappings ||
                                                           request.CopyContainerMappings ||
                                                           request.CopyCloudResourceMappings ||
                                                           request.CopyApiRegistrationMappings;
                        if (sourceEnv.IsProd && copiesInfrastructureMappings && !_rolePrivilegesChecker.IsAdmin(user))
                        {
                            throw new UnauthorizedAccessException(
                                "Only Admins can copy infrastructure mappings (servers, databases, containers, cloud resources, or API registrations) from a Production environment.");
                        }

                        // Check if target environment already exists
                        var existingEnv = EnvironmentUnifier.GetEnvironment(context, request.NewEnvironmentName);
                        if (existingEnv != null)
                        {
                            throw new ArgumentException($"Environment with name '{request.NewEnvironmentName}' already exists.");
                        }

                        // Create new environment
                        var newEnv = new Environment
                        {
                            ObjectId = Guid.NewGuid(),
                            Name = request.NewEnvironmentName,
                            Secure = sourceEnv.Secure,
                            IsProd = false, // Cloned environments should not be prod by default
                            Description = sourceEnv.Description,
                            FileShare = sourceEnv.FileShare,
                            ThinClientServer = sourceEnv.ThinClientServer,
                            RestoredFromBackup = sourceEnv.RestoredFromBackup,
                            EnvNote = $"Cloned from {sourceEnv.Name}",
                            LastUpdate = DateTime.Now,
                            ParentId = null // Cloned environment starts without a parent
                        };

                        context.Environments.Add(newEnv);
                        context.SaveChanges(); // Save to get the new environment ID

                        // Get user info with fallback if domain controller is unavailable
                        string username;
                        string userId;
                        string userDisplayName;
                        try
                        {
                            username = _claimsPrincipalReader.GetUserFullDomainName(user);
                            userId = _claimsPrincipalReader.GetUserId(user);
                            userDisplayName = _claimsPrincipalReader.GetUserLogin(user);
                        }
                        catch (Exception ex)
                        {
                            // Fallback to basic claim info if AD lookup fails
                            logger.LogWarning(ex, "Failed to get user info from domain controller, using fallback values");
                            username = user.Identity?.Name ?? "Unknown";
                            userId = user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "";
                            userDisplayName = user.Identity?.Name ?? "Unknown";
                        }

                        // Add owner access control for the user who created the clone
                        var ownerAccessControl = new AccessControl
                        {
                            ObjectId = newEnv.ObjectId,
                            Name = userDisplayName,
                            Pid = userId,
                            Allow = (int)AccessLevel.Owner
                        };
                        context.AccessControls.Add(ownerAccessControl);

                        // Copy access controls if requested (excluding owner, which is already set)
                        if (request.CopyAccessControls)
                        {
                            foreach (var ac in sourceEnv.AccessControls.Where(a => !a.Allow.HasAccessLevel(AccessLevel.Owner)))
                            {
                                var newAc = new AccessControl
                                {
                                    ObjectId = newEnv.ObjectId,
                                    Name = ac.Name,
                                    Sid = ac.Sid,
                                    Pid = ac.Pid,
                                    Allow = ac.Allow,
                                    Deny = ac.Deny
                                };
                                context.AccessControls.Add(newAc);
                            }
                        }

                        // Copy server mappings if requested
                        if (request.CopyServerMappings)
                        {
                            foreach (var server in sourceEnv.Servers)
                            {
                                newEnv.Servers.Add(server);
                            }
                        }

                        // Copy database mappings if requested
                        if (request.CopyDatabaseMappings)
                        {
                            foreach (var database in sourceEnv.Databases)
                            {
                                newEnv.Databases.Add(database);
                            }
                        }

                        // Copy project mappings if requested
                        if (request.CopyProjectMappings)
                        {
                            foreach (var project in sourceEnv.Projects)
                            {
                                newEnv.Projects.Add(project);
                            }
                        }

                        if (request.CopyContainerMappings)
                            foreach (var container in sourceEnv.Containers)
                                newEnv.Containers.Add(container);

                        if (request.CopyCloudResourceMappings)
                            foreach (var resource in sourceEnv.CloudResources)
                                newEnv.CloudResources.Add(resource);

                        if (request.CopyApiRegistrationMappings)
                            foreach (var registration in sourceEnv.ApiRegistrations)
                                newEnv.ApiRegistrations.Add(registration);

                        // Add history record
                        EnvironmentHistoryPersistentSource.AddHistoryAction(newEnv, string.Empty,
                            string.Empty, username, "Clone Environment",
                            $"Environment cloned from {sourceEnv.Name} (ID: {sourceEnv.Id})",
                            context);

                        context.SaveChanges();

                        // Copy property values if requested
                        if (request.CopyPropertyValues)
                        {
                            var canReadSourceSecrets = objectFilter.HasPrivilege(sourceEnv, user, AccessLevel.ReadSecrets);
                            CopyPropertyValues(context, sourceEnv.Name, request.NewEnvironmentName, username, canReadSourceSecrets);
                        }

                        context.SaveChanges();
                        dbContextTransaction.Commit();

                        // Return the new environment data directly to avoid AD lookups
                        return new EnvironmentApiModel
                        {
                            EnvironmentId = newEnv.Id,
                            EnvironmentName = newEnv.Name,
                            EnvironmentIsProd = newEnv.IsProd,
                            EnvironmentSecure = newEnv.Secure,
                            Details = new EnvironmentDetailsApiModel
                            {
                                Description = newEnv.Description,
                                FileShare = newEnv.FileShare,
                                ThinClient = newEnv.ThinClientServer,
                                RestoredFromSourceDb = newEnv.RestoredFromBackup,
                                Notes = newEnv.EnvNote,
                                LastUpdated = newEnv.LastUpdate?.ToString("o"),
                                EnvironmentOwner = userDisplayName,
                                EnvironmentOwnerId = userId
                            }
                        };
                    }
                });
            }
        }

        private void CopyPropertyValues(IDeploymentContext context, string sourceEnvName, string destEnvName, string username, bool canReadSourceSecrets)
        {
            // Get the environment property filter (ID = 1 is typically "environment")
            var envPropertyFilter = context.PropertyFilters.Find(1);
            if (envPropertyFilter == null)
            {
                logger.LogWarning("Environment property filter not found, skipping property value copy.");
                return;
            }

            // Get all property values for the source environment
            var sourcePropertyValues = context.PropertyValueFilters
                .Include(pvf => pvf.PropertyValue)
                .ThenInclude(pv => pv.Property)
                .Include(pvf => pvf.PropertyFilter)
                .Where(pvf => EF.Functions.Collate(pvf.Value, DeploymentContext.CaseInsensitiveCollation)
                    == EF.Functions.Collate(sourceEnvName, DeploymentContext.CaseInsensitiveCollation))
                .ToList();

            foreach (var sourcePvf in sourcePropertyValues)
            {
                if (sourcePvf.PropertyValue?.Property == null)
                {
                    continue;
                }

                if (sourcePvf.PropertyValue.Property.Secure && !canReadSourceSecrets)
                {
                    continue;
                }

                // Create a new property value with the same data
                var newPropertyValue = new PropertyValue
                {
                    Property = sourcePvf.PropertyValue.Property,
                    Value = sourcePvf.PropertyValue.Value
                };
                context.PropertyValues.Add(newPropertyValue);
                context.SaveChanges(); // Save to get the new ID

                // Create a new property value filter for the destination environment
                var newFilter = new PropertyValueFilter
                {
                    PropertyValue = newPropertyValue,
                    PropertyFilter = envPropertyFilter,
                    Value = destEnvName
                };
                context.PropertyValueFilters.Add(newFilter);

                // Add audit record
                var audit = new Audit
                {
                    PropertyId = sourcePvf.PropertyValue.Property.Id,
                    PropertyValueId = newPropertyValue.Id,
                    PropertyName = sourcePvf.PropertyValue.Property.Name,
                    EnvironmentName = destEnvName,
                    FromValue = string.Empty,
                    ToValue = newPropertyValue.Value,
                    UpdatedBy = username,
                    UpdatedDate = DateTime.Now,
                    Type = "Insert (Clone)"
                };
                context.Audits.Add(audit);
            }
        }

        public IEnumerable<EnvironmentApiModel> GetEphemeralEnvironments(int? projectId, IPrincipal? user)
        {
            return GetEphemeralEnvironments(projectId, null, user);
        }

        public IEnumerable<EnvironmentApiModel> GetEphemeralEnvironments(int? projectId = null, string? state = null, IPrincipal? user = null)
        {
            using (var context = contextFactory.GetContext())
            {
                var query = context.Environments
                    .Include(e => e.AccessControls)
                    .Include(e => e.Projects)
                    .Where(e => e.IsEphemeral);

                if (projectId.HasValue && projectId.Value > 0)
                {
                    query = query.Where(e => e.Projects.Any(p => p.Id == projectId.Value));
                }

                if (!string.IsNullOrWhiteSpace(state))
                {
                    query = query.Where(e => e.EphemeralState == state);
                }

                var environments = query
                    .OrderByDescending(e => e.Id)
                    .ToList();

                if (user is null)
                {
                    return environments
                        .Select(MapToEnvironmentApiModel)
                        .ToList();
                }

                var results = new List<EnvironmentApiModel>(environments.Count);
                foreach (var env in environments)
                {
                    var model = MapToEnvironmentApiModel(env);
                    if (TryPopulateUserPermissions(model, env, user))
                    {
                        results.Add(model);
                    }
                }

                return results;
            }
        }

        private static readonly string[] ActiveRequestStatuses =
        {
            DeploymentRequestStatus.Pending.ToString(),
            DeploymentRequestStatus.Running.ToString(),
            DeploymentRequestStatus.Requesting.ToString(),
            DeploymentRequestStatus.WaitingConfirmation.ToString(),
            DeploymentRequestStatus.Confirmed.ToString(),
            DeploymentRequestStatus.Paused.ToString(),
            DeploymentRequestStatus.Cancelling.ToString(),
            DeploymentRequestStatus.Restarting.ToString()
        };

        private static T ExecuteSerializable<T>(IDeploymentContext context, Func<T> operation)
        {
            if (context.Database is null)
            {
                return operation();
            }

            var strategy = context.Database.CreateExecutionStrategy();
            return strategy.Execute(() =>
            {
                context.ChangeTracker.Clear();
                using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);
                var result = operation();
                transaction.Commit();
                return result;
            });
        }

        private bool TryPopulateUserPermissions(EnvironmentApiModel model, Environment env, IPrincipal user)
        {
            var isAdmin = _rolePrivilegesChecker.IsAdmin(user);
            var userSids = _claimsPrincipalReader.GetSidsForUser(user) ?? new List<string>();
            var userId = user is ClaimsPrincipal cp ? _claimsPrincipalReader.GetUserId(cp) : null;

            var matchingControls = env.AccessControls
                .Where(ac =>
#pragma warning disable CS0618 // Backward compatibility with AD SIDs stored in AccessControl.Sid
                    (!string.IsNullOrEmpty(ac.Sid) && userSids.Contains(ac.Sid))
#pragma warning restore CS0618
                    || (ac.Pid != null && (userSids.Contains(ac.Pid) || ac.Pid == userId)))
                .ToList();

            var hasDeny = matchingControls.Any(ac => ac.Deny != 0);
            var isOwner = !hasDeny && matchingControls.Any(ac => ac.Allow.HasAccessLevel(AccessLevel.Owner));
            var isModify = !hasDeny && (matchingControls.Any(ac => (ac.Allow & (int)(AccessLevel.Write | AccessLevel.Owner)) != 0)
                || objectFilter.HasPrivilege(env, user, AccessLevel.Write | AccessLevel.Owner));
            var hasReadSecrets = !hasDeny && (matchingControls.Any(ac => ac.Allow.HasAccessLevel(AccessLevel.ReadSecrets))
                || objectFilter.HasPrivilege(env, user, AccessLevel.ReadSecrets));

            model.UserEditable = isAdmin || isOwner || isModify;
            model.IsOwner = isOwner;

            return isAdmin || isOwner || isModify || hasReadSecrets;
        }

        public IEnumerable<EnvironmentApiModel> GetExpiredEphemeralEnvironments(
            DateTime utcNow,
            bool allowReclaimStrandedTearingDown = false)
        {
            var strandedLeaseCutoffUtc = utcNow.AddMinutes(-2);
            using (var context = contextFactory.GetContext())
            {
                var expired = context.Environments
                    .Include(e => e.AccessControls)
                    .Where(e => e.IsEphemeral
                        && !e.IsProd
                        && e.ExpiresAtUtc != null
                        && e.ExpiresAtUtc <= utcNow
                        && (e.EphemeralState != EphemeralEnvironmentStates.TearingDown
                            || (allowReclaimStrandedTearingDown
                                && (e.LastUpdate == null || e.LastUpdate <= strandedLeaseCutoffUtc)))
                        && e.EphemeralState != EphemeralEnvironmentStates.TornDown
                        && e.EphemeralState != EphemeralEnvironmentStates.TeardownFailed)
                    .ToList();

                return expired.Select(MapToEnvironmentApiModel).ToList();
            }
        }

        public bool TryClaimExpiredEphemeralEnvironmentForTeardown(
            int environmentId,
            DateTime utcNow,
            bool allowReclaimStrandedTearingDown = false)
        {
            return TryClaimEphemeralEnvironmentForTeardown(
                environmentId,
                requireExpired: true,
                utcNow,
                out _,
                allowReclaimStrandedTearingDown);
        }

        public bool TryClaimEphemeralEnvironmentForTeardown(
            int environmentId,
            bool requireExpired,
            DateTime utcNow,
            out string? previousState,
            bool allowReclaimStrandedTearingDown = false,
            DateTime? claimExpiresAtUtc = null)
        {
            previousState = null;
            if (environmentId <= 0)
                return false;

            var strandedLeaseCutoffUtc = utcNow.AddMinutes(-2);
            using (var context = contextFactory.GetContext())
            {
                var strategy = context.Database.CreateExecutionStrategy();
                string? capturedPreviousState = null;
                var claimed = strategy.Execute(() =>
                {
                    context.ChangeTracker.Clear();
                    using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

                    var environment = context.Environments.SingleOrDefault(e =>
                        e.Id == environmentId
                        && e.IsEphemeral
                        && !e.IsProd
                        && (e.EphemeralState != EphemeralEnvironmentStates.TearingDown
                            || (allowReclaimStrandedTearingDown
                                && (e.LastUpdate == null || e.LastUpdate <= strandedLeaseCutoffUtc)))
                        && e.EphemeralState != EphemeralEnvironmentStates.TornDown);

                    if (environment is null)
                        return false;

                    if (string.Equals(environment.EphemeralState, EphemeralEnvironmentStates.TearingDown, StringComparison.OrdinalIgnoreCase) &&
                        context.DeploymentRequests != null &&
                        context.DeploymentRequests.Any(r =>
                            r.Environment == environment.Name &&
                            r.Status != null &&
                            ActiveRequestStatuses.Contains(r.Status)))
                    {
                        return false;
                    }

                    if (requireExpired
                        && (environment.ExpiresAtUtc == null
                            || environment.ExpiresAtUtc.Value > utcNow
                            || environment.EphemeralState == EphemeralEnvironmentStates.TeardownFailed))
                    {
                        return false;
                    }

                    capturedPreviousState = environment.EphemeralState;
                    environment.EphemeralState = EphemeralEnvironmentStates.TearingDown;
                    if (claimExpiresAtUtc.HasValue)
                    {
                        environment.ExpiresAtUtc = claimExpiresAtUtc.Value;
                    }
                    else if (!EphemeralTeardownSentinels.IsDeferredTeardownSentinel(environment.ExpiresAtUtc))
                    {
                        environment.ExpiresAtUtc = utcNow;
                    }
                    environment.LastUpdate = utcNow;
                    context.SaveChanges();
                    transaction.Commit();
                    return true;
                });

                previousState = capturedPreviousState;
                return claimed;
            }
        }

        public bool RenewEphemeralTeardownClaim(int environmentId, DateTime utcNow)
        {
            if (environmentId <= 0)
                return false;

            using (var context = contextFactory.GetContext())
            {
                var strategy = context.Database.CreateExecutionStrategy();
                return strategy.Execute(() =>
                {
                    context.ChangeTracker.Clear();
                    using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

                    var environment = context.Environments.SingleOrDefault(e =>
                        e.Id == environmentId
                        && e.IsEphemeral
                        && !e.IsProd
                        && e.EphemeralState == EphemeralEnvironmentStates.TearingDown);

                    if (environment is null)
                        return false;

                    environment.LastUpdate = utcNow;
                    context.SaveChanges();
                    transaction.Commit();
                    return true;
                });
            }
        }

        public bool TryTransitionEphemeralState(
            string environmentName,
            IReadOnlyCollection<string> allowedCurrentStates,
            string nextState,
            int? expectedEnvironmentId = null)
        {
            if (string.IsNullOrWhiteSpace(environmentName)
                || allowedCurrentStates is null
                || allowedCurrentStates.Count == 0
                || !EphemeralEnvironmentStates.IsValid(nextState))
            {
                return false;
            }

            using (var context = contextFactory.GetContext())
            {
                var strategy = context.Database.CreateExecutionStrategy();
                return strategy.Execute(() =>
                {
                    context.ChangeTracker.Clear();
                    using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

                    var environment = EnvironmentUnifier.GetEnvironment(context, environmentName);
                    if (environment is null || !environment.IsEphemeral || environment.IsProd ||
                        (expectedEnvironmentId.HasValue && environment.Id != expectedEnvironmentId.Value))
                    {
                        return false;
                    }

                    var currentState = environment.EphemeralState ?? string.Empty;
                    if (!allowedCurrentStates.Any(s => string.Equals(s, currentState, StringComparison.OrdinalIgnoreCase)))
                    {
                        return false;
                    }

                    environment.EphemeralState = nextState;
                    environment.LastUpdate = DateTime.UtcNow;
                    context.SaveChanges();
                    transaction.Commit();
                    return true;
                });
            }
        }

        public EnvironmentApiModel? UpdateEphemeralState(int environmentId, string ephemeralState, DateTime? expiresAtUtc = null)
        {
            if (environmentId <= 0)
                throw new ArgumentOutOfRangeException(nameof(environmentId), "EnvironmentId must be greater than zero.");

            if (!EphemeralEnvironmentStates.IsValid(ephemeralState))
                throw new ArgumentException($"Invalid ephemeral environment state '{ephemeralState}'.", nameof(ephemeralState));

            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetEnvironment(context, environmentId);
                if (environment is null)
                    return null;

                if (!environment.IsEphemeral)
                    throw new InvalidOperationException($"Environment '{environment.Name}' is not an ephemeral environment.");

                environment.EphemeralState = ephemeralState;
                if (expiresAtUtc.HasValue)
                {
                    environment.ExpiresAtUtc = expiresAtUtc.Value;
                }
                environment.LastUpdate = DateTime.UtcNow;

                context.SaveChanges();
                return MapToEnvironmentApiModel(environment);
            }
        }

        public EnvironmentApiModel? UpdateEphemeralState(string environmentName, string ephemeralState, DateTime? expiresAtUtc = null)
        {
            if (string.IsNullOrWhiteSpace(environmentName))
                throw new ArgumentException("EnvironmentName is required.", nameof(environmentName));

            if (!EphemeralEnvironmentStates.IsValid(ephemeralState))
                throw new ArgumentException($"Invalid ephemeral environment state '{ephemeralState}'.", nameof(ephemeralState));

            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetEnvironment(context, environmentName);
                if (environment is null)
                    return null;

                if (!environment.IsEphemeral)
                    throw new InvalidOperationException($"Environment '{environmentName}' is not an ephemeral environment.");

                environment.EphemeralState = ephemeralState;
                if (expiresAtUtc.HasValue)
                {
                    environment.ExpiresAtUtc = expiresAtUtc.Value;
                }
                environment.LastUpdate = DateTime.UtcNow;

                context.SaveChanges();
                return MapToEnvironmentApiModel(environment);
            }
        }

        public EnvironmentApiModel? ExtendEphemeralTtl(int environmentId, DateTime newExpiresAtUtc, int maxTtlMinutesCap = EphemeralEnvironmentPolicy.MaxTtlMinutes, IPrincipal? user = null)
        {
            if (environmentId <= 0)
                throw new ArgumentOutOfRangeException(nameof(environmentId), "EnvironmentId must be greater than zero.");

            using (var context = contextFactory.GetContext())
            {
                var environment = EnvironmentUnifier.GetEnvironment(context, environmentId);
                if (environment is null)
                    return null;

                return ExtendEphemeralTtl(environment.Name, newExpiresAtUtc, maxTtlMinutesCap, user, environmentId);
            }
        }

        public EnvironmentApiModel? ExtendEphemeralTtl(string environmentName, DateTime newExpiresAtUtc, int maxTtlMinutesCap, IPrincipal? user = null, int? expectedEnvironmentId = null, int? additionalMinutes = null)
        {
            if (string.IsNullOrWhiteSpace(environmentName))
                throw new ArgumentException("EnvironmentName is required.", nameof(environmentName));

            if (maxTtlMinutesCap <= 0)
                throw new ArgumentOutOfRangeException(nameof(maxTtlMinutesCap), "Max TTL minutes cap must be greater than zero.");

            var nowUtc = DateTime.UtcNow;
            if (newExpiresAtUtc <= nowUtc)
                throw new ArgumentException("New expiration time must be in the future.", nameof(newExpiresAtUtc));

            var maxAllowedUtc = nowUtc.AddMinutes(maxTtlMinutesCap).AddSeconds(5);
            if (newExpiresAtUtc > maxAllowedUtc)
                throw new ArgumentException($"Requested expiration exceeds the maximum TTL cap of {maxTtlMinutesCap} minutes.", nameof(newExpiresAtUtc));

            using (var context = contextFactory.GetContext())
            {
                var strategy = context.Database.CreateExecutionStrategy();
                return strategy.Execute(() =>
                {
                    context.ChangeTracker.Clear();
                    using var transaction = context.Database.BeginTransaction(IsolationLevel.Serializable);

                    var environment = EnvironmentUnifier.GetEnvironment(context, environmentName);
                    if (environment is null || (expectedEnvironmentId.HasValue && environment.Id != expectedEnvironmentId.Value))
                        return null;

                    if (!environment.IsEphemeral)
                        throw new InvalidOperationException($"Environment '{environmentName}' is not an ephemeral environment.");

                    if (environment.EphemeralState == EphemeralEnvironmentStates.TearingDown
                        || environment.EphemeralState == EphemeralEnvironmentStates.TornDown
                        || environment.EphemeralState == EphemeralEnvironmentStates.TeardownFailed)
                    {
                        throw new InvalidOperationException($"Cannot extend TTL for ephemeral environment '{environmentName}' in state '{environment.EphemeralState}'.");
                    }

                    var effectiveExpiresAtUtc = newExpiresAtUtc;
                    if (additionalMinutes is > 0 &&
                        environment.ExpiresAtUtc is { } currentExpiry &&
                        currentExpiry > nowUtc)
                    {
                        var recomputedExpiry = currentExpiry.AddMinutes(additionalMinutes.Value);
                        if (recomputedExpiry > maxAllowedUtc)
                        {
                            throw new ArgumentException($"Requested expiration exceeds the maximum TTL cap of {maxTtlMinutesCap} minutes.", nameof(newExpiresAtUtc));
                        }
                        if (recomputedExpiry > effectiveExpiresAtUtc)
                        {
                            effectiveExpiresAtUtc = recomputedExpiry;
                        }
                    }

                    if (environment.ExpiresAtUtc is { } existingExpiry && effectiveExpiresAtUtc <= existingExpiry)
                    {
                        throw new ArgumentException("New expiration time must be later than the current expiration time.", nameof(newExpiresAtUtc));
                    }

                    environment.ExpiresAtUtc = effectiveExpiresAtUtc;
                    environment.LastUpdate = nowUtc;

                    context.SaveChanges();
                    transaction.Commit();
                    var model = MapToEnvironmentApiModel(environment);
                    if (user is not null)
                    {
                        TryPopulateUserPermissions(model, environment, user);
                    }

                    return model;
                });
            }
        }
    }
}