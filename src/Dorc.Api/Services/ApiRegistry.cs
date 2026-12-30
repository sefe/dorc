using Dorc.Api.Ephemeral;
using Dorc.Api.Interfaces;
using Dorc.Api.Properties;
using Dorc.Core;
using Dorc.Core.Account;
using Dorc.Core.BuildServer;
using Dorc.Core.Configuration;
using Dorc.Core.Interfaces;
using Dorc.Core.Terraform;
using Dorc.Terraform.Catalog;
using Lamar;
using System.DirectoryServices;
using System.Runtime.Versioning;

namespace Dorc.Api.Services
{
    [SupportedOSPlatform("windows")]
    public class ApiRegistry : ServiceRegistry
    {
        public ApiRegistry()
        {
            var configuration = new ConfigurationBuilder().AddJsonFile("appsettings.json").Build();
            var configSettings = new ConfigurationSettings(configuration);
            var domain = configSettings.GetConfigurationDomainNameIntra();

            For<IPropertyDefinitionEditor>().Use<PropertyDefinitionEditor>();
            For<IScopedPropertyValueEditor>().Use<ScopedPropertyValueEditor>();
                
            For<IRequestService>().Use<RequestService>();

            For<IDeployableBuildFactory>().Use<DeployableBuildFactory>();
            For<GitHubDeployableBuild>().Use<GitHubDeployableBuild>().Transient();
            For<Func<GitHubDeployableBuild>>().Use(ctx => () => ctx.GetInstance<GitHubDeployableBuild>());
            For<IDirectorySearchService>().Use(serviceContext =>
            {
                var directoryEntry = new DirectoryEntry();
                var directorySearcher = new DirectorySearcher(directoryEntry);
                return new ActiveDirectorySearchService(directorySearcher);
            }).Scoped();
            
            For<IDirectorySearcherFactory>().Use<DirectorySearcherFactory>().Singleton();
            For<IActiveDirectorySearcher>().Use(context =>
            {
                var factory = context.GetRequiredService<IDirectorySearcherFactory>();
                return factory.GetOAuthDirectorySearcher();
            }).Singleton();

            For<IUserGroupsReaderFactory>().Use<UserGroupReaderFactory>().Singleton();

            For<IFileSystemHelper>().Use<FileSystemHelper>();
            For<IGitHubHostValidator>().Use<GitHubHostValidator>().Singleton();
            For<IBuildServerClientFactory>().Use<BuildServerClientFactory>();
            For<IDeployableArtefactResolver>().Use<DeployableArtefactResolver>();
            For<ISqlUserPasswordReset>().Use<SqlUserPasswordReset>();
            For<IApiServices>().Use<ApiServices>();
            For<IManageUsers>().Use<ManageUsers>();
            For<IEnvironmentMapper>().Use<EnvironmentMapper>();
            For<IAccountExistenceChecker>().Use<AccountExistenceChecker>().Scoped();

            For<IDeploymentRequestDetailSerializer>().Use<DeploymentRequestDetailSerializer>().Singleton();
            For<IEphemeralTeardownPlanner>().Use<EphemeralTeardownPlanner>();
            For<IEphemeralRequestActivityReader>().Use<EphemeralRequestActivityReader>().Scoped();
            For<IParameterValidator>().Use<ParameterValidator>().Singleton();
            For<IEphemeralAccessAuthorizer>().Use<EphemeralAccessAuthorizer>();
            For<IEphemeralParameterResolver>().Use<EphemeralParameterResolver>();
            For<IEphemeralRequestSubmitter>().Use<EphemeralRequestSubmitter>();
            For<IEphemeralBlueprintStore>().Use<EphemeralBlueprintStore>();
            For<IEphemeralBlueprintPortability>().Use<EphemeralBlueprintPortability>();
            For<IEphemeralBlueprintCapture>().Use<EphemeralBlueprintCapture>();
            For<IEphemeralProvisionPlanBuilder>().Use<EphemeralProvisionPlanBuilder>();
            For<IEphemeralCatalogSchemaProvider>().Use<EphemeralCatalogSchemaProvider>();
            For<IEphemeralEnvironmentProvisioner>().Use<EphemeralEnvironmentProvisioner>();
            For<IEphemeralTeardownCoordinator>().Use<EphemeralTeardownCoordinator>();
            For<IEphemeralTtlCoordinator>().Use<EphemeralTtlCoordinator>();
            For<DeploymentPlans.IDeploymentPlanCoordinator>().Use<DeploymentPlans.DeploymentPlanCoordinator>();
        }
    }
}