using System.Net;
using System.Text.Json;
using Dorc.ApiModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RestSharp;
using Tests.Acceptance.Support;
using static Tests.Acceptance.Support.AcceptanceProjectProvisioner;

namespace Tests.Acceptance.TerraformCatalogue
{
    [Binding]
    public class TerraformCatalogueConfigurationTests
    {
        private bool _terraformCatalogueExecuted;
        private bool _artifactFreeDeployUiExecuted;

        [Given("the stock Terraform module catalogue contains the service-bus and kafka-topic templates")]
        public void GivenTheStockTerraformModuleCatalogueContainsTemplates()
        {
            AssertLiveEnvironmentEnabled();
        }

        [When("the user instantiates a service-bus 1.0.0 component on the synthetic project and tests input validation, revision concurrency, and upgrade guards")]
        public void WhenTheUserInstantiatesAServiceBusComponentAndTestsValidationAndConcurrency()
        {
            GetAndConfigureTerraformTemplate_StockCatalogueResolutionAndOptimisticConcurrency_ValidatesManifestInputsAndRevision();
            _terraformCatalogueExecuted = true;
        }

        [Then("template resolution returns the project and environment parameters")]
        [Then("invalid input patterns and unconfirmed or same-version upgrades return 400 BadRequest while stale configuration revisions return 409 Conflict")]
        public void ThenTerraformCatalogueValidationAndConcurrencySucceed()
        {
            Assert.IsTrue(_terraformCatalogueExecuted);
        }

