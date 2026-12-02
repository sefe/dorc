using Dorc.ApiModel;
using Dorc.ApiModel.MonitorRunnerApi;
using Dorc.Core.VariableResolution;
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

        public VariableScopeOptionsResolver(IPropertiesPersistentSource propertiesPersistentSource,
            IServersPersistentSource serversPersistentSource,
            IDaemonsPersistentSource daemonsPersistentSource,
            IDatabasesPersistentSource databasesPersistentSource,
            IUserPermsPersistentSource userPermsPersistentSource,
            IContainersPersistentSource containersPersistentSource,
            ICloudResourcesPersistentSource cloudResourcesPersistentSource,
            IApiRegistrationsPersistentSource apiRegistrationsPersistentSource)
        {
            _userPermsPersistentSource = userPermsPersistentSource;
            _databasesPersistentSource = databasesPersistentSource;
            _daemonsPersistentSource = daemonsPersistentSource;
            _serversPersistentSource = serversPersistentSource;
            _propertiesPersistentSource = propertiesPersistentSource;
            _containersPersistentSource = containersPersistentSource;
            _cloudResourcesPersistentSource = cloudResourcesPersistentSource;
            _apiRegistrationsPersistentSource = apiRegistrationsPersistentSource;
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

            // Per-tag grouping: a database carrying several tags contributes to each
            // tag's variables; one carrying none contributes nothing (it used to throw
            // here).
            var dbTags = databaseApiModels
                .SelectMany(d => d.Tags ?? System.Array.Empty<string>())
                .Distinct(TagString.Comparer);

            foreach (var dbTag in dbTags)
            {
                var dbs = databaseApiModels.Where(d => TagString.HasTag(d.Tags, dbTag)).ToList();
                var propertyName = dbTag.Replace(" ", "_");

                if (dbs.Count == 1)
                {
                    var dbServerName = dbs.First().ServerName;
                    variableResolver.SetPropertyValue($"{PropertyValueScopeOptionsFixed.DbServer}{propertyName}",
                        new VariableValue { Value = dbServerName, Type = dbServerName.GetType() }
                    );
                }
                else
                {
                    var serverNames = dbs.Select(d => d.ServerName).ToArray();
                    variableResolver.SetPropertyValue($"{PropertyValueScopeOptionsFixed.DbServer}{propertyName}",
                        new VariableValue { Value = serverNames, Type = serverNames.GetType() }
                    );
                }

                if (dbs.Count == 1)
                {
                    var dbName = dbs.First().Name;
                    variableResolver.SetPropertyValue($"{PropertyValueScopeOptionsFixed.DbName}{propertyName}",
                        new VariableValue { Value = dbName, Type = dbName.GetType() }
                    );
                }
                else
                {
                    var dbNames = dbs.Select(d => d.Name).ToArray();
                    variableResolver.SetPropertyValue($"{PropertyValueScopeOptionsFixed.DbName}{propertyName}",
                        new VariableValue { Value = dbNames, Type = dbNames.GetType() }
                    );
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
            var tagWithNames = new Dictionary<string, List<string>>(TagString.Comparer);
            foreach (var item in taggedItems)
            {
                foreach (var tag in item.Tags)
                    if (tagWithNames.TryGetValue(tag, out var names))
                        names.Add(item.Name);
                    else
                        tagWithNames.Add(tag, new List<string> { item.Name });
            }

            var emittedKeys = new Dictionary<string, string>(TagString.Comparer);
            foreach (var tag in tagWithNames)
            {
                var tagName = tag.Key.Replace(" ", "_");
                if (emittedKeys.TryGetValue(tagName, out var conflictingTag))
                    throw new InvalidOperationException(
                        $"Tags '{conflictingTag}' and '{tag.Key}' both produce deployment variable '{prefix}{tagName}'. Rename one tag before deployment.");
                emittedKeys.Add(tagName, tag.Key);
                if (tag.Value.Count > 1)
                {
                    var names = tag.Value.ToArray();
                    variableResolver.SetPropertyValue($"{prefix}{tagName}",
                        new VariableValue { Value = names, Type = names.GetType() });
                }
                else
                    variableResolver.SetPropertyValue($"{prefix}{tagName}", tag.Value.Single());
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

        public void SetGlobalPropertyValues(IVariableResolver variableResolver, System.Security.Principal.IPrincipal user)
        {
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvironmentName, "Target environment name (select a Scope to preview)");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvironmentShortName, "Short environment code (e.g. DV01, QA02)");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.AllServers, "Array of server names attached to the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvironmentServers, "Server details & Windows services attached to the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EndurFileShare, "Environment file share path (from environment details)");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EndurConfigurationFile, "Endur configuration file path for the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EndurDatabaseName, "Database name tagged 'Endur' on the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EndurDatabaseServer, "Database server tagged 'Endur' on the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.ReportingDatabaseName, "Database name tagged 'Endur Reporting' on the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.ReportingDatabaseServer, "Database server tagged 'Endur Reporting' on the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.SsisPackageServer, "SSIS package server (database server tagged 'Endur Reporting')");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.ExternalDatabaseName, "Database name tagged 'Endur External' on the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.ExternalDatabaseServer, "Database server tagged 'Endur External' on the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.DatabasePermissions, "Database user & role permissions for the target environment");
            SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvOwnerEmails, "Environment owner email addresses (semicolon-delimited)");

            var servers = (_serversPersistentSource.GetServers(user) ?? Array.Empty<ServerApiModel>()).ToArray();
            AddGlobalTagSamples(
                variableResolver,
                PropertyValueScopeOptionsFixed.ServerNames,
                servers.Select(s => (s.Name, (IEnumerable<string>)(s.Tags ?? Array.Empty<string>()))));

            var databases = (_databasesPersistentSource.GetDatabases() ?? Array.Empty<DatabaseApiModel>()).ToArray();
            AddGlobalTagSamples(
                variableResolver,
                PropertyValueScopeOptionsFixed.DbServer,
                databases.Select(d => (d.ServerName, (IEnumerable<string>)(d.Tags ?? Array.Empty<string>()))));
            AddGlobalTagSamples(
                variableResolver,
                PropertyValueScopeOptionsFixed.DbName,
                databases.Select(d => (d.Name, (IEnumerable<string>)(d.Tags ?? Array.Empty<string>()))));

            var containers = (_containersPersistentSource.GetAll() ?? Array.Empty<ContainerApiModel>()).ToArray();
            if (containers.Length > 0)
            {
                SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvironmentContainers, "Container details attached to the target environment");
                AddGlobalTagSamples(
                    variableResolver,
                    PropertyValueScopeOptionsFixed.ContainerNames,
                    containers.Select(c => (c.Name, (IEnumerable<string>)TagString.Split(c.Tags))));
            }

            var cloudResources = (_cloudResourcesPersistentSource.GetAll() ?? Array.Empty<CloudResourceApiModel>()).ToArray();
            if (cloudResources.Length > 0)
            {
                SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvironmentCloudResources, "Cloud resource details attached to the target environment");
                AddGlobalTagSamples(
                    variableResolver,
                    PropertyValueScopeOptionsFixed.CloudResourceNames,
                    cloudResources.Select(c => (c.Name, (IEnumerable<string>)TagString.Split(c.Tags))));
            }

            var apiRegistrations = (_apiRegistrationsPersistentSource.GetAll() ?? Array.Empty<ApiRegistrationApiModel>()).ToArray();
            if (apiRegistrations.Length > 0)
            {
                SetLiteralScopeSample(variableResolver, PropertyValueScopeOptionsFixed.EnvironmentApiRegistrations, "API registration details attached to the target environment");
                AddGlobalTagSamples(
                    variableResolver,
                    PropertyValueScopeOptionsFixed.ApiRegistrationNames,
                    apiRegistrations.Select(a => (a.Name, (IEnumerable<string>)TagString.Split(a.Tags))));
            }
        }

        private static void SetLiteralScopeSample(IVariableResolver variableResolver, string key, string sampleText)
        {
            variableResolver.SetRequestSuppliedPropertyValue(key, sampleText);
        }

        private static void AddGlobalTagSamples(
            IVariableResolver variableResolver,
            string prefix,
            IEnumerable<(string? Name, IEnumerable<string> Tags)> taggedItems)
        {
            var byNormalizedToken = new Dictionary<string, string>(TagString.Comparer);
            var emittedKeys = new Dictionary<string, string>(TagString.Comparer);
            var collidedKeys = new HashSet<string>(TagString.Comparer);
            foreach (var (name, tags) in taggedItems)
            {
                if (string.IsNullOrWhiteSpace(name))
                    continue;

                foreach (var tag in tags)
                {
                    var normalizedTag = tag.Replace(" ", "_");
                    if (emittedKeys.TryGetValue(normalizedTag, out var conflictingTag) &&
                        !string.Equals(conflictingTag, tag, StringComparison.OrdinalIgnoreCase))
                    {
                        collidedKeys.Add(normalizedTag);
                        byNormalizedToken.Remove(normalizedTag);
                        continue;
                    }
                    if (collidedKeys.Contains(normalizedTag))
                        continue;

                    emittedKeys[normalizedTag] = tag;

                    if (!byNormalizedToken.ContainsKey(normalizedTag))
                    {
                        byNormalizedToken[normalizedTag] = name;
                    }
                }
            }

            foreach (var kvp in byNormalizedToken)
            {
                SetLiteralScopeSample(variableResolver, $"{prefix}{kvp.Key}", kvp.Value);
            }
        }
    }

}