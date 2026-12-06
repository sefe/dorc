using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.Interfaces;
using Dorc.Core.VariableResolution;
using Dorc.PersistentData;
using Dorc.PersistentData.Sources.Interfaces;

namespace Dorc.Core
{
    public class VariableScopeOptionsResolver : IVariableScopeOptionsResolver
    {
        private readonly IPropertiesPersistentSource _propertiesPersistentSource;
        private readonly IServersPersistentSource _serversPersistentSource;
        private readonly IDaemonsPersistentSource _daemonsPersistentSource;
        private readonly IDatabasesPersistentSource _databasesPersistentSource;
        private readonly IUserPermsPersistentSource _userPermsPersistentSource;
        private readonly IContainersPersistentSource _containersPersistentSource;
        private readonly ICloudResourcesPersistentSource _cloudResourcesPersistentSource;
        private readonly IApiRegistrationsPersistentSource _apiRegistrationsPersistentSource;
        private readonly IEnvironmentsPersistentSource? _environmentsPersistentSource;
        private readonly ISecurityPrivilegesChecker? _securityPrivilegesChecker;
        private readonly IRolePrivilegesChecker? _rolePrivilegesChecker;

        public VariableScopeOptionsResolver(IPropertiesPersistentSource propertiesPersistentSource,
            IServersPersistentSource serversPersistentSource,
            IDaemonsPersistentSource daemonsPersistentSource,
            IDatabasesPersistentSource databasesPersistentSource,
            IUserPermsPersistentSource userPermsPersistentSource,
            IContainersPersistentSource containersPersistentSource,
            ICloudResourcesPersistentSource cloudResourcesPersistentSource,
            IApiRegistrationsPersistentSource apiRegistrationsPersistentSource,
            IEnvironmentsPersistentSource? environmentsPersistentSource = null,
            ISecurityPrivilegesChecker? securityPrivilegesChecker = null,
            IRolePrivilegesChecker? rolePrivilegesChecker = null)
        {
            _userPermsPersistentSource = userPermsPersistentSource;
            _databasesPersistentSource = databasesPersistentSource;
            _daemonsPersistentSource = daemonsPersistentSource;
            _serversPersistentSource = serversPersistentSource;
            _propertiesPersistentSource = propertiesPersistentSource;
            _containersPersistentSource = containersPersistentSource;
            _cloudResourcesPersistentSource = cloudResourcesPersistentSource;
            _apiRegistrationsPersistentSource = apiRegistrationsPersistentSource;
            _environmentsPersistentSource = environmentsPersistentSource;
            _securityPrivilegesChecker = securityPrivilegesChecker;
            _rolePrivilegesChecker = rolePrivilegesChecker;
        }