        public void GetAndConfigureTerraformTemplate_StockCatalogueResolutionAndOptimisticConcurrency_ValidatesManifestInputsAndRevision()
        {
            using var caller = new DorcApiClient();
            EnsureProvisioned(caller);

            var projectResp = caller.ExecuteRaw($"RefDataProjects/{Uri.EscapeDataString(LiveProjectName)}", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, projectResp.StatusCode, projectResp.Content);
            var project = DorcApiClient.Deserialize<ProjectApiModel>(projectResp.Content);
            Assert.IsNotNull(project);
            var childEnv = GetEnvironmentByName(caller, LiveChildEnvName);
            Assert.IsNotNull(childEnv);

            var templatesResp = caller.ExecuteRaw("Terraform/templates", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, templatesResp.StatusCode, templatesResp.Content);
            StringAssert.Contains(templatesResp.Content ?? string.Empty, "service-bus");
            StringAssert.Contains(templatesResp.Content ?? string.Empty, "kafka-topic");

            var detailResp = caller.ExecuteRaw("Terraform/templates/service-bus", Method.Get, new Dictionary<string, string>
            {
                ["version"] = "1.0.0"
            });
            Assert.AreEqual(HttpStatusCode.OK, detailResp.StatusCode, detailResp.Content);
            StringAssert.Contains(detailResp.Content ?? string.Empty, "namespace_name");
            StringAssert.Contains(detailResp.Content ?? string.Empty, "queue_name");

            var tempComponentName = $"DOrc_Live_TF_{Guid.NewGuid():N}"[..24];
            int? createdComponentId = null;
            try
            {
                var instantiateResp = caller.ExecuteRaw("Terraform/templates/service-bus/1.0.0/instantiate", Method.Post, body: new TerraformTemplateInstantiateRequestApiModel
                {
                    ProjectId = project.ProjectId,
                    ComponentName = tempComponentName
                });
                Assert.AreEqual(HttpStatusCode.OK, instantiateResp.StatusCode, $"Instantiate failed: {instantiateResp.Content}");
                var instantiated = DorcApiClient.Deserialize<TerraformTemplateInstantiateResponseApiModel>(instantiateResp.Content);
                Assert.IsNotNull(instantiated);
                Assert.IsNotNull(instantiated.Component);
                var componentId = instantiated.Component.ComponentId;
                Assert.IsTrue(componentId.HasValue, "Instantiated Terraform component ID should not be null.");
                var createdComponentIdValue = componentId.Value;
                createdComponentId = createdComponentIdValue;
                Assert.IsGreaterThan(0, createdComponentIdValue);

                var resolutionResp = caller.ExecuteRaw("Terraform/templates/service-bus/1.0.0/resolution", Method.Get, new Dictionary<string, string>
                {
                    ["projectId"] = project.ProjectId.ToString(),
                    ["environmentName"] = LiveChildEnvName,
                    ["componentId"] = createdComponentIdValue.ToString()
                });
                Assert.AreEqual(HttpStatusCode.OK, resolutionResp.StatusCode, resolutionResp.Content);
                var resolution = DorcApiClient.Deserialize<TerraformTemplateResolutionApiModel>(resolutionResp.Content);
                Assert.IsNotNull(resolution);
                Assert.AreEqual(LiveProjectName, resolution.ProjectName);
                Assert.AreEqual(LiveChildEnvName, resolution.EnvironmentName);
                Assert.IsNotEmpty(resolution.Parameters);

                var configQuery = new Dictionary<string, string>
                {
                    ["projectId"] = project.ProjectId.ToString(),
                    ["componentId"] = createdComponentIdValue.ToString(),
                    ["environmentName"] = LiveChildEnvName
                };
                var invalidConfigResp = caller.ExecuteRaw(
                    "Terraform/templates/service-bus/1.0.0/configuration",
                    Method.Put,
                    configQuery,
                    body: new SaveCatalogEnvironmentInputsApiModel
                    {
                        ExpectedRevision = resolution.SavedConfiguration?.Revision ?? 0,
                        Inputs = new Dictionary<string, string>
                        {
                            ["namespace_name"] = "bad!"
                        }
                    });
                Assert.AreEqual(
                    HttpStatusCode.BadRequest,
                    invalidConfigResp.StatusCode,
                    $"Expected 400 BadRequest for invalid namespace_name pattern, got {invalidConfigResp.StatusCode}: {invalidConfigResp.Content}");

                var staleConfigResp = caller.ExecuteRaw(
                    "Terraform/templates/service-bus/1.0.0/configuration",
                    Method.Put,
                    configQuery,
                    body: new SaveCatalogEnvironmentInputsApiModel
                    {
                        ExpectedRevision = 999999,
                        Inputs = new Dictionary<string, string>
                        {
                            ["namespace_name"] = "dorc-live-sb-valid01",
                            ["location"] = "westeurope"
                        }
                    });
                Assert.AreEqual(
                    HttpStatusCode.Conflict,
                    staleConfigResp.StatusCode,
                    $"Expected 409 Conflict for stale ExpectedRevision, got {staleConfigResp.StatusCode}: {staleConfigResp.Content}");

                // Verify GET /Terraform/templates/{name} and GET /Terraform/templates/{name}/{version}
                var latestTplResp = caller.ExecuteRaw("Terraform/templates/service-bus", Method.Get);
                Assert.AreEqual(HttpStatusCode.OK, latestTplResp.StatusCode, $"GET /Terraform/templates/service-bus failed: {latestTplResp.Content}");
                StringAssert.Contains(latestTplResp.Content ?? string.Empty, "service-bus");

                var versionedTplResp = caller.ExecuteRaw("Terraform/templates/service-bus/1.0.0", Method.Get);
                Assert.AreEqual(HttpStatusCode.OK, versionedTplResp.StatusCode, $"GET /Terraform/templates/service-bus/1.0.0 failed: {versionedTplResp.Content}");
                StringAssert.Contains(versionedTplResp.Content ?? string.Empty, "1.0.0");

                // Verify GET & POST /Terraform/components/{componentId}/upgrade/{name}/{version}?projectId={projectId}
                // Upgrading to the same version must return 400 BadRequest ("Choose a newer stable version of this module.")
                var upgradeSameVersionPreviewResp = caller.ExecuteRaw(
                    $"Terraform/components/{createdComponentIdValue}/upgrade/service-bus/1.0.0",
                    Method.Get,
                    new Dictionary<string, string> { ["projectId"] = project.ProjectId.ToString() });
                Assert.AreEqual(
                    HttpStatusCode.BadRequest,
                    upgradeSameVersionPreviewResp.StatusCode,
                    $"Expected 400 BadRequest when previewing upgrade to same version 1.0.0, got {upgradeSameVersionPreviewResp.StatusCode}: {upgradeSameVersionPreviewResp.Content}");

                var upgradeUnconfirmedResp = caller.ExecuteRaw(
                    $"Terraform/components/{createdComponentIdValue}/upgrade/service-bus/1.0.0",
                    Method.Post,
                    new Dictionary<string, string> { ["projectId"] = project.ProjectId.ToString() },
                    body: new CatalogUpgradeRequestApiModel
                    {
                        ConfirmImpact = false,
                        EnvironmentIds = new List<int> { childEnv.EnvironmentId },
                        ConfigurationRevisions = new Dictionary<string, long>()
                    });
                Assert.AreEqual(
                    HttpStatusCode.BadRequest,
                    upgradeUnconfirmedResp.StatusCode,
                    $"Expected 400 BadRequest when ConfirmImpact=false on POST /Terraform/components/.../upgrade, got {upgradeUnconfirmedResp.StatusCode}: {upgradeUnconfirmedResp.Content}");

                // Verify GET /Projects/{projectId}/terraform-state-backend-cutovers/preview?environmentId={envId}
                var cutoverPreviewResp = caller.ExecuteRaw(
                    $"Projects/{project.ProjectId}/terraform-state-backend-cutovers/preview",
                    Method.Get,
                    new Dictionary<string, string> { ["environmentId"] = childEnv.EnvironmentId.ToString() });
                Assert.IsTrue(
                    cutoverPreviewResp.StatusCode == HttpStatusCode.OK || cutoverPreviewResp.StatusCode == HttpStatusCode.BadRequest,
                    $"Unexpected status from terraform-state-backend-cutovers/preview: {cutoverPreviewResp.StatusCode} {cutoverPreviewResp.Content}");

                // Verify Terraform plan lifecycle endpoints guard against non-existent deploymentResultId
                var missingPlanResp = caller.ExecuteRaw("Terraform/plan/999999999", Method.Get);
                Assert.IsTrue(
                    missingPlanResp.StatusCode == HttpStatusCode.NotFound || missingPlanResp.StatusCode == HttpStatusCode.BadRequest,
                    $"Expected 404/400 for missing Terraform plan 999999999, got {missingPlanResp.StatusCode}");
                var missingInventoryResp = caller.ExecuteRaw("Terraform/plan/999999999/inventory", Method.Get);
                Assert.IsTrue(
                    missingInventoryResp.StatusCode == HttpStatusCode.NotFound || missingInventoryResp.StatusCode == HttpStatusCode.BadRequest,
                    $"Expected 404/400 for missing Terraform plan inventory 999999999, got {missingInventoryResp.StatusCode}");
            }
            finally
            {
                if (createdComponentId is int componentIdToDelete)
                {
                    var refResp = caller.ExecuteRaw($"RefData/{project.ProjectId}", Method.Get);
                    if (refResp.StatusCode == HttpStatusCode.OK)
                    {
                        var refData = DorcApiClient.Deserialize<RefDataApiModel>(refResp.Content);
                        if (refData?.Components != null)
                        {
                            refData.Components = refData.Components
                                .Where(c => c.ComponentId != componentIdToDelete &&
                                            !string.Equals(c.ComponentName, tempComponentName, StringComparison.OrdinalIgnoreCase))
                                .ToList();
                            caller.ExecuteRaw("RefData", Method.Put, body: refData);
                        }
                    }
                }
            }
        }

