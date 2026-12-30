import { comboBoxRenderer } from '@vaadin/combo-box/lit';
import '@vaadin/button';
import '@vaadin/combo-box';
import { ComboBox } from '@vaadin/combo-box';
import '@vaadin/number-field';
import '@vaadin/text-field';
import { css, nothing } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { DeployEnv } from '../components/deploy/deploy-env';
import '../components/deploy/deploy-env';
import {
  DeploymentTargetMode,
  executeDeploymentPlan,
  fetchProjectDeploymentCatalog,
  ProjectStackProfile
} from '../components/deploy/deployment-plan-client';
import {
  BLUEPRINT_MATRIX_TIERS,
  DEFAULT_EPHEMERAL_TIER
} from '../components/ephemeral-tier-policy';
import {
  DeployArtefactDto,
  EnvironmentApiModelTemplateApiModel
} from '../apis/dorc-api';
import {
  EnvironmentApiModel,
  RefDataProjectEnvironmentMappingsApi,
  RefDataProjectsApi
} from '../apis/dorc-api';
import type { ProjectApiModel } from '../apis/dorc-api';
import GlobalCache from '../global-cache';
import { PageElement } from '../helpers/page-element';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import { retrieveErrorMessage } from '../helpers/errorMessage-retriever';
import {
  DEPLOY_MASCOT_THEMES,
  getDeployMascotIconPath,
  getDeployMascotThemeOverride,
  MascotTheme,
  setDeployMascotThemeOverride
} from '../helpers/mascot-icon';

@customElement('page-deploy')
export class PageDeploy extends PageElement {
  @property({ type: Array }) projects: ProjectApiModel[] = [];

  @property({ type: Array }) buildDefinitions: DeployArtefactDto[] = [];

  @property({ type: Object }) project: ProjectApiModel | undefined;

  @property({ type: Array }) environments:
    Array<EnvironmentApiModel> | undefined = [];

  @property({ type: Boolean }) projectsLoading = true;

  @property({ type: Boolean }) envsLoading = false;
  @property({ type: String }) selectionError = '';
  @property({ type: Boolean }) isAdmin = false;
  @property({ type: Boolean }) themeSwitcherVisible = false;

  @state() private mascotTheme: MascotTheme = getDeployMascotThemeOverride();
  @state() private targetMode: DeploymentTargetMode =
    new URLSearchParams(window.location.search).get('mode') === 'ephemeral'
      ? 'NewEphemeralEnvironment'
      : 'ExistingEnvironment';
  @state() private ephemeralPolicies: ProjectStackProfile[] = [];
  @state() private selectedEphemeralBlueprintId: number | null =
    Number(new URLSearchParams(window.location.search).get('blueprintId')) ||
    null;
  @state() private ephemeralBaseEnvironmentName = '';
  @state() private ephemeralTierName = DEFAULT_EPHEMERAL_TIER;
  @state() private ephemeralTtlHours = 4;
  @state() private ephemeralCustomName = '';
  @state() private ephemeralBuildNum = '';
  @state() private ephemeralProvisioning = false;
  @state() private ephemeralError = '';
  @state() private ephemeralSuccessMessage = '';
  @state() private ephemeralProvisionedEnvName = '';

  private readonly boundKeyDown = (e: KeyboardEvent) => {
    if (
      this.isAdmin &&
      e.ctrlKey &&
      e.shiftKey &&
      e.key.toLowerCase() === 'm'
    ) {
      e.preventDefault();
      this.themeSwitcherVisible = !this.themeSwitcherVisible;
    }
  };

  @property({ type: String }) selectedEnvironmentName = '';
  @property({ type: String }) selectedProjectId =
    new URLSearchParams(window.location.search).get('projectId') ?? '';
  private readonly initialProjectId = Number(this.selectedProjectId);
  private readonly initialComponentId = Number(
    new URLSearchParams(window.location.search).get('componentId')
  );
  private initialSelectionApplied = false;

  private environment: EnvironmentApiModel | undefined;

