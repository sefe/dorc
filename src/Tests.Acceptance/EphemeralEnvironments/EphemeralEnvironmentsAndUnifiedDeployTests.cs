using System.Net;
using System.Text.Json;
using Dorc.ApiModel;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using RestSharp;
using Tests.Acceptance.Support;
using static Tests.Acceptance.Support.AcceptanceProjectProvisioner;

namespace Tests.Acceptance.EphemeralEnvironments
{
    [Binding]
    public class EphemeralEnvironmentsAndUnifiedDeployTests
    {
        private bool _uiWalkthroughPassed;

        [Given("a synthetic ephemeral policy is configured for the synthetic project")]
        public void GivenASyntheticEphemeralPolicyIsConfigured()
        {
            AssertLiveEnvironmentEnabled();
        }

        [When("the user exercises the live Deploy ephemeral panel, Project Blueprints, Module Catalog, and Deployment Definitions pages in the browser")]
        public async Task WhenTheUserExercisesLiveUnifiedDeployAndEphemeralPages()
        {
            await ExerciseLiveUnifiedDeployAndEphemeralUiAsync();
            _uiWalkthroughPassed = true;
        }

        [Then("each page loads cleanly with expected controls and zero browser or notification errors")]
        public void ThenEachPageLoadsCleanly()
        {
            Assert.IsTrue(_uiWalkthroughPassed);
        }