        public void SetPropertyValues(IVariableResolver variableResolver, EnvironmentApiModel environment)
        {
            var databasesForEnvId = _databasesPersistentSource.GetDatabasesForEnvironmentName(environment.EnvironmentName);
            var serverApiModels = _serversPersistentSource.GetServersForEnvId(environment.EnvironmentId);

            var servers = new List<string>();

            var serversForEnvId = serverApiModels;
            var forEnvId = serversForEnvId as ServerApiModel[] ?? serversForEnvId.ToArray();
            foreach (var server in forEnvId)
            {
                servers.Add(server.Name);
                // Pre-existing shape: a variable named after the whole joined tag
                // string. Rejoined here so the name keeps that shape now tags are rows.
                //
                // It is NOT guaranteed byte-identical to the old column. Tags come back
                // in PK order (Tag ASC) rather than the order someone typed them, and
                // they are trimmed. A server whose column read 'web;appserv' now emits
                // 'appserv;web', and one reading 'appserv ' now emits 'appserv'. Deploy
                // scripts referencing those old names resolve nothing — the estate audit
                // is what says whether any such name is in use.
                //
                // Coalesced because Join renders an empty set as null — right for the
                // column, fatal here. The name becomes a key in a ConcurrentDictionary,
                // which throws on a null key, so one untagged server would abort
                // variable resolution for the whole environment. Untagged servers held
                // '' in the column before tags became rows, so '' is also the shape
                // that matches.
                variableResolver.SetPropertyValue(TagString.Join(server.Tags) ?? string.Empty, server.Name);
            }

            var environmentServers =
                forEnvId.Select(
                    s =>
                        new VariableValueServers
                        {
                            Name = s.Name,
                            OsName = s.OsName,
                            // Coalesced for the same reason as the variable name above, with
                            // a different failure if it is not: deploy scripts copy this into
                            // a System.Data.DataRow (see GetServersOfType in the install
                            // scripts), and PowerShell stores $null in a DataRow as DBNull.
                            // The next .Split(';') then dies with "[System.DBNull] does not
                            // contain a method named 'Split'". The delimited column fed this
                            // field '' for an untagged server, so '' is the payload contract.
                            Tags = JoinForPayload(s.Tags),
                            Services =
                                _daemonsPersistentSource.GetDaemonsForServer(s.ServerId).Select(svc => new VariableValueDaemons
                                { Name = svc.Name, DisplayName = svc.DisplayName, AccountName = svc.AccountName, ServiceType = svc.ServiceType })
                                    .ToArray()
                        }).ToArray();

            var serversArray = servers.ToArray();
            variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.AllServers, new VariableValue { Value = serversArray, Type = serversArray.GetType() });
            variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentServers,
                new VariableValue { Value = environmentServers, Type = environmentServers.GetType() });

            variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EndurFileShare, environment.Details.FileShare);

            variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EndurConfigurationFile,
                _propertiesPersistentSource.GetConfigurationFilePath(environment));
            var endurDatabase = _databasesPersistentSource.GetDatabaseByTag(environment, "Endur");
            if (endurDatabase != null)
            {
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EndurDatabaseName, endurDatabase.Name);
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EndurDatabaseServer, endurDatabase.ServerName);
            }

            var environmentShortName = endurDatabase != null
                ? endurDatabase.Name.Replace("END_DB_", string.Empty)
                : GetShortNameFromEnvironmentName(environment.EnvironmentName);
            variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentShortName, environmentShortName);

            var databaseApiModels = databasesForEnvId as DatabaseApiModel[] ?? databasesForEnvId.ToArray();
            var reportingDatabase = GetSingleDatabaseByTag(
                databaseApiModels,
                environment.EnvironmentName,
                "Endur Reporting",
                "'ReportingDatabaseName', 'ReportingDatabaseServer', and 'SsisPackageServer'");
            if (reportingDatabase != null)
            {
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.ReportingDatabaseName, reportingDatabase.Name);
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.ReportingDatabaseServer, reportingDatabase.ServerName);
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.SsisPackageServer, reportingDatabase.ServerName);
            }

            var externalDatabase = GetSingleDatabaseByTag(
                databaseApiModels,
                environment.EnvironmentName,
                "Endur External",
                "'ExternalDatabaseName' and 'ExternalDatabaseServer'");
            if (externalDatabase != null)
            {
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.ExternalDatabaseName, externalDatabase.Name);
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.ExternalDatabaseServer, externalDatabase.ServerName);
            }

            var databasePermissions = databaseApiModels
                .Select(GetDbPermission).ToArray();

            // Per-tag grouping with unified TagTokenNamer collision checking.
            foreach (var group in TagTokenNamer.GroupByNormalizedTag(
                         PropertyValueScopeOptionsFixed.DbServer,
                         databaseApiModels.Select(d => ((string?)d.ServerName, (IEnumerable<string>)(d.Tags ?? Array.Empty<string>()))),
                         throwOnCollision: true))
            {
                if (group.Values.Count == 1)
                {
                    var dbServerName = group.Values[0];
                    variableResolver.SetPropertyValue(group.TokenName,
                        new VariableValue { Value = dbServerName, Type = dbServerName.GetType() });
                }
                else
                {
                    var serverNames = group.Values.ToArray();
                    variableResolver.SetPropertyValue(group.TokenName,
                        new VariableValue { Value = serverNames, Type = serverNames.GetType() });
                }
            }

            foreach (var group in TagTokenNamer.GroupByNormalizedTag(
                         PropertyValueScopeOptionsFixed.DbName,
                         databaseApiModels.Select(d => ((string?)d.Name, (IEnumerable<string>)(d.Tags ?? Array.Empty<string>()))),
                         throwOnCollision: true))
            {
                if (group.Values.Count == 1)
                {
                    var dbName = group.Values[0];
                    variableResolver.SetPropertyValue(group.TokenName,
                        new VariableValue { Value = dbName, Type = dbName.GetType() });
                }
                else
                {
                    var dbNames = group.Values.ToArray();
                    variableResolver.SetPropertyValue(group.TokenName,
                        new VariableValue { Value = dbNames, Type = dbNames.GetType() });
                }
            }

            AddPropertiesForServerNamesByTag(variableResolver, forEnvId);

            variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.DatabasePermissions,
                new VariableValue { Value = databasePermissions, Type = databasePermissions.GetType() });

            var ownerEmails = environment.Details?.EnvironmentOwnerEmails;
            if (ownerEmails is { Count: > 0 })
            {
                var emailsArray = ownerEmails.ToArray();
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvOwnerEmails,
                    new VariableValue { Value = emailsArray, Type = emailsArray.GetType() });
            }

            AddEnvironmentComponentProperties(variableResolver, environment.EnvironmentId);
        }

        // Emission is conditional by design (HLPS env-details-component-tabs §5.7.3):
        // environments with no attached components produce exactly the pre-change
        // variable set, so the integration is inert when unused.
        private void AddEnvironmentComponentProperties(IVariableResolver variableResolver, int environmentId)
        {
            var containers = _containersPersistentSource.GetForEnvironmentId(environmentId).ToArray();
            if (containers.Length > 0)
            {
                var values = containers.Select(c => new VariableValueContainers
                {
                    Name = c.Name,
                    Image = c.Image,
                    Registry = c.Registry,
                    HostServerName = c.HostServerName,
                    Tags = c.Tags
                }).ToArray();
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentContainers,
                    new VariableValue { Value = values, Type = values.GetType() });
                AddPropertiesForNamesByTag(variableResolver, PropertyValueScopeOptionsFixed.ContainerNames,
                    containers.Select(c => (c.Name, (IEnumerable<string>)TagString.Split(c.Tags))));
            }

            var cloudResources = _cloudResourcesPersistentSource.GetForEnvironmentId(environmentId).ToArray();
            if (cloudResources.Length > 0)
            {
                var values = cloudResources.Select(c => new VariableValueCloudResources
                {
                    Name = c.Name,
                    Provider = c.Provider,
                    ResourceType = c.ResourceType,
                    ResourceIdentifier = c.ResourceIdentifier,
                    Subscription = c.Subscription,
                    Tags = c.Tags
                }).ToArray();
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentCloudResources,
                    new VariableValue { Value = values, Type = values.GetType() });
                AddPropertiesForNamesByTag(variableResolver, PropertyValueScopeOptionsFixed.CloudResourceNames,
                    cloudResources.Select(c => (c.Name, (IEnumerable<string>)TagString.Split(c.Tags))));
            }

            var apiRegistrations = _apiRegistrationsPersistentSource.GetForEnvironmentId(environmentId).ToArray();
            if (apiRegistrations.Length > 0)
            {
                var values = apiRegistrations.Select(a => new VariableValueApiRegistrations
                {
                    Name = a.Name,
                    BaseUrl = a.BaseUrl,
                    Version = a.Version,
                    HealthCheckUrl = a.HealthCheckUrl,
                    Tags = a.Tags
                }).ToArray();
                variableResolver.SetPropertyValue(PropertyValueScopeOptionsFixed.EnvironmentApiRegistrations,
                    new VariableValue { Value = values, Type = values.GetType() });
                AddPropertiesForNamesByTag(variableResolver, PropertyValueScopeOptionsFixed.ApiRegistrationNames,
                    apiRegistrations.Select(a => (a.Name, (IEnumerable<string>)TagString.Split(a.Tags))));
            }
        }

        private static DatabaseApiModel? GetSingleDatabaseByTag(
            IReadOnlyList<DatabaseApiModel> databases,
            string environmentName,
            string tag,
            string resolvedVariablesDescription)
        {
            var matches = databases.Where(d => TagString.HasTag(d.Tags, tag)).ToList();
            if (matches.Count == 0)
                return null;
            if (matches.Count == 1)
                return matches[0];

            var conflicting = string.Join(", ", matches.Select(d =>
                string.IsNullOrWhiteSpace(d.ServerName)
                    ? $"'{d.Name}'"
                    : $"'{d.Name}' on '{d.ServerName}'"));
            throw new InvalidOperationException(
                $"Environment '{environmentName}' has multiple databases tagged '{tag}' ({conflicting}), so {resolvedVariablesDescription} cannot be resolved. Ensure at most one database on the environment carries the '{tag}' tag.");
        }

        private VariableValueDbPerm GetDbPermission(DatabaseApiModel databaseApiModel)
        {
            return new VariableValueDbPerm
            {
                // JoinForPayload rather than Join: see the EnvironmentServers payload above.
                Database = new DatabaseDefinition { Name = databaseApiModel.Name, Tags = JoinForPayload(databaseApiModel.Tags) },
                Users = _userPermsPersistentSource.GetPermissions(databaseApiModel.Id)
                    .GroupBy(u => u.User, u => u.Role)
                    .Select(g => new DbUserRole(g.Key, g.ToArray()))
                    .ToArray()
            };
        }

        /// <summary>
        /// The delimited form for the deployment-variable payload. TagString.Join
        /// renders an empty set as null, which is the right shape for the deprecated
        /// column but not for anything handed to PowerShell: the delimited columns
        /// held '' for an untagged entity, so '' is what deploy scripts were written
        /// against, and a null here becomes DBNull the moment a script copies it into
        /// a DataRow.
        /// </summary>
        private static string JoinForPayload(IEnumerable<string> tags)
        {
            return TagString.Join(tags) ?? string.Empty;
        }

        private static void AddPropertiesForServerNamesByTag(IVariableResolver variableResolver, IEnumerable<ServerApiModel> serverApiModels)
        {
            AddPropertiesForNamesByTag(variableResolver, PropertyValueScopeOptionsFixed.ServerNames,
                serverApiModels.Select(s => (s.Name, (IEnumerable<string>)(s.Tags ?? Array.Empty<string>()))));
        }

        // Shared per-tag name-list emission for servers and environment components.
        // Deliberate semantics carried over from the original server-only code: spaces in
        // tag names become underscores, and a tag held by exactly one item emits a scalar
        // string while multiple items emit a string array. Items with no tags yield no
        // per-tag variable. Keyed with the tag comparer so 'Endur' and 'ENDUR' group
        // together, as they do in storage, rather than emitting two variables that
        // differ only in the casing of their name.
        private static void AddPropertiesForNamesByTag(IVariableResolver variableResolver, string prefix,
            IEnumerable<(string Name, IEnumerable<string> Tags)> taggedItems)
        {
            foreach (var group in TagTokenNamer.GroupByNormalizedTag(
                         prefix,
                         taggedItems.Select(i => ((string?)i.Name, i.Tags)),
                         throwOnCollision: true))
            {
                if (group.Values.Count > 1)
                {
                    var names = group.Values.ToArray();
                    variableResolver.SetPropertyValue(group.TokenName,
                        new VariableValue { Value = names, Type = names.GetType() });
                }
                else
                {
                    variableResolver.SetPropertyValue(group.TokenName, group.Values[0]);
                }
            }
        }

        internal static string GetShortNameFromEnvironmentName(string environmentName)
        {
            var parts = environmentName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return parts[^2] + parts[^1];

            parts = environmentName.Split('-', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2)
                return parts[^2] + parts[^1];

            return environmentName;
        }

        public IReadOnlyList<ScopeOptionDescriptorApiModel> GetGlobalScopeOptionDescriptors(System.Security.Principal.IPrincipal user)
        {
            return GetGlobalScopeOptionDescriptors(user, CancellationToken.None);
        }

        public IReadOnlyList<ScopeOptionDescriptorApiModel> GetGlobalScopeOptionDescriptors(
            System.Security.Principal.IPrincipal user,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var descriptors = new List<ScopeOptionDescriptorApiModel>
            {
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvironmentName, "Environment", "Target environment name (select a Scope to preview)"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvironmentShortName, "Environment", "Short environment code (e.g. DV01, QA02)"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.AllServers, "Servers", "Array of server names attached to the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvironmentServers, "Servers", "Server details & Windows services attached to the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EndurFileShare, "Environment", "Environment file share path (from environment details)"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EndurConfigurationFile, "Environment", "Endur configuration file path for the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EndurDatabaseName, "Databases", "Database name tagged 'Endur' on the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EndurDatabaseServer, "Databases", "Database server tagged 'Endur' on the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.ReportingDatabaseName, "Databases", "Database name tagged 'Endur Reporting' on the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.ReportingDatabaseServer, "Databases", "Database server tagged 'Endur Reporting' on the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.SsisPackageServer, "Databases", "SSIS package server (database server tagged 'Endur Reporting')"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.ExternalDatabaseName, "Databases", "Database name tagged 'Endur External' on the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.ExternalDatabaseServer, "Databases", "Database server tagged 'Endur External' on the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.DatabasePermissions, "Databases", "Database user & role permissions for the target environment"),
                BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvOwnerEmails, "Environment", "Environment owner email addresses (semicolon-delimited)")
            };

            var claimsPrincipal = user as System.Security.Claims.ClaimsPrincipal;
            var isAdmin = claimsPrincipal != null && (_rolePrivilegesChecker?.IsAdmin(claimsPrincipal) ?? false);
            var accessibleEnvironments = (_environmentsPersistentSource?.GetEnvironments(user) ?? Enumerable.Empty<EnvironmentApiModel>())
                .Where(env =>
                    isAdmin ||
                    env.UserEditable ||
                    env.IsOwner ||
                    (_securityPrivilegesChecker != null &&
                     claimsPrincipal != null &&
                     !string.IsNullOrWhiteSpace(env.EnvironmentName) &&
                     (_securityPrivilegesChecker.CanModifyEnvironment(claimsPrincipal, env.EnvironmentName) ||
                      _securityPrivilegesChecker.IsEnvironmentOwnerOrAdmin(claimsPrincipal, env.EnvironmentName) ||
                      _securityPrivilegesChecker.CanReadSecrets(claimsPrincipal, env.EnvironmentName))))
                .ToArray();

            if (_environmentsPersistentSource != null)
            {
                var serversByEnv = new List<ServerApiModel[]>(accessibleEnvironments.Length);
                foreach (var env in accessibleEnvironments)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    serversByEnv.Add((_serversPersistentSource.GetServersForEnvId(env.EnvironmentId) ?? Array.Empty<ServerApiModel>()).ToArray());
                }

                AddEnvScopedTagDescriptors(
                    descriptors,
                    PropertyValueScopeOptionsFixed.ServerNames,
                    "Servers",
                    serversByEnv.Select(srvs => srvs.Select(s => ((string?)s.Name, (IEnumerable<string>)(s.Tags ?? Array.Empty<string>())))));
            }
            else
            {
                var servers = (_serversPersistentSource.GetServers(user) ?? Array.Empty<ServerApiModel>()).ToArray();
                AddTagDescriptors(
                    descriptors,
                    PropertyValueScopeOptionsFixed.ServerNames,
                    "Servers",
                    servers.Select(s => ((string?)s.Name, (IEnumerable<string>)(s.Tags ?? Array.Empty<string>()))));
            }

            var databasesByEnv = new List<DatabaseApiModel[]>(accessibleEnvironments.Length);
            var containersByEnv = new List<ContainerApiModel[]>(accessibleEnvironments.Length);
            var cloudResourcesByEnv = new List<CloudResourceApiModel[]>(accessibleEnvironments.Length);
            var apiRegistrationsByEnv = new List<ApiRegistrationApiModel[]>(accessibleEnvironments.Length);

            foreach (var env in accessibleEnvironments)
            {
                cancellationToken.ThrowIfCancellationRequested();
                databasesByEnv.Add((_databasesPersistentSource.GetDatabasesForEnvId(env.EnvironmentId) ?? Array.Empty<DatabaseApiModel>()).ToArray());
                containersByEnv.Add((_containersPersistentSource.GetForEnvironmentId(env.EnvironmentId) ?? Array.Empty<ContainerApiModel>()).ToArray());
                cloudResourcesByEnv.Add((_cloudResourcesPersistentSource.GetForEnvironmentId(env.EnvironmentId) ?? Array.Empty<CloudResourceApiModel>()).ToArray());
                apiRegistrationsByEnv.Add((_apiRegistrationsPersistentSource.GetForEnvironmentId(env.EnvironmentId) ?? Array.Empty<ApiRegistrationApiModel>()).ToArray());
            }

            AddEnvScopedTagDescriptors(
                descriptors,
                PropertyValueScopeOptionsFixed.DbServer,
                "Databases",
                databasesByEnv.Select(dbs => dbs.Select(d => ((string?)d.ServerName, (IEnumerable<string>)(d.Tags ?? Array.Empty<string>())))));
            AddEnvScopedTagDescriptors(
                descriptors,
                PropertyValueScopeOptionsFixed.DbName,
                "Databases",
                databasesByEnv.Select(dbs => dbs.Select(d => ((string?)d.Name, (IEnumerable<string>)(d.Tags ?? Array.Empty<string>())))));

            if (containersByEnv.Any(c => c.Length > 0))
            {
                descriptors.Add(BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvironmentContainers, "Containers", "Container details attached to the target environment"));
                AddEnvScopedTagDescriptors(
                    descriptors,
                    PropertyValueScopeOptionsFixed.ContainerNames,
                    "Containers",
                    containersByEnv.Select(cs => cs.Select(c => ((string?)c.Name, (IEnumerable<string>)TagString.Split(c.Tags)))));
            }

            if (cloudResourcesByEnv.Any(c => c.Length > 0))
            {
                descriptors.Add(BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvironmentCloudResources, "CloudResources", "Cloud resource details attached to the target environment"));
                AddEnvScopedTagDescriptors(
                    descriptors,
                    PropertyValueScopeOptionsFixed.CloudResourceNames,
                    "CloudResources",
                    cloudResourcesByEnv.Select(cs => cs.Select(c => ((string?)c.Name, (IEnumerable<string>)TagString.Split(c.Tags)))));
            }

            if (apiRegistrationsByEnv.Any(a => a.Length > 0))
            {
                descriptors.Add(BuiltInDescriptor(PropertyValueScopeOptionsFixed.EnvironmentApiRegistrations, "ApiRegistrations", "API registration details attached to the target environment"));
                AddEnvScopedTagDescriptors(
                    descriptors,
                    PropertyValueScopeOptionsFixed.ApiRegistrationNames,
                    "ApiRegistrations",
                    apiRegistrationsByEnv.Select(apis => apis.Select(a => ((string?)a.Name, (IEnumerable<string>)TagString.Split(a.Tags)))));
            }

            return descriptors;
        }

        private static ScopeOptionDescriptorApiModel BuiltInDescriptor(string tokenName, string category, string description)
        {
            return new ScopeOptionDescriptorApiModel
            {
                TokenName = tokenName,
                ValueOption = $"${tokenName}$",
                Kind = ScopeOptionDescriptorKind.BuiltIn,
                Category = category,
                Description = description
            };
        }

        private static void AddTagDescriptors(
            List<ScopeOptionDescriptorApiModel> descriptors,
            string prefix,
            string category,
            IEnumerable<(string? Name, IEnumerable<string> Tags)> taggedItems)
        {
            foreach (var group in TagTokenNamer.GroupByNormalizedTag(prefix, taggedItems, throwOnCollision: false))
            {
                object? sampleValue = group.Values.Count switch
                {
                    0 => null,
                    1 => group.Values[0],
                    _ => group.Values.ToArray()
                };

                descriptors.Add(new ScopeOptionDescriptorApiModel
                {
                    TokenName = group.TokenName,
                    ValueOption = $"${group.TokenName}$",
                    Kind = ScopeOptionDescriptorKind.ComponentTag,
                    Category = category,
                    Description = group.CollisionDiagnostic ?? $"{category} tagged '{group.NormalizedTag}'",
                    SampleValue = sampleValue,
                    HasCollision = group.CollisionDiagnostic != null,
                    CollisionDiagnostic = group.CollisionDiagnostic
                });
            }
        }

        private static void AddEnvScopedTagDescriptors(
            List<ScopeOptionDescriptorApiModel> descriptors,
            string prefix,
            string category,
            IEnumerable<IEnumerable<(string? Name, IEnumerable<string> Tags)>> perEnvironmentItems)
        {
            var merged = new Dictionary<string, (string TokenName, string NormalizedTag, HashSet<string> Values, string? CollisionDiagnostic)>(
                StringComparer.OrdinalIgnoreCase);

            foreach (var envItems in perEnvironmentItems)
            {
                foreach (var group in TagTokenNamer.GroupByNormalizedTag(prefix, envItems, throwOnCollision: false))
                {
                    if (!merged.TryGetValue(group.TokenName, out var existing))
                    {
                        var values = new HashSet<string>(group.Values, StringComparer.OrdinalIgnoreCase);
                        merged[group.TokenName] = (group.TokenName, group.NormalizedTag, values, group.CollisionDiagnostic);
                        continue;
                    }

                    foreach (var v in group.Values)
                    {
                        existing.Values.Add(v);
                    }

                    if (existing.CollisionDiagnostic == null && group.CollisionDiagnostic != null)
                    {
                        merged[group.TokenName] = (existing.TokenName, existing.NormalizedTag, existing.Values, group.CollisionDiagnostic);
                    }
                }
            }

            foreach (var item in merged.Values)
            {
                object? sampleValue = item.Values.Count switch
                {
                    0 => null,
                    1 => item.Values.First(),
                    _ => item.Values.ToArray()
                };

                descriptors.Add(new ScopeOptionDescriptorApiModel
                {
                    TokenName = item.TokenName,
                    ValueOption = $"${item.TokenName}$",
                    Kind = ScopeOptionDescriptorKind.ComponentTag,
                    Category = category,
                    Description = item.CollisionDiagnostic ?? $"{category} tagged '{item.NormalizedTag}'",
                    SampleValue = sampleValue,
                    HasCollision = item.CollisionDiagnostic != null,
                    CollisionDiagnostic = item.CollisionDiagnostic
                });
            }
        }
    }

}