  static get styles() {
    return css`
      :host {
      }
      vaadin-combo-box {
        padding-top: 0px;
      }

      .scroller {
        position: relative;
        overflow-y: auto;
        height: 100%;
      }

      .deploy-selector-controls {
        display: flex;
        flex-direction: column;
        gap: var(--lumo-space-xs);
        max-width: 600px;
        margin-left: 10px;
      }

      .target-mode-toggle {
        display: inline-flex;
        gap: 4px;
        padding: 4px;
        border-radius: var(--lumo-border-radius-m);
        background: var(--lumo-contrast-5pct);
        border: 1px solid var(--lumo-contrast-10pct);
        margin: var(--lumo-space-xs) 0;
        width: fit-content;
      }

      .target-mode-btn {
        appearance: none;
        border: none;
        background: transparent;
        color: var(--lumo-secondary-text-color);
        font-family: inherit;
        font-size: var(--lumo-font-size-s);
        font-weight: 500;
        padding: 6px 14px;
        border-radius: var(--lumo-border-radius-s);
        cursor: pointer;
      }

      .target-mode-btn[aria-pressed='true'] {
        background: var(--lumo-primary-color);
        color: var(--lumo-primary-contrast-color);
      }

      .ephemeral-panel {
        display: flex;
        flex-direction: column;
        gap: var(--lumo-space-s);
        max-width: 600px;
        margin: var(--lumo-space-s) 0 var(--lumo-space-xl) 10px;
        padding: var(--lumo-space-m);
        border: 1px solid var(--dorc-border-color);
        border-left: 4px solid var(--lumo-primary-color);
        border-radius: var(--lumo-border-radius-m);
        background: var(--dorc-bg-secondary);
      }

      .ephemeral-panel__row {
        display: flex;
        gap: var(--lumo-space-s);
        flex-wrap: wrap;
      }

      .ephemeral-panel__row > * {
        flex: 1 1 200px;
      }

      .ephemeral-status-success {
        padding: var(--lumo-space-s) var(--lumo-space-m);
        border-radius: var(--lumo-border-radius-s);
        background: var(--dorc-success-bg, rgba(0, 160, 80, 0.12));
        color: var(--dorc-text-primary);
        font-size: var(--lumo-font-size-s);
      }

      .deploy-mascot-pane {
        position: absolute;
        top: 0;
        left: 620px;
        right: 0;
        height: 360px;
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        gap: var(--lumo-space-xs);
        pointer-events: none;
      }

      .cover {
        height: 220px;
        width: auto;
        object-fit: contain;
        flex-shrink: 0;
      }

      .mascot-theme-switcher {
        display: inline-flex;
        align-items: center;
        gap: 2px;
        padding: 2px 4px;
        border-radius: 999px;
        background: var(--lumo-contrast-5pct);
        border: 1px solid var(--lumo-contrast-10pct);
        pointer-events: auto;
      }

      .mascot-theme-btn {
        appearance: none;
        border: none;
        background: transparent;
        color: var(--lumo-secondary-text-color);
        font-family: inherit;
        font-size: var(--lumo-font-size-xxs);
        font-weight: 500;
        padding: 2px 8px;
        border-radius: 999px;
        cursor: pointer;
        line-height: 1.4;
      }

      .mascot-theme-btn:hover {
        color: var(--lumo-body-text-color);
        background: var(--lumo-contrast-10pct);
      }

      .mascot-theme-btn[aria-pressed='true'] {
        background: var(--lumo-primary-color);
        color: var(--lumo-primary-contrast-color);
      }

      @media (max-width: 900px) {
        .deploy-mascot-pane {
          display: none;
        }
      }

      .small-loader {
        border: 2px solid #f3f3f3; /* Light grey */
        border-top: 2px solid #3498db; /* Blue */
        border-radius: 50%;
        width: 12px;
        height: 12px;
        animation: spin 2s linear infinite;
      }

      @keyframes spin {
        0% {
          transform: rotate(0deg);
        }
        100% {
          transform: rotate(360deg);
        }
      }
    `;
  }

  constructor() {
    super();

    this.loadUserRoles();

    const api = new RefDataProjectsApi(dorcApiConfiguration);
    api.refDataProjectsGet().subscribe(
      (data: ProjectApiModel[]) => {
        this.setProjects(data);
      },

      error => {
        this.projectsLoading = false;
        this.selectionError =
          retrieveErrorMessage(error) ||
          'Could not load deployment projects. Reload to try again.';
      },
      () => console.log('done loading projects')
    );
  }

