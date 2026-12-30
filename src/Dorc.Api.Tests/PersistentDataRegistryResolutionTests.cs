using Dorc.PersistentData;
using Dorc.PersistentData.Security;
using Dorc.PersistentData.Sources.Interfaces;
using Lamar;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;

namespace Dorc.Api.Tests
{
    /// <summary>
    /// DB-free R-6 gate (IS S-003): the API-side Lamar registry must resolve the new
    /// environment-component sources. DeploymentContextFactory only stores the
    /// connection string, so no database is touched.
    /// </summary>
    [TestClass]
    public class PersistentDataRegistryResolutionTests
    {
        [TestMethod]
        public void PersistentDataRegistry_ResolvesNewComponentSources()
        {
            using var container = new Container(new PersistentDataRegistry());

            Assert.IsNotNull(container.GetInstance<IContainersPersistentSource>());
            Assert.IsNotNull(container.GetInstance<ICloudResourcesPersistentSource>());
            Assert.IsNotNull(container.GetInstance<IApiRegistrationsPersistentSource>());
            Assert.IsNotNull(container.GetInstance<IContainerAuditPersistentSource>());
            Assert.IsNotNull(container.GetInstance<ICloudResourceAuditPersistentSource>());
            Assert.IsNotNull(container.GetInstance<IApiRegistrationAuditPersistentSource>());
            Assert.IsNotNull(container.GetInstance<IScriptScopeConfigValues>());
        }

        [TestMethod]
        [DataRow(true)]
        [DataRow(false)]
        public void PersistentDataRegistry_UsesHostIConfigurationForScriptScopeConfigValues(bool scalarOverride)
        {
            var settings = scalarOverride
                ? new Dictionary<string, string?>
                {
                    [ScriptScopeConfigValues.WithheldKeysSetting] = "EnvOverrideOne, EnvOverrideTwo"
                }
                : new Dictionary<string, string?>
                {
                    [$"{ScriptScopeConfigValues.WithheldKeysSetting}:0"] = "EnvOverrideOne",
                    [$"{ScriptScopeConfigValues.WithheldKeysSetting}:1"] = "EnvOverrideTwo"
                };
            var hostConfiguration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(settings)
                .Build();

            using var container = new Container(registry =>
            {
                registry.For<Microsoft.Extensions.Configuration.IConfiguration>().Use(hostConfiguration);
                registry.IncludeRegistry<PersistentDataRegistry>();
            });

            var resolved = container.GetInstance<IScriptScopeConfigValues>();

            Assert.IsTrue(resolved.IsWithheld("DORC_ProdDeployPassword"));
            Assert.IsTrue(resolved.IsWithheld("DORC_WebDeployPassword"));
            Assert.IsTrue(resolved.IsWithheld("DorcApiAccessPassword"));
            Assert.IsTrue(resolved.IsWithheld("EnvOverrideOne"));
            Assert.IsTrue(resolved.IsWithheld("EnvOverrideTwo"));
        }

        [TestMethod]
        [DataRow(null, typeof(Dorc.Core.Security.ConfigValueDeploymentCredentialSource))]
        [DataRow("false", typeof(Dorc.Core.Security.ConfigValueDeploymentCredentialSource))]
        [DataRow("true", typeof(Dorc.Core.Security.VaultDeploymentCredentialSource))]
        public void CoreAndPersistentDataRegistries_SelectDeploymentCredentialSourceFromHostIConfiguration(
            string? vaultFlag,
            Type expectedImplementation)
        {
            var values = new Dictionary<string, string?>();
            if (vaultFlag is not null)
            {
                values["AppSettings:DeploymentCredentialsFromVault"] = vaultFlag;
            }

            var hostConfiguration = new ConfigurationBuilder()
                .AddInMemoryCollection(values)
                .Build();

            using var container = new Container(registry =>
            {
                registry.AddLogging();
                registry.For<IConfiguration>().Use(hostConfiguration);
                registry.IncludeRegistry<PersistentDataRegistry>();
                registry.IncludeRegistry<Dorc.Core.Lamar.CoreRegistry>();
                registry.For<IPropertyEncryptor>().Use(NSubstitute.Substitute.For<IPropertyEncryptor>());
            });

            var source = container.GetInstance<Dorc.Core.Security.IDeploymentCredentialSource>();
            Assert.IsInstanceOfType(source, expectedImplementation);
        }

        [TestMethod]
        public void MetadataController_UsesInjectedConfigurationSettings_WithFallbacks()
        {
            var logger = Substitute.For<Microsoft.Extensions.Logging.ILogger<Dorc.Api.Controllers.MetadataController>>();
            var configSettings = Substitute.For<Dorc.Core.Configuration.IConfigurationSettings>();
            configSettings.GetEnvironment(false).Returns("DV 01");

            var controller = new Dorc.Api.Controllers.MetadataController(logger, configSettings);
            var result = controller.Get();
            var okResult = result as Microsoft.AspNetCore.Http.HttpResults.Ok<string>;

            Assert.IsInstanceOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<string>>(result);
            StringAssert.StartsWith(okResult!.Value, "DV 01 - ");

            var fallbackController = new Dorc.Api.Controllers.MetadataController(logger);
            var fallbackResult = fallbackController.Get();
            Assert.IsInstanceOfType<Microsoft.AspNetCore.Http.HttpResults.Ok<string>>(fallbackResult);
        }

        [TestMethod]
        public void OpenSearchDataRegistry_ResolvesFromHostConfigurationRoot()
        {
            var configRoot = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenSearchSettings:ConnectionUri"] = "http://localhost:9200",
                    ["OpenSearchSettings:UserName"] = "admin",
                    ["OpenSearchSettings:Password"] = "password",
                    ["OpenSearchSettings:DeploymentResultIndex"] = "dorc-test-index"
                })
                .Build();

            using var container = new Container(x =>
            {
                x.For<Microsoft.Extensions.Configuration.IConfigurationRoot>().Use(configRoot);
                x.For(typeof(Microsoft.Extensions.Logging.ILogger<>)).Use(typeof(Microsoft.Extensions.Logging.Abstractions.NullLogger<>));
                x.IncludeRegistry<Dorc.OpenSearchData.OpenSearchDataRegistry>();
            });

            Assert.IsNotNull(container.GetInstance<OpenSearch.Client.IOpenSearchClient>());
            Assert.IsNotNull(container.GetInstance<Dorc.OpenSearchData.Sources.Interfaces.IDeploymentLogService>());
        }
    }
}