        [Given("an artifact-free catalog project with a non-matching build regex is provisioned")]
        public void GivenAnArtifactFreeCatalogProjectIsProvisioned()
        {
            AssertLiveEnvironmentEnabled();
        }

        [When("the user inspects its unified deployment catalog and selects the project on the live Deploy page")]
        public async Task WhenTheUserInspectsUnifiedCatalogAndSelectsProjectOnLiveDeployPage()
        {
            await VerifyArtifactFreeCatalogProjectOnLiveDeployPageAsync();
            _artifactFreeDeployUiExecuted = true;
        }

        [Then("the Deploy UI shows the target-mode toggle, suppresses build definition errors, and hides build dropdowns")]
        public void ThenDeployUiShowsTargetModeToggleAndSuppressesBuildDefinitionErrors()
        {
            Assert.IsTrue(_artifactFreeDeployUiExecuted);
        }

        public async Task VerifyArtifactFreeCatalogProjectOnLiveDeployPageAsync()
        {
            using var caller = new DorcApiClient();
            EnsureProvisioned(caller);

            var tempProjectName = $"DOrc_Live_ArtFree_{Guid.NewGuid():N}"[..28];
            var tempComponentName = $"DOrc_Live_Cat_{Guid.NewGuid():N}"[..24];
            ProjectApiModel? createdProject = null;

            try
            {
                var createProjResp = caller.ExecuteRaw("RefDataProjects", Method.Post, body: new ProjectApiModel
                {
                    ProjectName = tempProjectName,
                    ProjectDescription = "Synthetic acceptance project verifying artifact-free catalog UX on /deploy",
                    ArtefactsUrl = "https://dev.azure.com/sefe/DOrc",
                    ArtefactsSubPaths = "^dorc-nonexistent-build-regex-acceptance-test",
                    ArtefactsBuildRegex = "^dorc-nonexistent-build-regex-acceptance-test"
                });
                Assert.IsTrue(
                    createProjResp.StatusCode == HttpStatusCode.OK || createProjResp.StatusCode == HttpStatusCode.Created,
                    $"POST /RefDataProjects failed: {createProjResp.StatusCode} {createProjResp.Content}");
                createdProject = DorcApiClient.Deserialize<ProjectApiModel>(createProjResp.Content);
                Assert.IsNotNull(createdProject);
                Assert.IsGreaterThan(0, createdProject.ProjectId);

                var instantiateResp = caller.ExecuteRaw("Terraform/templates/service-bus/1.0.0/instantiate", Method.Post, body: new TerraformTemplateInstantiateRequestApiModel
                {
                    ProjectId = createdProject.ProjectId,
                    ComponentName = tempComponentName
                });
                Assert.AreEqual(HttpStatusCode.OK, instantiateResp.StatusCode, $"Instantiate failed: {instantiateResp.Content}");

                // 1. Verify GET /Request/Components returns ArtifactMode = ModuleVersion
                var compsResp = caller.ExecuteRaw("Request/Components", Method.Get, new Dictionary<string, string>
                {
                    ["projectId"] = createdProject.ProjectId.ToString()
                });
                Assert.AreEqual(HttpStatusCode.OK, compsResp.StatusCode, compsResp.Content);
                var comps = DorcApiClient.Deserialize<List<DeployComponentDto>>(compsResp.Content);
                Assert.IsNotNull(comps);
                var catalogComp = comps.SingleOrDefault(c => string.Equals(c.Name, tempComponentName, StringComparison.OrdinalIgnoreCase));
                Assert.IsNotNull(catalogComp, $"Expected component '{tempComponentName}' in GET /Request/Components.");
                Assert.AreEqual(DeploymentArtifactMode.ModuleVersion, catalogComp.ArtifactMode);

                // 2. Verify GET /DeploymentPlans/project/{id}/profiles returns unified catalog with RequiresBuildArtifact = false
                var profilesResp = caller.ExecuteRaw($"DeploymentPlans/project/{createdProject.ProjectId}/profiles", Method.Get);
                Assert.AreEqual(HttpStatusCode.OK, profilesResp.StatusCode, profilesResp.Content);
                var catalog = DorcApiClient.Deserialize<ProjectDeploymentCatalogApiModel>(profilesResp.Content);
                Assert.IsNotNull(catalog);
                Assert.IsTrue(
                    catalog.Steps.Any(s => string.Equals(s.ComponentName, tempComponentName, StringComparison.OrdinalIgnoreCase) && s.ArtifactMode == DeploymentArtifactMode.ModuleVersion),
                    "Unified deployment catalog should include the Catalog step with ArtifactMode=ModuleVersion.");
                Assert.IsTrue(
                    catalog.Profiles.Any(p => !p.RequiresBuildArtifact),
                    "Unified deployment catalog should advertise an artifact-free profile for a catalog-only project.");

                // 3. Verify live Deploy Web UI via Playwright
                await using var browser = new LiveWebUiBrowserSession(caller);
                await browser.EnsureStartedAsync();
                await browser.NavigateToRouteAsync("/deploy", "deploy-env");

                var uiCheckJson = await browser.Page.EvaluateAsync<string>(
                    $$"""
                    async () => {
                        const pageDeploy = document.querySelector('page-deploy');
                        if (!pageDeploy || !pageDeploy.shadowRoot) {
                            throw new Error('Could not locate <page-deploy> in live DOM');
                        }

                        const modeButtons = Array.from(pageDeploy.shadowRoot.querySelectorAll('.target-mode-btn'));
                        if (modeButtons.length !== 2) {
                            throw new Error('Expected 2 target-mode buttons, found ' + modeButtons.length);
                        }

                        // Toggle to New Ephemeral Environment and back
                        modeButtons[1].click();
                        await pageDeploy.updateComplete;
                        const ephemeralPanelVisible = !!pageDeploy.shadowRoot.querySelector('[data-testid="ephemeral-panel"]');
                        modeButtons[0].click();
                        await pageDeploy.updateComplete;

                        const deployEnv = pageDeploy.shadowRoot.querySelector('deploy-env');
                        if (!deployEnv || !deployEnv.shadowRoot) {
                            throw new Error('Could not locate <deploy-env> after toggling back to Existing Environment');
                        }

                        deployEnv.project = {
                            ProjectId: {{createdProject.ProjectId}},
                            ProjectName: {{JsonSerializer.Serialize(createdProject.ProjectName)}},
                            ArtefactsUrl: {{JsonSerializer.Serialize(createdProject.ArtefactsUrl)}},
                            ArtefactsSubPaths: {{JsonSerializer.Serialize(createdProject.ArtefactsSubPaths)}}
                        };
                        await deployEnv.updateComplete;

                        const deadline = Date.now() + 15000;
                        while (Date.now() < deadline && (deployEnv.componentsLoading || deployEnv.buildDefsLoading)) {
                            await new Promise(r => setTimeout(r, 150));
                        }
                        await new Promise(r => setTimeout(r, 400));
                        await deployEnv.updateComplete;

                        const notifications = Array.from(deployEnv.shadowRoot.querySelectorAll('error-notification'))
                            .map(n => n.getAttribute('errorMessage') || n.textContent || '');
                        const buildSection = deployEnv.shadowRoot.querySelector('.build-defs-section');
                        const buildSectionHidden = !!buildSection && buildSection.hidden === true;

                        return JSON.stringify({
                            ephemeralPanelVisible,
                            errorNotificationCount: notifications.length,
                            errorMessages: notifications,
                            buildSectionHidden
                        });
                    }
                    """);

                using var doc = JsonDocument.Parse(uiCheckJson);
                var root = doc.RootElement;
                Assert.IsTrue(root.GetProperty("ephemeralPanelVisible").GetBoolean(), "Toggling to New Ephemeral Environment should render the ephemeral panel.");
                Assert.AreEqual(
                    0,
                    root.GetProperty("errorNotificationCount").GetInt32(),
                    $"Expected zero error notifications on /deploy for artifact-free catalog project, got: {uiCheckJson}");
                Assert.IsTrue(
                    root.GetProperty("buildSectionHidden").GetBoolean(),
                    $"Expected .build-defs-section to be hidden for artifact-free catalog project, got: {uiCheckJson}");
            }
            finally
            {
                if (createdProject != null && createdProject.ProjectId > 0)
                {
                    caller.ExecuteRaw($"RefDataProjects/{createdProject.ProjectId}", Method.Delete);
                }
            }
        }
    }
}