  connectedCallback() {
    super.connectedCallback();
    window.addEventListener('keydown', this.boundKeyDown);
  }

  disconnectedCallback() {
    window.removeEventListener('keydown', this.boundKeyDown);
    super.disconnectedCallback();
  }

  private loadUserRoles() {
    const gc = GlobalCache.getInstance();
    if (gc.userRoles === undefined) {
      gc.allRolesResp?.subscribe({
        next: (userRoles: string[]) => {
          this.isAdmin = userRoles.includes('Admin');
        }
      });
    } else {
      this.isAdmin = gc.userRoles.includes('Admin');
    }
  }

  private selectMascotTheme(theme: MascotTheme) {
    this.mascotTheme = theme;
    setDeployMascotThemeOverride(theme);
  }

  sortProjects(a: ProjectApiModel, b: ProjectApiModel): number {
    if (String(a.ProjectName) > String(b.ProjectName)) return 1;
    return -1;
  }

  sortBuildDefinitions(a: DeployArtefactDto, b: DeployArtefactDto): number {
    if (String(a.Name) > String(b.Name)) return 1;
    return -1;
  }

  setProjects(projects: ProjectApiModel[]) {
    const sortedProjects = projects.sort(this.sortProjects);
    this.projects = sortedProjects;
    this.projectsLoading = false;
    if (this.initialProjectId && !this.initialSelectionApplied) {
      this.initialSelectionApplied = true;
      this.selectProject(this.initialProjectId);
    }
  }

