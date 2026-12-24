using System.Net;
using System.Text.Json;
using Dorc.ApiModel;
using Microsoft.Playwright;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Reqnroll;
using RestSharp;
using Tests.Acceptance.Support;

namespace Tests.Acceptance.VariableResolutionAndAuthoring
{
    [Binding]
    public sealed class VariableResolutionAndAuthoringTests
    {
        private readonly ScenarioContext _scenarioContext;

        public VariableResolutionAndAuthoringTests(ScenarioContext scenarioContext)
        {
            _scenarioContext = scenarioContext;
        }

        [When(@"I exercise dollar IntelliSense, fn preview, dollar lint, and Where Used across the live Variables and Environment Variables Web UI")]
        public async Task WhenIExerciseVariablesAndEnvironmentVariablesUi()
        {
            using var caller = new DorcApiClient();
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var baseVarName = $"DOrc_Live_VarRes_Base_{suffix}";
            var dependentVarName = $"DOrc_Live_VarRes_Dep_{suffix}";
            var secretVarName = $"DOrc_Live_VarRes_Secret_{suffix}";
            var fnVarName = $"DOrc_Live_VarRes_Fn_{suffix}";
            var draftAuthoringVarName = $"DOrc_Live_VarRes_Draft_{suffix}";
            var parentBaseValue = $"ParentBase_{suffix}";
            var childBaseValue = $"ChildBase_{suffix}";
            var secretCleartext = $"SuperSecret_{suffix}_NeverLeak";

            try
            {
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, baseVarName, secure: false);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, dependentVarName, secure: false);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, secretVarName, secure: true);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, fnVarName, secure: false);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, draftAuthoringVarName, secure: false);

                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, baseVarName, secure: false, AcceptanceProjectProvisioner.LiveParentEnvName, parentBaseValue);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, baseVarName, secure: false, AcceptanceProjectProvisioner.LiveChildEnvName, childBaseValue);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, dependentVarName, secure: false, AcceptanceProjectProvisioner.LiveChildEnvName, $"prefix-${baseVarName}$-suffix");
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, secretVarName, secure: true, AcceptanceProjectProvisioner.LiveChildEnvName, secretCleartext);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, fnVarName, secure: false, AcceptanceProjectProvisioner.LiveChildEnvName, $"fn: \"OUT:\" + \"${baseVarName}$\".ToUpper()");

                await using var browser = new LiveWebUiBrowserSession(caller);
                await browser.EnsureStartedAsync();

                // 1. /variables (<page-variables>)
                await browser.NavigateToRouteAsync("/variables", "page-variables");

                // Select baseVarName in #variables combo and verify #grid loads scoped values
                await browser.Page.EvaluateAsync(
                    $$"""
                    async () => {
                        const pageVars = document.querySelector('page-variables');
                        if (!pageVars?.shadowRoot) throw new Error('Could not locate <page-variables>');

                        const deadline = Date.now() + 20000;
                        while (Date.now() < deadline && (!Array.isArray(pageVars.variables) || pageVars.variables.length === 0)) {
                            await new Promise(r => setTimeout(r, 150));
                        }

                        const combo = pageVars.shadowRoot.querySelector('vaadin-combo-box#variables');
                        if (!combo) throw new Error('Could not locate vaadin-combo-box#variables');
                        combo.value = {{JsonSerializer.Serialize(baseVarName)}};
                        combo.dispatchEvent(new CustomEvent('value-changed', {
                            detail: { value: {{JsonSerializer.Serialize(baseVarName)}} },
                            bubbles: true,
                            composed: true
                        }));
                    }
                    """);

                // Wait for <variable-value-controls> inside vaadin-grid#grid and click #where-used
                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        """
                        () => {
                            const pageVars = document.querySelector('page-variables');
                            const grid = pageVars?.shadowRoot?.querySelector('vaadin-grid#grid');
                            const controls = grid?.querySelectorAll('variable-value-controls') ?? [];
                            return controls.length > 0;
                        }
                        """),
                    $"Expected <page-variables> grid to render <variable-value-controls> for '{baseVarName}'.");

                var whereUsedResult = await browser.Page.EvaluateAsync<string>(
                    $$"""
                    async () => {
                        const pageVars = document.querySelector('page-variables');
                        const grid = pageVars?.shadowRoot?.querySelector('vaadin-grid#grid');
                        const controls = Array.from(grid?.querySelectorAll('variable-value-controls') ?? []);
                        const target = controls.find(c =>
                            (c.value?.PropertyValueFilter ?? '').toLowerCase() === {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}}.toLowerCase()
                        ) ?? controls[0];
                        if (!target?.shadowRoot) throw new Error('Could not locate <variable-value-controls>');

                        const btn = target.shadowRoot.querySelector('vaadin-button#where-used');
                        if (!btn) throw new Error('Could not locate vaadin-button#where-used');
                        btn.click();

                        const deadline = Date.now() + 15000;
                        while (Date.now() < deadline) {
                            const badge = target.shadowRoot.querySelector('.where-used-badge.has-dependents');
                            if (badge) {
                                return JSON.stringify({
                                    badgeText: (badge.textContent ?? '').trim(),
                                    title: badge.getAttribute('title') ?? ''
                                });
                            }
                            await new Promise(r => setTimeout(r, 150));
                        }
                        throw new Error('Timed out waiting for .where-used-badge.has-dependents after clicking #where-used');
                    }
                    """);

                StringAssert.Contains(
                    whereUsedResult,
                    dependentVarName,
                    $"Expected Where Used tooltip/badge to reference '{dependentVarName}'. Actual: {whereUsedResult}");

                // Switch to draftAuthoringVarName (no existing scope values so LiveChildEnvName is selectable in #envScope) and open $x$ Token Explorer
                var explorerSummary = await browser.Page.EvaluateAsync<string>(
                    $$"""
                    async () => {
                        const pageVars = document.querySelector('page-variables');
                        const root = pageVars?.shadowRoot;
                        if (!root) throw new Error('Missing <page-variables> shadowRoot');

                        const varCombo = root.querySelector('vaadin-combo-box#variables');
                        if (!varCombo) throw new Error('Missing vaadin-combo-box#variables');
                        varCombo.value = {{JsonSerializer.Serialize(draftAuthoringVarName)}};
                        varCombo.dispatchEvent(new CustomEvent('value-changed', {
                            detail: { value: {{JsonSerializer.Serialize(draftAuthoringVarName)}} },
                            bubbles: true,
                            composed: true
                        }));
                        await pageVars.updateComplete;

                        const envCombo = root.querySelector('vaadin-combo-box#envScope');
                        if (!envCombo) throw new Error('Missing vaadin-combo-box#envScope');
                        const envDeadline = Date.now() + 15000;
                        while (Date.now() < envDeadline && !Array.isArray(envCombo.items)) {
                            await new Promise(r => setTimeout(r, 100));
                        }
                        while (Date.now() < envDeadline && !envCombo.items.includes({{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}})) {
                            await new Promise(r => setTimeout(r, 100));
                        }
                        envCombo.value = {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}};
                        envCombo.dispatchEvent(new CustomEvent('value-changed', {
                            detail: { value: {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}} },
                            bubbles: true,
                            composed: true
                        }));
                        await pageVars.updateComplete;

                        const exploreBtn = root.querySelector('button#exploreDollarTokensBtn');
                        if (!exploreBtn) throw new Error('Missing button#exploreDollarTokensBtn');
                        exploreBtn.click();
                        await pageVars.updateComplete;

                        const deadline = Date.now() + 15000;
                        while (Date.now() < deadline) {
                            const popover = root.querySelector('#dollarTokenIntellisensePopover');
                            const items = popover?.querySelectorAll('.token-intellisense-item') ?? [];
                            if (popover && items.length > 0) {
                                const searchInput = popover.querySelector('.token-intellisense-search');
                                if (searchInput) {
                                    searchInput.value = 'fn:';
                                    searchInput.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
                                    await pageVars.updateComplete;
                                }
                                const fnBanner = popover.querySelector('.fn-capability-banner');
                                const result = JSON.stringify({
                                    itemCount: items.length,
                                    fnBannerText: (fnBanner?.textContent ?? '').trim()
                                });
                                // Close popover
                                exploreBtn.click();
                                await pageVars.updateComplete;
                                return result;
                            }
                            await new Promise(r => setTimeout(r, 150));
                        }
                        throw new Error('Timed out waiting for #dollarTokenIntellisensePopover items on <page-variables>');
                    }
                    """);

                StringAssert.Contains(
                    explorerSummary,
                    "fn:",
                    $"Expected #dollarTokenIntellisensePopover to render .fn-capability-banner for fn: query. Actual: {explorerSummary}");

                // Exercise live segment strip for $BaseVar$-$$-$SecretVar$
                await SetVaadinTextFieldValueAsync(
                    browser.Page,
                    "document.querySelector('page-variables')?.shadowRoot?.querySelector('vaadin-text-field#newVariableValue')",
                    $"${baseVarName}$-$$-${secretVarName}$");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const strip = document.querySelector('page-variables')?.shadowRoot?.querySelector('#dollarTokenSegmentStrip');
                            if (!strip) return false;
                            const hasResolved = strip.querySelector('.dollar-token-pill--resolved') !== null;
                            const hasEscaped = strip.querySelector('.dollar-token-pill--escaped') !== null;
                            const hasMasked = strip.querySelector('.dollar-token-pill--masked') !== null;
                            const resolvedText = strip.querySelector('.dollar-segment-resolved')?.textContent ?? '';
                            return hasResolved && hasEscaped && hasMasked && resolvedText.includes({{JsonSerializer.Serialize(childBaseValue)}});
                        }
                        """),
                    $"Expected #dollarTokenSegmentStrip on <page-variables> to show resolved '{childBaseValue}', escaped '$$', and masked secret pill.");

                var variablesDomText = await browser.Page.EvaluateAsync<string>(
                    "() => document.querySelector('page-variables')?.shadowRoot?.textContent ?? ''");
                Assert.IsFalse(
                    variablesDomText.Contains(secretCleartext, StringComparison.Ordinal),
                    "Live <page-variables> preview must never expose cleartext secret values.");

                // Exercise draft fn: runtime badge + token expansion in #dollarTokenSegmentStrip
                await SetVaadinTextFieldValueAsync(
                    browser.Page,
                    "document.querySelector('page-variables')?.shadowRoot?.querySelector('vaadin-text-field#newVariableValue')",
                    $"fn: \"OUT:\" + \"${baseVarName}$\".ToUpper()");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const strip = document.querySelector('page-variables')?.shadowRoot?.querySelector('#dollarTokenSegmentStrip');
                            if (!strip) return false;
                            const hasExprPrefix = strip.querySelector('[data-token-status="expression-prefix"]') !== null;
                            const text = strip.textContent ?? '';
                            return hasExprPrefix && text.includes({{JsonSerializer.Serialize(childBaseValue)}});
                        }
                        """),
                    $"Expected #dollarTokenSegmentStrip to render the fn: expression-prefix badge and expand '{childBaseValue}'.");

                // Exercise live server-side SafeExpressionPreviewEvaluator by referencing the saved fn: variable
                var expectedFnOutput = $"OUT:{childBaseValue.ToUpperInvariant()}";
                await SetVaadinTextFieldValueAsync(
                    browser.Page,
                    "document.querySelector('page-variables')?.shadowRoot?.querySelector('vaadin-text-field#newVariableValue')",
                    $"${fnVarName}$");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const strip = document.querySelector('page-variables')?.shadowRoot?.querySelector('#dollarTokenSegmentStrip');
                            const text = strip?.textContent ?? '';
                            return text.includes({{JsonSerializer.Serialize(expectedFnOutput)}});
                        }
                        """),
                    $"Expected live fn: sandbox preview in #dollarTokenSegmentStrip to evaluate to '{expectedFnOutput}'.");

                // Exercise dollar lint banner for unescaped single $ (e.g. Windows admin share E$\)
                await SetVaadinTextFieldValueAsync(
                    browser.Page,
                    "document.querySelector('page-variables')?.shadowRoot?.querySelector('vaadin-text-field#newVariableValue')",
                    @"\\server\E$\Logs");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        """
                        () => {
                            const root = document.querySelector('page-variables')?.shadowRoot;
                            return root?.querySelector('.dollar-lint-banner') !== null
                                && root?.querySelector('.dollar-lint-btn') !== null;
                        }
                        """),
                    "Expected .dollar-lint-banner and .dollar-lint-btn to render for unescaped single '$'.");

                // 2. /environment/{env}/variables (<env-variables>)
                var envVariablesRoute = $"/environment/{Uri.EscapeDataString(AcceptanceProjectProvisioner.LiveChildEnvName)}/variables";
                await browser.NavigateToRouteAsync(envVariablesRoute, "env-variables");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        """
                        () => {
                            const envVars = document.querySelector('env-variables')?.shadowRoot;
                            return envVars?.querySelector('dismissible-item') !== null
                                && envVars?.querySelector('button#exploreDollarTokensBtn') !== null;
                        }
                        """),
                    "Expected <env-variables> to render modernized <dismissible-item> banner and #exploreDollarTokensBtn.");

                await SetVaadinTextFieldValueAsync(
                    browser.Page,
                    "document.querySelector('env-variables')?.shadowRoot?.querySelector('vaadin-text-field#newVariableValue')",
                    $"env-${baseVarName}$");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const strip = document.querySelector('env-variables')?.shadowRoot?.querySelector('#dollarTokenSegmentStrip');
                            const text = strip?.textContent ?? '';
                            return text.includes({{JsonSerializer.Serialize(childBaseValue)}});
                        }
                        """),
                    $"Expected <env-variables> #dollarTokenSegmentStrip to resolve '${baseVarName}$' to '{childBaseValue}'.");

                Assert.IsEmpty(
                    browser.PageErrors,
                    $"Unexpected browser page errors during Variables UI test:\n{string.Join("\n", browser.PageErrors)}");

                _scenarioContext["VariablesUiVerified"] = true;
            }
            finally
            {
                AcceptanceProjectProvisioner.DeletePropertiesBestEffort(caller, baseVarName, dependentVarName, secretVarName, fnVarName, draftAuthoringVarName);
            }
        }

        [Then(@"the live Variables and Environment Variables UI assertions succeed without page errors")]
        public void ThenTheLiveVariablesUiAssertionsSucceed()
        {
            Assert.IsTrue(_scenarioContext.TryGetValue("VariablesUiVerified", out bool verified) && verified);
        }

        [When(@"I exercise the Arguments Grid and Contextual JSON Viewer with cross-environment comparison in the live Project RefData Web UI")]
        public async Task WhenIExerciseProjectRefDataArgumentsGridAndContextualJsonViewer()
        {
            using var caller = new DorcApiClient();
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var projectName = $"DOrc_Live_JsonViewer_Proj_{suffix}";
            var baseVarName = $"DOrc_Live_JV_Base_{suffix}";
            var diffVarName = $"DOrc_Live_JV_Diff_{suffix}";
            var secretVarName = $"DOrc_Live_JV_Secret_{suffix}";
            var missingVarName = $"DOrc_Live_JV_Missing_{suffix}";
            var baseValue = $"SharedBase_{suffix}";
            var parentDiffValue = $"ParentDrift_{suffix}";
            var childDiffValue = $"ChildDrift_{suffix}";
            var secretCleartext = $"TopSecretJV_{suffix}_DoNotExpose";
            ProjectApiModel? createdProject = null;

            try
            {
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, baseVarName, secure: false);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, diffVarName, secure: false);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, secretVarName, secure: true);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, missingVarName, secure: false);

                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, baseVarName, secure: false, AcceptanceProjectProvisioner.LiveParentEnvName, baseValue);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, diffVarName, secure: false, AcceptanceProjectProvisioner.LiveParentEnvName, parentDiffValue);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, diffVarName, secure: false, AcceptanceProjectProvisioner.LiveChildEnvName, childDiffValue);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, secretVarName, secure: true, AcceptanceProjectProvisioner.LiveChildEnvName, secretCleartext);

                var scriptJson = JsonSerializer.Serialize(new
                {
                    ScriptPath = @"00 Generic\Copy-Files.ps1",
                    GenericArguments = new object[]
                    {
                        new Dictionary<string, string> { ["SourcePath"] = $"${{{baseVarName}}}" },
                        new Dictionary<string, string> { ["TargetPath"] = $"${{{diffVarName}}}" },
                        new Dictionary<string, string> { ["SecretToken"] = $"${{{secretVarName}}}" },
                        new Dictionary<string, string> { ["MissingArg"] = $"${{{missingVarName}}}" }
                    }
                });

                createdProject = CreateTemporaryRefDataProject(
                    caller,
                    projectName,
                    $"DOrc_Live_JV_Comp_{suffix}",
                    scriptJson,
                    AcceptanceProjectProvisioner.LiveParentEnvName,
                    AcceptanceProjectProvisioner.LiveChildEnvName);

                await using var browser = new LiveWebUiBrowserSession(caller);
                await browser.EnsureStartedAsync();
                await browser.NavigateToRouteAsync($"/project-ref-data/{createdProject.ProjectId}", "page-project-ref-data");

                // Wait for <deployment-definition-editor> and its 4-column Arguments Grid
                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        """
                        () => {
                            const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                            const editor = page?.querySelector('section.pane deployment-definition-editor')?.shadowRoot
                                ?? page?.querySelector('deployment-definition-editor')?.shadowRoot;
                            const rows = editor?.querySelectorAll('table.generic-args-table tbody tr') ?? [];
                            return rows.length >= 4;
                        }
                        """),
                    "Expected <deployment-definition-editor> to render the 4-column Arguments Grid with 4 parameter rows.");

                // Select LiveChildEnvName in #paramPreviewEnvCombo
                await browser.Page.EvaluateAsync(
                    $$"""
                    async () => {
                        const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                        const editorEl = page?.querySelector('section.pane deployment-definition-editor')
                            ?? page?.querySelector('deployment-definition-editor');
                        const combo = editorEl?.shadowRoot?.querySelector('vaadin-combo-box#paramPreviewEnvCombo');
                        if (!combo) throw new Error('Could not locate vaadin-combo-box#paramPreviewEnvCombo');
                        combo.value = {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}};
                        combo.dispatchEvent(new CustomEvent('value-changed', {
                            detail: { value: {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}} },
                            bubbles: true,
                            composed: true
                        }));
                    }
                    """);

                // Wait for preview badges to reflect resolved child value, masked secret, and unresolved missing variable
                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                            const editor = (page?.querySelector('section.pane deployment-definition-editor')
                                ?? page?.querySelector('deployment-definition-editor'))?.shadowRoot;
                            if (!editor) return false;
                            const tableText = editor.querySelector('table.generic-args-table')?.textContent ?? '';
                            const hasUnresolved = editor.querySelector('.param-preview-badge[data-status="unresolved"]') !== null;
                            return tableText.includes({{JsonSerializer.Serialize(baseValue)}})
                                && tableText.includes({{JsonSerializer.Serialize(childDiffValue)}})
                                && hasUnresolved;
                        }
                        """),
                    $"Expected Arguments Grid preview badges to resolve '{baseValue}' and '{childDiffValue}' and flag '{missingVarName}' as unresolved.");

                // Open {x} variable binding picker on the first parameter row
                var pickerVerified = await browser.Page.EvaluateAsync<bool>(
                    $$"""
                    async () => {
                        const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                        const editorEl = page?.querySelector('section.pane deployment-definition-editor')
                            ?? page?.querySelector('deployment-definition-editor');
                        const editor = editorEl?.shadowRoot;
                        const bindBtn = editor?.querySelector('table.generic-args-table button.param-bind-suffix-btn');
                        if (!bindBtn) throw new Error('Could not locate button.param-bind-suffix-btn');
                        bindBtn.click();
                        await editorEl.updateComplete;

                        const deadline = Date.now() + 10000;
                        while (Date.now() < deadline) {
                            const popover = editor?.querySelector('.param-picker-popover');
                            const items = popover?.querySelectorAll('.param-picker-list button.param-picker-item') ?? [];
                            if (popover && items.length > 0) {
                                bindBtn.click();
                                await editorEl.updateComplete;
                                return true;
                            }
                            await new Promise(r => setTimeout(r, 150));
                        }
                        return false;
                    }
                    """);
                Assert.IsTrue(pickerVerified, "Expected {x} button in Arguments Grid to open .param-picker-popover with variable items.");

                // Expand <details class="raw-json-inspector"> and exercise <hegs-json-viewer>
                await browser.Page.EvaluateAsync(
                    """
                    async () => {
                        const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                        const editorEl = page?.querySelector('section.pane deployment-definition-editor')
                            ?? page?.querySelector('deployment-definition-editor');
                        const details = editorEl?.shadowRoot?.querySelector('details.raw-json-inspector');
                        if (!details) throw new Error('Could not locate details.raw-json-inspector');
                        if (!details.open) {
                            details.querySelector('summary')?.click();
                            await editorEl.updateComplete;
                        }
                    }
                    """);

                // Verify contextual toolbar, mode switcher (resolved / raw / inline), cross-environment compare, and token provenance inspector
                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        """
                        () => {
                            const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                            const editor = (page?.querySelector('section.pane deployment-definition-editor')
                                ?? page?.querySelector('deployment-definition-editor'))?.shadowRoot;
                            const viewer = editor?.querySelector('details.raw-json-inspector hegs-json-viewer')?.shadowRoot;
                            return viewer?.querySelector('.context-toolbar') !== null
                                && viewer?.querySelectorAll('.token-chip').length >= 4;
                        }
                        """),
                    "Expected <hegs-json-viewer> inside details.raw-json-inspector to render .context-toolbar and token chips.");

                var viewerReport = await browser.Page.EvaluateAsync<string>(
                    $$"""
                    async () => {
                        const page = document.querySelector('page-project-ref-data')?.shadowRoot;
                        const editor = (page?.querySelector('section.pane deployment-definition-editor')
                            ?? page?.querySelector('deployment-definition-editor'))?.shadowRoot;
                        const viewerEl = editor?.querySelector('details.raw-json-inspector hegs-json-viewer');
                        const viewer = viewerEl?.shadowRoot;
                        if (!viewer) throw new Error('Could not locate <hegs-json-viewer>');

                        // Cycle display modes: resolved -> raw -> inline
                        const modeStates = {};
                        for (const mode of ['resolved', 'raw', 'inline']) {
                            const btn = viewer.querySelector(`button.mode-btn[data-mode="${mode}"]`);
                            if (!btn) throw new Error(`Missing mode button data-mode=${mode}`);
                            btn.click();
                            await viewerEl.updateComplete;
                            modeStates[mode] = btn.getAttribute('aria-pressed');
                        }

                        // Trigger cross-environment comparison against LiveParentEnvName
                        const compareInput = viewer.querySelector('input.compare-env-input');
                        if (!compareInput) throw new Error('Missing input.compare-env-input');
                        compareInput.value = {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveParentEnvName)}};
                        compareInput.dispatchEvent(new Event('change', { bubbles: true, composed: true }));

                        const deadline = Date.now() + 15000;
                        let diffSummary = '';
                        let inlineDiffCount = 0;
                        while (Date.now() < deadline) {
                            const pill = viewer.querySelector('.compare-summary-pill.has-diff');
                            inlineDiffCount = viewer.querySelectorAll('.inline-compare-diff').length;
                            if (pill && inlineDiffCount > 0) {
                                diffSummary = (pill.textContent ?? '').trim();
                                break;
                            }
                            await new Promise(r => setTimeout(r, 150));
                        }
                        if (!diffSummary) {
                            throw new Error('Timed out waiting for .compare-summary-pill.has-diff and .inline-compare-diff');
                        }

                        // Click the token chip for diffVarName to open provenance inspector card
                        const chips = Array.from(viewer.querySelectorAll('.token-chip'));
                        const diffChip = chips.find(c => (c.textContent ?? '').includes({{JsonSerializer.Serialize(diffVarName)}})) ?? chips[0];
                        diffChip.click();
                        await viewerEl.updateComplete;

                        const inspectorCard = viewer.querySelector('.inspector-card');
                        const inspectorText = (inspectorCard?.textContent ?? '').trim();
                        const inspectorLinkHref = inspectorCard?.querySelector('a.inspector-link')?.getAttribute('href') ?? '';

                        return JSON.stringify({
                            modeStates,
                            diffSummary,
                            inlineDiffCount,
                            inspectorText,
                            inspectorLinkHref,
                            fullEditorText: (editor.textContent ?? '') + '\n' + (viewer.textContent ?? '')
                        });
                    }
                    """);

                StringAssert.Contains(viewerReport, "\"resolved\":\"true\"", $"Expected resolved mode button to activate. Actual: {viewerReport}");
                StringAssert.Contains(viewerReport, "\"raw\":\"true\"", $"Expected raw mode button to activate. Actual: {viewerReport}");
                StringAssert.Contains(viewerReport, "\"inline\":\"true\"", $"Expected inline mode button to activate. Actual: {viewerReport}");
                StringAssert.Contains(viewerReport, AcceptanceProjectProvisioner.LiveParentEnvName, $"Expected cross-env diff pill to mention parent env. Actual: {viewerReport}");
                StringAssert.Contains(viewerReport, parentDiffValue, $"Expected provenance inspector card to display compare value '{parentDiffValue}'. Actual: {viewerReport}");
                StringAssert.Contains(viewerReport, childDiffValue, $"Expected provenance inspector card to display primary value '{childDiffValue}'. Actual: {viewerReport}");
                StringAssert.Contains(viewerReport, "/variables/value-lookup", $"Expected provenance inspector link to navigate to /variables/value-lookup. Actual: {viewerReport}");
                Assert.IsFalse(
                    viewerReport.Contains(secretCleartext, StringComparison.Ordinal),
                    "Live <deployment-definition-editor> and <hegs-json-viewer> must never expose cleartext secret values.");

                Assert.IsEmpty(
                    browser.PageErrors,
                    $"Unexpected browser page errors during Project RefData UI test:\n{string.Join("\n", browser.PageErrors)}");

                _scenarioContext["ProjectRefDataUiVerified"] = true;
            }
            finally
            {
                if (createdProject != null)
                {
                    DeleteTemporaryProjectBestEffort(caller, createdProject);
                }

                AcceptanceProjectProvisioner.DeletePropertiesBestEffort(caller, baseVarName, diffVarName, secretVarName, missingVarName);
            }
        }

        [Then(@"the live Project RefData UI assertions succeed without page errors")]
        public void ThenTheLiveProjectRefDataUiAssertionsSucceed()
        {
            Assert.IsTrue(_scenarioContext.TryGetValue("ProjectRefDataUiVerified", out bool verified) && verified);
        }

        [When(@"I exercise deploy preflight resolution, Variable Overrides IntelliSense, and override row alignment in the live Deploy Web UI")]
        public async Task WhenIExerciseDeployPreflightAndVariableOverridesUi()
        {
            using var caller = new DorcApiClient();
            var suffix = Guid.NewGuid().ToString("N")[..8];
            var projectName = $"DOrc_Live_Preflight_Proj_{suffix}";
            var componentName = $"DOrc_Live_Preflight_Comp_{suffix}";
            var baseVarName = $"DOrc_Live_PF_Base_{suffix}";
            var missingVarName = $"DOrc_Live_PF_Missing_{suffix}";
            var baseValue = $"PreflightBase_{suffix}";
            ProjectApiModel? createdProject = null;

            try
            {
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, baseVarName, secure: false);
                AcceptanceProjectProvisioner.EnsurePropertyDefinition(caller, missingVarName, secure: false);
                AcceptanceProjectProvisioner.UpsertPropertyValue(
                    caller, baseVarName, secure: false, AcceptanceProjectProvisioner.LiveChildEnvName, baseValue);

                var scriptJson = JsonSerializer.Serialize(new
                {
                    ScriptPath = @"00 Generic\Copy-Files.ps1",
                    GenericArguments = new object[]
                    {
                        new Dictionary<string, string> { ["SourcePath"] = $"${{{baseVarName}}}" },
                        new Dictionary<string, string> { ["RequiredArg"] = $"${{{missingVarName}}}" }
                    }
                });

                createdProject = CreateTemporaryRefDataProject(
                    caller,
                    projectName,
                    componentName,
                    scriptJson,
                    AcceptanceProjectProvisioner.LiveChildEnvName);

                await using var browser = new LiveWebUiBrowserSession(caller);
                await browser.EnsureStartedAsync();
                await browser.NavigateToRouteAsync("/deploy", "deploy-env");

                // Select temporary project + child environment and check the component in #hegs-tree
                await browser.Page.EvaluateAsync(
                    $$"""
                    async () => {
                        const pageDeploy = document.querySelector('page-deploy');
                        const deployEnv = pageDeploy?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env');
                        if (!deployEnv) throw new Error('Could not locate <deploy-env>');

                        deployEnv.project = {
                            ProjectId: {{createdProject.ProjectId}},
                            ProjectName: {{JsonSerializer.Serialize(createdProject.ProjectName)}},
                            ArtefactsUrl: {{JsonSerializer.Serialize(createdProject.ArtefactsUrl)}},
                            ArtefactsSubPaths: {{JsonSerializer.Serialize(createdProject.ArtefactsSubPaths)}}
                        };
                        deployEnv.envName = {{JsonSerializer.Serialize(AcceptanceProjectProvisioner.LiveChildEnvName)}};
                        await deployEnv.updateComplete;

                        // Wait for component tree data to load, then check our component node
                        const deadline = Date.now() + 20000;
                        while (Date.now() < deadline && (!Array.isArray(deployEnv.data) || deployEnv.data.length === 0)) {
                            await new Promise(r => setTimeout(r, 150));
                        }
                        if (!Array.isArray(deployEnv.data) || deployEnv.data.length === 0) {
                            throw new Error('Timed out waiting for <deploy-env> component tree data');
                        }

                        const checkNode = (nodes) => {
                            for (const n of nodes ?? []) {
                                n.checked = true;
                                if (Array.isArray(n.children)) checkNode(n.children);
                            }
                        };
                        checkNode(deployEnv.data);
                        deployEnv.data = [...deployEnv.data];
                        deployEnv.dispatchEvent(new CustomEvent('tree-node-changed', { bubbles: true, composed: true }));
                        await deployEnv.updateComplete;
                    }
                    """);

                // Verify preflight warning banner flags missingVarName and links to /environment/{env}/variables
                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const pageDeploy = document.querySelector('page-deploy');
                            const deployEnv = pageDeploy?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env');
                            const banner = deployEnv?.shadowRoot?.querySelector('.preflight-banner.preflight-banner--warning');
                            if (!banner) return false;
                            const chips = Array.from(banner.querySelectorAll('.preflight-banner__chip')).map(c => (c.textContent ?? '').trim());
                            const linkHref = banner.querySelector('.preflight-banner__link')?.getAttribute('href') ?? '';
                            return chips.includes({{JsonSerializer.Serialize(missingVarName)}})
                                && linkHref.includes('/variables');
                        }
                        """),
                    $"Expected <deploy-env> preflight warning banner to flag '{missingVarName}' with a link to environment variables.");

                // Open Variable Overrides (Optional), verify vertical alignment, exercise $x$ IntelliSense + live preview, and add override
                var overrideAlignmentDelta = await browser.Page.EvaluateAsync<double>(
                    $$"""
                    async () => {
                        const pageDeploy = document.querySelector('page-deploy');
                        const deployEnv = pageDeploy?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env');
                        const root = deployEnv?.shadowRoot;
                        if (!root) throw new Error('Missing <deploy-env> shadowRoot');

                        const detailsList = Array.from(root.querySelectorAll('vaadin-details'));
                        const overridesDetails = detailsList.find(d => (d.getAttribute('summary') ?? '').includes('Variable Overrides'));
                        if (!overridesDetails) throw new Error('Could not locate Variable Overrides <vaadin-details>');
                        overridesDetails.opened = true;
                        await deployEnv.updateComplete;
                        await new Promise(r => requestAnimationFrame(() => requestAnimationFrame(r)));

                        const combo = root.querySelector('vaadin-combo-box#override-variable-combo');
                        const valueField = root.querySelector('vaadin-text-field#override-variable-value');
                        const addBtn = root.querySelector('.override-action-col vaadin-button');
                        if (!combo || !valueField || !addBtn) {
                            throw new Error('Could not locate override input row controls');
                        }

                        const comboRect = combo.getBoundingClientRect();
                        const valueRect = valueField.getBoundingClientRect();
                        const btnRect = addBtn.getBoundingClientRect();

                        // Combo and text field top edges must align cleanly; Add button must sit within the row vertically
                        const topDelta = Math.abs(comboRect.top - valueRect.top);
                        if (btnRect.bottom > Math.max(comboRect.bottom, valueRect.bottom) + 6) {
                            throw new Error(`Add button misaligned below inputs: btnBottom=${btnRect.bottom}, comboBottom=${comboRect.bottom}, valueBottom=${valueRect.bottom}`);
                        }

                        // Select missingVarName in override combo
                        combo.value = {{JsonSerializer.Serialize(missingVarName)}};
                        combo.dispatchEvent(new CustomEvent('value-changed', {
                            detail: { value: {{JsonSerializer.Serialize(missingVarName)}} },
                            bubbles: true,
                            composed: true
                        }));

                        // Open $x$ token explorer popover on override value field
                        const exploreBtn = root.querySelector('button#exploreDollarTokensBtn');
                        if (!exploreBtn) throw new Error('Missing button#exploreDollarTokensBtn in Variable Overrides');
                        exploreBtn.click();
                        await deployEnv.updateComplete;

                        const popDeadline = Date.now() + 10000;
                        let popoverOpened = false;
                        while (Date.now() < popDeadline) {
                            if (root.querySelector('.token-intellisense-popover')) {
                                popoverOpened = true;
                                break;
                            }
                            await new Promise(r => setTimeout(r, 100));
                        }
                        if (!popoverOpened) {
                            throw new Error('Expected .token-intellisense-popover to open in Variable Overrides');
                        }
                        exploreBtn.click();
                        await deployEnv.updateComplete;

                        return topDelta;
                    }
                    """);

                Assert.IsLessThanOrEqualTo(
                    4.0,
                    overrideAlignmentDelta,
                    $"Expected Variable Overrides combo and value field top edges to align within 4px. Actual delta: {overrideAlignmentDelta:F2}px");

                // Enter $BaseVar$-override into #override-variable-value and verify live segment strip resolves it
                await SetVaadinTextFieldValueAsync(
                    browser.Page,
                    "(document.querySelector('page-deploy')?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env'))?.shadowRoot?.querySelector('vaadin-text-field#override-variable-value')",
                    $"${baseVarName}$-override");

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        $$"""
                        () => {
                            const pageDeploy = document.querySelector('page-deploy');
                            const deployEnv = pageDeploy?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env');
                            const strip = deployEnv?.shadowRoot?.querySelector('.dollar-token-segment-strip');
                            return (strip?.textContent ?? '').includes({{JsonSerializer.Serialize(baseValue)}});
                        }
                        """),
                    $"Expected Variable Overrides live segment strip to resolve '${baseVarName}$' to '{baseValue}'.");

                // Click Add and verify preflight transitions from warning to passed!
                await browser.Page.EvaluateAsync(
                    """
                    async () => {
                        const pageDeploy = document.querySelector('page-deploy');
                        const deployEnv = pageDeploy?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env');
                        const addBtn = deployEnv?.shadowRoot?.querySelector('.override-action-col vaadin-button');
                        if (!addBtn) throw new Error('Missing Add button in Variable Overrides');
                        addBtn.click();
                        await deployEnv.updateComplete;
                    }
                    """);

                await WaitForConditionAsync(
                    async () => await browser.Page.EvaluateAsync<bool>(
                        """
                        () => {
                            const pageDeploy = document.querySelector('page-deploy');
                            const deployEnv = pageDeploy?.shadowRoot?.querySelector('deploy-env') ?? document.querySelector('deploy-env');
                            return deployEnv?.shadowRoot?.querySelector('.preflight-banner.preflight-banner--passed') !== null;
                        }
                        """),
                    $"Expected <deploy-env> preflight banner to transition to .preflight-banner--passed after overriding '{missingVarName}'.");

                Assert.IsEmpty(
                    browser.PageErrors,
                    $"Unexpected browser page errors during Deploy UI test:\n{string.Join("\n", browser.PageErrors)}");

                _scenarioContext["DeployPreflightUiVerified"] = true;
            }
            finally
            {
                if (createdProject != null)
                {
                    DeleteTemporaryProjectBestEffort(caller, createdProject);
                }

                AcceptanceProjectProvisioner.DeletePropertiesBestEffort(caller, baseVarName, missingVarName);
            }
        }

        [Then(@"the live Deploy UI assertions succeed without page errors")]
        public void ThenTheLiveDeployUiAssertionsSucceed()
        {
            Assert.IsTrue(_scenarioContext.TryGetValue("DeployPreflightUiVerified", out bool verified) && verified);
        }

        private static ProjectApiModel CreateTemporaryRefDataProject(
            DorcApiClient caller,
            string projectName,
            string componentName,
            string scriptPathJson,
            params string[] environmentNames)
        {
            var (dropRootUri, _) = AcceptanceProjectProvisioner.ResolveConfiguredArtefactDrop(caller);
            var createResp = caller.ExecuteRaw("RefDataProjects", Method.Post, body: new ProjectApiModel
            {
                ProjectName = projectName,
                ProjectDescription = "Temporary live acceptance project for PR 1004 UI tests",
                ArtefactsUrl = dropRootUri,
                ArtefactsSubPaths = AcceptanceProjectProvisioner.BuildFolderName
            });
            Assert.AreEqual(HttpStatusCode.OK, createResp.StatusCode, $"Failed to create temporary project '{projectName}': {createResp.Content}");

            var getProjectsResp = caller.ExecuteRaw("RefDataProjects", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, getProjectsResp.StatusCode, getProjectsResp.Content);
            var projects = DorcApiClient.Deserialize<List<ProjectApiModel>>(getProjectsResp.Content) ?? new List<ProjectApiModel>();
            var project = projects.FirstOrDefault(p => string.Equals(p.ProjectName, projectName, StringComparison.OrdinalIgnoreCase));
            Assert.IsNotNull(project, $"Could not find created project '{projectName}'.");

            foreach (var envName in environmentNames)
            {
                var mapResp = caller.ExecuteRaw(
                    "RefDataProjectEnvironmentMappings",
                    Method.Post,
                    new Dictionary<string, string>
                    {
                        ["project"] = projectName,
                        ["environment"] = envName
                    });
                Assert.IsTrue(
                    mapResp.StatusCode == HttpStatusCode.OK || mapResp.StatusCode == HttpStatusCode.NoContent,
                    $"Failed to map '{envName}' to '{projectName}': {mapResp.StatusCode} {mapResp.Content}");
            }

            var refDataResp = caller.ExecuteRaw($"RefData/{project.ProjectId}", Method.Get);
            Assert.AreEqual(HttpStatusCode.OK, refDataResp.StatusCode, refDataResp.Content);
            var refData = DorcApiClient.Deserialize<RefDataApiModel>(refDataResp.Content);
            Assert.IsNotNull(refData);

            refData.Components = new List<ComponentApiModel>
            {
                new ComponentApiModel
                {
                    ComponentId = 0,
                    ComponentName = componentName,
                    ComponentType = ComponentType.PowerShell,
                    ScriptPath = scriptPathJson,
                    IsEnabled = true,
                    NonProdOnly = true,
                    StopOnFailure = true,
                    PSVersion = PowerShellVersion.V5_1.ToVersionString(),
                    Children = new List<ComponentApiModel>()
                }
            };

            var putResp = caller.ExecuteRaw("RefData", Method.Put, body: refData);
            Assert.AreEqual(HttpStatusCode.OK, putResp.StatusCode, $"Failed to save RefData component for '{projectName}': {putResp.Content}");

            return project;
        }

        private static void DeleteTemporaryProjectBestEffort(DorcApiClient caller, ProjectApiModel project)
        {
            try
            {
                var envsResp = caller.ExecuteRaw($"RefDataProjects/{Uri.EscapeDataString(project.ProjectName ?? string.Empty)}", Method.Get);
                if (envsResp.StatusCode == HttpStatusCode.OK)
                {
                    var envs = DorcApiClient.Deserialize<List<EnvironmentApiModel>>(envsResp.Content) ?? new List<EnvironmentApiModel>();
                    foreach (var env in envs)
                    {
                        if (!string.IsNullOrWhiteSpace(env.EnvironmentName))
                        {
                            caller.ExecuteRaw(
                                "RefDataProjectEnvironmentMappings",
                                Method.Delete,
                                new Dictionary<string, string>
                                {
                                    ["project"] = project.ProjectName ?? string.Empty,
                                    ["environment"] = env.EnvironmentName
                                });
                        }
                    }
                }

                caller.ExecuteRaw("RefDataProjects", Method.Delete, new Dictionary<string, string>
                {
                    ["projectId"] = project.ProjectId.ToString()
                });
            }
            catch
            {
                // Best-effort cleanup
            }
        }

        private static async Task SetVaadinTextFieldValueAsync(IPage page, string fieldExpression, string value)
        {
            await page.EvaluateAsync(
                $$"""
                async () => {
                    const field = {{fieldExpression}};
                    if (!field) throw new Error('Could not locate vaadin-text-field: ' + {{JsonSerializer.Serialize(fieldExpression)}});
                    const input = field.querySelector('input') ?? field.shadowRoot?.querySelector('input');
                    const nextVal = {{JsonSerializer.Serialize(value)}};
                    field.value = nextVal;
                    if (input) {
                        input.value = nextVal;
                        input.focus();
                        input.setSelectionRange?.(nextVal.length, nextVal.length);
                        input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
                    }
                    field.dispatchEvent(new CustomEvent('value-changed', {
                        detail: { value: nextVal },
                        bubbles: true,
                        composed: true
                    }));
                }
                """);
        }

        private static async Task WaitForConditionAsync(Func<Task<bool>> predicate, string failureMessage, int timeoutMs = 20000)
        {
            var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTime.UtcNow < deadline)
            {
                if (await predicate())
                {
                    return;
                }

                await Task.Delay(200);
            }

            Assert.Fail(failureMessage);
        }
    }
}
