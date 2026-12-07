using Microsoft.EntityFrameworkCore;
using Lamar;
using Microsoft.Extensions.Configuration;
using Dorc.PersistentData.Sources.Interfaces;
using Dorc.PersistentData.Sources;
using Dorc.PersistentData.Repositories;
using Dorc.PersistentData.Contexts;
using Dorc.PersistentData.Security;

namespace Dorc.PersistentData
{
    public class PersistentDataRegistry : ServiceRegistry
    {
        public PersistentDataRegistry()
        {
            For<DeploymentContext>().Use<DeploymentContext>().Scoped();
            For<DbContext>().Use(_ => _.GetInstance<DeploymentContext>()).Scoped();
            For<IDeploymentContext>().Use(_ => _.GetInstance<DeploymentContext>()).Scoped();

            var configuration = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build();
            For<IDeploymentContextFactory>().Use(ctx =>
            {
                var configRoot = ctx.TryGetInstance<IConfigurationRoot>() ?? configuration;
                return new DeploymentContextFactory(configRoot.GetConnectionString("DOrcConnectionString"));
            });

            // Read the same way as the connection string above, preferring the host's
            // IConfigurationRoot when registered so tests and environment overrides apply.
            For<ISourceHostAllowList>().Use(ctx =>
            {
                var configRoot = ctx.TryGetInstance<IConfigurationRoot>() ?? configuration;
                return new SourceHostAllowList(configRoot);
            }).Singleton();

            For<IAccessControlPersistentSource>().Use<AccessControlPersistentSource>().Scoped();
            For<IAccountPersistentSource>().Use<AccountPersistentSource>().Scoped();
            For<IAdGroupPersistentSource>().Use<AdGroupPersistentSource>().Scoped();
            For<IAnalyticsPersistentSource>().Use<AnalyticsPersistentSource>().Scoped();
            For<IBundledRequestsPersistentSource>().Use<BundledRequestsPersistentSource>().Scoped();
            For<IComponentsPersistentSource>().Use<ComponentsPersistentSource>().Scoped();
            For<IConfigValuesPersistentSource>().Use<ConfigValuesPersistentSource>().Scoped();
            For<IDaemonsPersistentSource>().Use<DaemonsPersistentSource>().Scoped();
            For<IDaemonAuditPersistentSource>().Use<DaemonAuditPersistentSource>().Scoped();
            For<IContainersPersistentSource>().Use<ContainersPersistentSource>().Scoped();
            For<IContainerAuditPersistentSource>().Use<ContainerAuditPersistentSource>().Scoped();
            For<ICloudResourcesPersistentSource>().Use<CloudResourcesPersistentSource>().Scoped();
            For<ICloudResourceAuditPersistentSource>().Use<CloudResourceAuditPersistentSource>().Scoped();
            For<IApiRegistrationsPersistentSource>().Use<ApiRegistrationsPersistentSource>().Scoped();
            For<IApiRegistrationAuditPersistentSource>().Use<ApiRegistrationAuditPersistentSource>().Scoped();
            For<IDaemonObservationPersistentSource>().Use<DaemonObservationPersistentSource>().Scoped();
            For<IDatabasesAuditPersistentSource>().Use<DatabasesAuditPersistentSource>().Scoped();
            For<IServersAuditPersistentSource>().Use<ServersAuditPersistentSource>().Scoped();
            For<IDatabasesPersistentSource>().Use<DatabasesPersistentSource>().Scoped();
            For<IEnvironmentHistoryPersistentSource>().Use<EnvironmentHistoryPersistentSource>().Scoped();
            For<IEnvironmentTemplatesPersistentSource>().Use<EnvironmentTemplatesPersistentSource>().Scoped();
            For<IEnvironmentsPersistentSource>().Use<EnvironmentsPersistentSource>().Scoped();
            For<IManageProjectsPersistentSource>().Use<ManageProjectsPersistentSource>().Scoped();
            For<IPermissionsPersistentSource>().Use<PermissionsPersistentSource>().Scoped();
            For<IProjectsPersistentSource>().Use<ProjectsPersistentSource>().Scoped();
            For<IPropertiesPersistentSource>().Use<PropertiesPersistentSource>().Scoped();
            For<IPropertyValuesAuditPersistentSource>().Use<PropertyValuesAuditPersistentSource>().Scoped();
            For<IPropertyValuesAuditPersistentSource>().Use<PropertyValuesAuditPersistentSource>().Scoped();
            For<IScriptsAuditPersistentSource>().Use<ScriptsAuditPersistentSource>().Scoped();
            For<IPropertyValuesPersistentSource>().Use<PropertyValuesPersistentSource>().Ctor<bool>("filtersMustMatch").Is(false).Scoped();
            For<IRequestsPersistentSource>().Use<RequestsPersistentSource>().Scoped();
            For<IRequestsStatusPersistentSource>().Use<RequestsStatusPersistentSource>().Scoped();
            For<IScriptsPersistentSource>().Use<ScriptsPersistentSource>().Scoped();
            For<ISecureKeyPersistentDataSource>().Use<SecureKeyPersistentDataSource>().Singleton(); // no need to read secure key every time from db
            For<ISecurityObjectFilter>().Use<SecurityObjectFilter>().Scoped();
            For<IServersPersistentSource>().Use<ServersPersistentSource>().Scoped();
            For<ISqlPortsPersistentSource>().Use<SqlPortsPersistentSource>().Scoped();
            For<IUserPermsPersistentSource>().Use<UserPermsPersistentSource>().Scoped();
            For<IUsersPersistentSource>().Use<UsersPersistentSource>().Scoped();
        }
    }
}