  render() {
    return html`
      <div class="scroller">
        ${this.selectionError ? html`<p role="alert">${this.selectionError}</p>` : ''}
        <div
          class="deploy-selector-controls"
          style="display: flex; flex-direction: column; gap: var(--lumo-space-xs); max-width: 600px; margin-left: 10px;"
        >
          <div
            style="display: flex; align-items: center; gap: var(--lumo-space-s);"
          >
            <vaadin-combo-box
              style="flex: 1;"
              @change="${this._projectValueChanged}"
              .items="${this.projects}"
              .selectedItem="${this.project}"
              ${comboBoxRenderer(this._projectsRenderer, [])}
              placeholder="Select Project"
              label="Project"
              item-label-path="ProjectName"
              item-value-path="ProjectId"
              clear-button-visible
            ></vaadin-combo-box>
            ${
              this.projectsLoading
                ? html` <div class="small-loader"></div> `
                : html``
            }
          </div>
          <div
            class="target-mode-toggle"
            role="group"
            aria-label="Deployment target mode"
          >
            <button
              type="button"
              class="target-mode-btn"
              data-mode="ExistingEnvironment"
              aria-pressed="${this.targetMode === 'ExistingEnvironment'
                ? 'true'
                : 'false'}"
              @click="${() => this.setTargetMode('ExistingEnvironment')}"
            >
              Existing Environment
            </button>
            <button
              type="button"
              class="target-mode-btn"
              data-mode="NewEphemeralEnvironment"
              aria-pressed="${this.targetMode === 'NewEphemeralEnvironment'
                ? 'true'
                : 'false'}"
              @click="${() => this.setTargetMode('NewEphemeralEnvironment')}"
            >
              New Ephemeral Environment
            </button>
          </div>
          ${this.targetMode === 'ExistingEnvironment'
            ? html`
                <div
                  style="display: flex; align-items: center; gap: var(--lumo-space-s);"
                >
                  <vaadin-combo-box
                    id="environments"
                    style="flex: 1;"
                    @value-changed="${this._environmentValueChanged}"
                    .items="${this.environments}"
                    placeholder="Select Environment"
                    label="Environment"
                    clear-button-visible
                    item-label-path="EnvironmentName"
                    item-value-path="EnvironmentId"
                  ></vaadin-combo-box>
                  ${this.envsLoading
                    ? html` <div class="small-loader"></div> `
                    : html``}
                </div>
              `
            : nothing}
        </div>
        <div class="deploy-mascot-pane">
          <img
            class="cover"
            src="${getDeployMascotIconPath(new Date(), this.mascotTheme)}"
            alt="Wait to Deploy"
          />
          ${
            this.isAdmin && this.themeSwitcherVisible
              ? html`
                  <div
                    class="mascot-theme-switcher"
                    role="group"
                    aria-label="Mascot theme preview"
                  >
                    ${DEPLOY_MASCOT_THEMES.map(
                      theme => html`
                        <button
                          type="button"
                          class="mascot-theme-btn"
                          aria-pressed="${
                            this.mascotTheme === theme.id ? 'true' : 'false'
                          }"
                          @click="${() => this.selectMascotTheme(theme.id)}"
                        >
                          ${theme.label}
                        </button>
                      `
                    )}
                  </div>
                `
              : nothing
          }
        </div>
        ${this.targetMode === 'ExistingEnvironment'
          ? html`
              <deploy-env
                id="deployEnv"
                .preselectedComponentId="${this.project?.ProjectId ===
                this.initialProjectId
                  ? this.initialComponentId
                  : 0}"
                .project="${this.project}"
                .envName="${this.selectedEnvironmentName}"
              ></deploy-env>
            `
          : this.renderEphemeralPanel()}
        <div></div>
      </div>
    `;
  }

  _projectsRenderer(project: ProjectApiModel) {
    return html`<div>${project.ProjectName}</div>`;
  }

  _projectValueChanged(data: any) {
    if (this.projectsLoading) return;
    this.selectProject(Number(data.target.value));
  }

  private selectProject(projectId: number) {
    this.selectedProjectId = projectId ? String(projectId) : '';
    const proj = this.projects?.find(value => value.ProjectId === projectId);
    if (proj === this.project) return;
    this.project = proj;

    this.clearComboboxSelectedItem('environments');
    this.environments = [];
    this.selectedEnvironmentName = '';
    this.selectionError = '';

    if (this.project !== undefined) {
      const project = this.project;
      this.envsLoading = true;
      const api = new RefDataProjectEnvironmentMappingsApi(
        dorcApiConfiguration
      );
      this.loadEphemeralPolicies(project.ProjectId ?? 0);
      api
        .refDataProjectEnvironmentMappingsGet({
          project: this.project?.ProjectName ?? '',
          includeRead: false
        })
        .subscribe({
          next: (
            templateApiModelEnvironmentApiModel: EnvironmentApiModelTemplateApiModel
          ) => {
            if (this.project !== project) return;
            this.setEnvironments(templateApiModelEnvironmentApiModel);
          },
          error: (err: any) => {
            if (this.project !== project) return;
            this.envsLoading = false;
            this.selectionError =
              retrieveErrorMessage(err) ||
              'Could not load deployable environments.';
          },
          complete: () => {
            console.log('done loading environments');
          }
        });
    } else {
      this.envsLoading = false;
    }
  }

  _environmentValueChanged(data: any) {
    const envId = Number(data.target.value);
    this.environment = this.environments?.find(
      value => value.EnvironmentId === envId
    );
    this.selectedEnvironmentName = this.environment?.EnvironmentName ?? '';
    const deployEnv = this.shadowRoot?.getElementById(
      'deployEnv'
    ) as DeployEnv | null;
    deployEnv?.EnvironmentChange(this.selectedEnvironmentName);
  }

  private setTargetMode(mode: DeploymentTargetMode) {
    this.targetMode = mode;
    this.ephemeralError = '';
    this.ephemeralSuccessMessage = '';
    if (mode === 'NewEphemeralEnvironment' && this.project?.ProjectId) {
      this.loadEphemeralPolicies(this.project.ProjectId);
    }
  }

  private loadEphemeralPolicies(projectId: number) {
    this.ephemeralPolicies = [];
    this.ephemeralError = '';
    if (!projectId) {
      return;
    }
    fetchProjectDeploymentCatalog(projectId)
      .then(catalog => {
        if (this.project?.ProjectId !== projectId) return;
        this.ephemeralPolicies = (catalog.Profiles ?? []).filter(
          p => p.Kind === 'EphemeralPolicy'
        );
        const preferred =
          this.ephemeralPolicies.find(
            p => p.EphemeralBlueprintId === this.selectedEphemeralBlueprintId
          ) ?? this.ephemeralPolicies[0];
        if (preferred) {
          this.applyEphemeralPolicy(preferred);
        }
      })
      .catch(() => {
        // Non-blocking: user can still pick a base environment or manage blueprints.
      });
  }

  private applyEphemeralPolicy(policy: ProjectStackProfile) {
    this.selectedEphemeralBlueprintId = policy.EphemeralBlueprintId ?? null;
    if (policy.BaseEnvironmentName) {
      this.ephemeralBaseEnvironmentName = policy.BaseEnvironmentName;
    }
    if (policy.DefaultTierName) {
      this.ephemeralTierName = policy.DefaultTierName;
    }
    if (policy.DefaultTtlHours) {
      this.ephemeralTtlHours = policy.DefaultTtlHours;
    }
  }

  private get selectedEphemeralPolicy(): ProjectStackProfile | undefined {
    return this.ephemeralPolicies.find(
      p => p.EphemeralBlueprintId === this.selectedEphemeralBlueprintId
    );
  }

  private renderEphemeralPanel() {
    if (!this.project) {
      return html`
        <div class="ephemeral-panel" data-testid="ephemeral-panel">
          <div>Select a project above to spin up an ephemeral environment.</div>
        </div>
      `;
    }

    const nonProdEnvs = (this.environments ?? []).filter(
      e => !e.EnvironmentIsProd && !e.IsEphemeral
    );
    const tierItems = BLUEPRINT_MATRIX_TIERS.map(tier => ({
      value: tier.key,
      label: tier.label
    }));
    const selectedPolicy = this.selectedEphemeralPolicy;
    const blueprintsHref = `/project-blueprints/${encodeURIComponent(this.project.ProjectName ?? '')}`;

    return html`
      <div class="ephemeral-panel" data-testid="ephemeral-panel">
        <div style="display: flex; justify-content: space-between; align-items: center;">
          <strong>New Ephemeral Environment</strong>
          <a
            href="${blueprintsHref}"
            style="font-size: var(--lumo-font-size-s); color: var(--dorc-link-color);"
          >
            Manage Ephemeral Policies
          </a>
        </div>
        ${this.ephemeralPolicies.length > 0
          ? html`
              <vaadin-combo-box
                id="ephemeral-policy"
                label="Ephemeral Policy / Blueprint"
                .items="${this.ephemeralPolicies}"
                item-label-path="Name"
                item-value-path="EphemeralBlueprintId"
                .value="${this.selectedEphemeralBlueprintId != null
                  ? String(this.selectedEphemeralBlueprintId)
                  : ''}"
                @value-changed="${(e: CustomEvent) => {
                  const id = Number((e.detail as { value?: string })?.value);
                  const found = this.ephemeralPolicies.find(
                    p => p.EphemeralBlueprintId === id
                  );
                  if (found) this.applyEphemeralPolicy(found);
                }}"
              ></vaadin-combo-box>
            `
          : html`
              <div style="font-size: var(--lumo-font-size-s); color: var(--lumo-secondary-text-color);">
                No ephemeral policies configured for this project yet.
                <a href="${blueprintsHref}">Create a policy</a> or select a base environment below.
              </div>
            `}
        <div class="ephemeral-panel__row">
          <vaadin-combo-box
            id="ephemeral-base-env"
            label="Base Environment"
            placeholder="Select non-prod base environment"
            .items="${nonProdEnvs}"
            item-label-path="EnvironmentName"
            item-value-path="EnvironmentName"
            .value="${this.ephemeralBaseEnvironmentName}"
            @value-changed="${(e: CustomEvent) => {
              this.ephemeralBaseEnvironmentName =
                (e.detail as { value?: string })?.value ?? '';
            }}"
          ></vaadin-combo-box>
          <vaadin-combo-box
            id="ephemeral-tier"
            label="Tier / Sizing"
            .items="${tierItems}"
            item-label-path="label"
            item-value-path="value"
            .value="${this.ephemeralTierName}"
            @value-changed="${(e: CustomEvent) => {
              this.ephemeralTierName =
                (e.detail as { value?: string })?.value ||
                DEFAULT_EPHEMERAL_TIER;
            }}"
          ></vaadin-combo-box>
        </div>
        <div class="ephemeral-panel__row">
          <vaadin-number-field
            id="ephemeral-ttl"
            label="TTL (hours)"
            min="1"
            max="168"
            step="1"
            .value="${String(this.ephemeralTtlHours)}"
            @value-changed="${(e: CustomEvent) => {
              const parsed = Number((e.detail as { value?: string })?.value);
              if (parsed > 0) this.ephemeralTtlHours = parsed;
            }}"
          ></vaadin-number-field>
          <vaadin-text-field
            id="ephemeral-custom-name"
            label="Custom Name (Optional)"
            placeholder="Auto-generated if left blank"
            .value="${this.ephemeralCustomName}"
            @value-changed="${(e: CustomEvent) => {
              this.ephemeralCustomName =
                (e.detail as { value?: string })?.value ?? '';
            }}"
          ></vaadin-text-field>
        </div>
        ${selectedPolicy?.RequiresBuildArtifact
          ? html`
              <vaadin-text-field
                id="ephemeral-build-num"
                label="Build Number"
                placeholder="Required by selected policy"
                .value="${this.ephemeralBuildNum}"
                @value-changed="${(e: CustomEvent) => {
                  this.ephemeralBuildNum =
                    (e.detail as { value?: string })?.value ?? '';
                }}"
              ></vaadin-text-field>
            `
          : nothing}
        <vaadin-button
          id="provision-ephemeral-btn"
          theme="primary"
          ?disabled="${this.ephemeralProvisioning}"
          @click="${this.provisionEphemeral}"
        >
          ${this.ephemeralProvisioning
            ? 'Provisioning...'
            : 'Provision Ephemeral Environment'}
        </vaadin-button>
        ${this.ephemeralError
          ? html`<div role="alert" style="color: var(--dorc-error-color);">
              ${this.ephemeralError}
            </div>`
          : nothing}
        ${this.ephemeralSuccessMessage
          ? html`
              <div class="ephemeral-status-success" role="status">
                ${this.ephemeralSuccessMessage}
                ${this.ephemeralProvisionedEnvName
                  ? html`
                      —
                      <a
                        href="/environment/${encodeURIComponent(
                          this.ephemeralProvisionedEnvName
                        )}"
                        >Open Environment</a
                      >
                    `
                  : nothing}
              </div>
            `
          : nothing}
      </div>
    `;
  }

  private async provisionEphemeral() {
    if (!this.project?.ProjectName) return;
    this.ephemeralError = '';
    this.ephemeralSuccessMessage = '';
    this.ephemeralProvisionedEnvName = '';
    this.ephemeralProvisioning = true;
    try {
      const result = await executeDeploymentPlan({
        Project: this.project.ProjectName,
        TargetMode: 'NewEphemeralEnvironment',
        BlueprintId: this.selectedEphemeralBlueprintId ?? undefined,
        BaseEnvironmentName: this.ephemeralBaseEnvironmentName || undefined,
        EnvironmentName: this.ephemeralCustomName.trim() || undefined,
        TierName: this.ephemeralTierName,
        TtlHours: this.ephemeralTtlHours,
        BuildNum: this.ephemeralBuildNum.trim() || undefined
      });
      this.ephemeralProvisionedEnvName = result.EnvironmentName ?? '';
      this.ephemeralSuccessMessage = `Provisioning ${
        result.EnvironmentName ?? 'ephemeral environment'
      }${result.RequestId ? ` (Request #${result.RequestId})` : ''}`;
    } catch (err) {
      this.ephemeralError =
        err instanceof Error ? err.message : String(err);
    } finally {
      this.ephemeralProvisioning = false;
    }
  }

  private setEnvironments(data: EnvironmentApiModelTemplateApiModel) {
    this.environments = data.Items?.sort(this.sortEnvironments);
    const envCombo = this.shadowRoot?.getElementById(
      'environments'
    ) as ComboBox;
    if (envCombo && this.environments) {
      envCombo.selectedItem = this.environments[0];
    }
    this.envsLoading = false;
  }

  sortEnvironments(a: EnvironmentApiModel, b: EnvironmentApiModel): number {
    if (String(a.EnvironmentName) > String(b.EnvironmentName)) return 1;
    return -1;
  }

  private clearComboboxSelectedItem(comboName: string) {
    const combo = this.shadowRoot?.getElementById(comboName) as ComboBox;
    if (combo) combo.selectedItem = undefined;
  }
}