        public async Task ExerciseLiveUnifiedDeployAndEphemeralUiAsync()
        {
            using var caller = new DorcApiClient();
            EnsureProvisioned(caller);

            var projectResp = caller.ExecuteRaw($"RefDataProjects/{Uri.EscapeDataString(LiveProjectName)}", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, projectResp.StatusCode, projectResp.Content);
            var project = DorcApiClient.Deserialize<ProjectApiModel>(projectResp.Content);
            Assert.IsNotNull(project);

            var childEnv = GetEnvironmentByName(caller, LiveChildEnvName);
            Assert.IsNotNull(childEnv);

            var tempPolicyName = $"DOrc_Live_Policy_{Guid.NewGuid():N}"[..28];
            int? createdPolicyId = null;

            try
            {
                var createPolicyResp = caller.ExecuteRaw("EphemeralEnvironments/templates", Method.Post, body: new EnvironmentTemplateApiModel
                {
                    ProjectId = project.ProjectId,
                    Name = tempPolicyName,
                    Description = "Synthetic acceptance policy for live UI verification",
                    DefaultTier = "ephemeral",
                    BaseEnvironmentId = childEnv.EnvironmentId,
                    DefaultTtlMinutes = 120,
                    MaxTtlMinutes = 480
                });
                Assert.IsTrue(
                    createPolicyResp.StatusCode == HttpStatusCode.OK || createPolicyResp.StatusCode == HttpStatusCode.Created,
                    $"POST /EphemeralEnvironments/templates failed: {createPolicyResp.StatusCode} {createPolicyResp.Content}");
                var createdPolicy = DorcApiClient.Deserialize<EnvironmentTemplateApiModel>(createPolicyResp.Content);
                Assert.IsNotNull(createdPolicy);
                Assert.IsGreaterThan(0, createdPolicy.Id);
                createdPolicyId = createdPolicy.Id;

                await using var browser = new LiveWebUiBrowserSession(caller);
                await browser.EnsureStartedAsync();

                // 1. Live /deploy?mode=ephemeral — inline ephemeral provisioning panel with live policy
                await browser.NavigateToRouteAsync($"/deploy?mode=ephemeral&projectId={project.ProjectId}", "page-deploy");
                var deployUiJson = await browser.Page.EvaluateAsync<string>(
                    $$"""
                    async () => {
                        const pageDeploy = document.querySelector('page-deploy');
                        if (!pageDeploy || !pageDeploy.shadowRoot) {
                            throw new Error('Could not locate <page-deploy>');
                        }

                        const deadline = Date.now() + 15000;
                        while (Date.now() < deadline && !pageDeploy.shadowRoot.querySelector('[data-testid="ephemeral-panel"]')) {
                            await new Promise(r => setTimeout(r, 150));
                        }
                        const panel = pageDeploy.shadowRoot.querySelector('[data-testid="ephemeral-panel"]');
                        if (!panel) {
                            throw new Error('Expected [data-testid="ephemeral-panel"] when navigating to /deploy?mode=ephemeral');
                        }

                        // Wait for policies/controls inside the ephemeral panel to populate
                        const controlDeadline = Date.now() + 15000;
                        while (
                            controlDeadline > Date.now() &&
                            (!pageDeploy.shadowRoot.querySelector('#provision-ephemeral-btn') ||
                                !pageDeploy.shadowRoot.querySelector('#ephemeral-policy'))
                        ) {
                            await new Promise(r => setTimeout(r, 150));
                        }

                        const hasTier = !!pageDeploy.shadowRoot.querySelector('#ephemeral-tier');
                        const hasTtl = !!pageDeploy.shadowRoot.querySelector('#ephemeral-ttl');
                        const hasCustomName = !!pageDeploy.shadowRoot.querySelector('#ephemeral-custom-name');
                        const hasProvisionBtn = !!pageDeploy.shadowRoot.querySelector('#provision-ephemeral-btn');
                        const policyCombo = pageDeploy.shadowRoot.querySelector('#ephemeral-policy');
                        const policyItems = Array.isArray(policyCombo?.items) ? policyCombo.items : [];
                        const hasCreatedPolicy = policyItems.some(p => p && p.Name === {{JsonSerializer.Serialize(tempPolicyName)}});
                        const errors = Array.from(pageDeploy.shadowRoot.querySelectorAll('error-notification')).length;

                        return JSON.stringify({
                            hasTier,
                            hasTtl,
                            hasCustomName,
                            hasProvisionBtn,
                            hasPolicyCombo: !!policyCombo,
                            hasCreatedPolicy,
                            errors
                        });
                    }
                    """);
                using (var doc = JsonDocument.Parse(deployUiJson))
                {
                    var r = doc.RootElement;
                    Assert.IsTrue(r.GetProperty("hasTier").GetBoolean(), $"Expected #ephemeral-tier in /deploy?mode=ephemeral: {deployUiJson}");
                    Assert.IsTrue(r.GetProperty("hasTtl").GetBoolean(), $"Expected #ephemeral-ttl in /deploy?mode=ephemeral: {deployUiJson}");
                    Assert.IsTrue(r.GetProperty("hasCustomName").GetBoolean(), $"Expected #ephemeral-custom-name in /deploy?mode=ephemeral: {deployUiJson}");
                    Assert.IsTrue(r.GetProperty("hasProvisionBtn").GetBoolean(), $"Expected #provision-ephemeral-btn in /deploy?mode=ephemeral: {deployUiJson}");
                    Assert.IsTrue(r.GetProperty("hasPolicyCombo").GetBoolean(), $"Expected #ephemeral-policy in /deploy?mode=ephemeral: {deployUiJson}");
                    Assert.IsTrue(r.GetProperty("hasCreatedPolicy").GetBoolean(), $"Expected synthetic policy '{tempPolicyName}' in #ephemeral-policy: {deployUiJson}");
                    Assert.AreEqual(0, r.GetProperty("errors").GetInt32(), $"Unexpected error notifications on /deploy?mode=ephemeral: {deployUiJson}");
                }

                // 2. Live /project-envs/{projectName}/blueprints — Project Ephemeral Policies UI
                await browser.NavigateToRouteAsync(
                    $"/project-envs/{Uri.EscapeDataString(LiveProjectName)}/blueprints",
                    "page-project-blueprints");
                var blueprintsText = await browser.Page.EvaluateAsync<string>(
                    $$"""
                    async () => {
                        const page = document.querySelector('page-project-blueprints');
                        if (!page || !page.shadowRoot) {
                            throw new Error('Could not locate <page-project-blueprints>');
                        }
                        const deadline = Date.now() + 15000;
                        while (Date.now() < deadline && !(page.shadowRoot.textContent || '').includes({{JsonSerializer.Serialize(tempPolicyName)}})) {
                            await new Promise(r => setTimeout(r, 200));
                        }
                        return page.shadowRoot.textContent || '';
                    }
                    """);
                StringAssert.Contains(
                    blueprintsText,
                    tempPolicyName,
                    $"Expected synthetic policy '{tempPolicyName}' to appear on /project-envs/{LiveProjectName}/blueprints.");

                // 3. Live /stock-modules redirect -> /module-catalog — Curated Terraform Module Catalog UI
                await browser.NavigateToRouteAsync("/stock-modules", "page-module-catalog");
                var catalogInfoJson = await browser.Page.EvaluateAsync<string>(
                    """
                    async () => {
                        const page = document.querySelector('page-module-catalog');
                        if (!page || !page.shadowRoot) {
                            throw new Error('Could not locate <page-module-catalog>');
                        }
                        const deadline = Date.now() + 15000;
                        while (Date.now() < deadline && !(page.shadowRoot.textContent || '').includes('service-bus')) {
                            await new Promise(r => setTimeout(r, 200));
                        }
                        return JSON.stringify({
                            pathname: window.location.pathname,
                            text: page.shadowRoot.textContent || ''
                        });
                    }
                    """);
                using (var doc = JsonDocument.Parse(catalogInfoJson))
                {
                    Assert.AreEqual("/module-catalog", doc.RootElement.GetProperty("pathname").GetString(), "Expected /stock-modules to redirect to /module-catalog.");
                    var text = doc.RootElement.GetProperty("text").GetString() ?? string.Empty;
                    StringAssert.Contains(text, "service-bus");
                    StringAssert.Contains(text, "kafka-topic");
                }

                // 4. Live /deployment-definitions — Unified Deployment Definitions UI
                await browser.NavigateToRouteAsync("/deployment-definitions", "page-deployment-definitions");
                var defsLoaded = await browser.Page.EvaluateAsync<bool>(
                    """
                    async () => {
                        const page = document.querySelector('page-deployment-definitions');
                        if (!page || !page.shadowRoot) {
                            throw new Error('Could not locate <page-deployment-definitions>');
                        }
                        await new Promise(r => setTimeout(r, 600));
                        const errors = page.shadowRoot.querySelectorAll('error-notification').length;
                        return errors === 0 && (page.shadowRoot.textContent || '').trim().length > 0;
                    }
                    """);
                Assert.IsTrue(defsLoaded, "Expected /deployment-definitions to load cleanly without error notifications.");

                Assert.AreEqual(
                    0,
                    browser.PageErrors.Count,
                    $"Unexpected browser page errors during UI acceptance walkthrough: {string.Join("; ", browser.PageErrors)}");
            }
            finally
            {
                if (createdPolicyId is int policyIdToDelete)
                {
                    caller.ExecuteRaw($"EphemeralEnvironments/templates/{policyIdToDelete}", Method.Delete);
                }
            }
        }
    }
}
