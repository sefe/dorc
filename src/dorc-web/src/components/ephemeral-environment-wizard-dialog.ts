import '@vaadin/button';
import '@vaadin/checkbox';
import '@vaadin/combo-box';
import '@vaadin/dialog';
import {
  dialogFooterRenderer,
  dialogHeaderRenderer,
  dialogRenderer
} from '@vaadin/dialog/lit';
import '@vaadin/icon';
import '../icons/dorc-icons.js';
import { Notification } from '@vaadin/notification';
import '@vaadin/number-field';
import '@vaadin/password-field';
import '@vaadin/text-field';
import { html, LitElement, nothing } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { ref } from 'lit/directives/ref.js';
import type { Subscription } from 'rxjs';
import {
  EnvironmentApiModel,
  EnvironmentTemplateApiModel,
  EphemeralComponentParameterPreviewApiModel,
  EphemeralEnvironmentProvisionRequestApiModel,
  EphemeralEnvironmentProvisionResponseApiModel,
  EphemeralEnvironmentsApi,
  EphemeralEnvironmentTierPreviewResponseApiModel,
  ProjectApiModel,
  RefDataEnvironmentsApi,
  RefDataProjectsApi
} from '../apis/dorc-api';
import { retrieveErrorMessage } from '../helpers/errorMessage-retriever';
import { navigate } from '../router/router';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import { ephemeralEnvironmentWizardDialogStyles } from './ephemeral-environment-wizard-dialog.styles';
import {
  DEFAULT_EPHEMERAL_TIER,
  DEFAULT_MAX_TTL_MINUTES,
  DEFAULT_TTL_MINUTES,
  resolveComponentIsolation,
  WIZARD_TIER_CARDS,
  WIZARD_TTL_PRESETS,
  type WizardTierCardInfo
} from './ephemeral-tier-policy';
import './hegs-json-viewer';
import { HegsJsonViewer } from './hegs-json-viewer';
import { ErrorNotification } from './notifications/error-notification';
import './notifications/error-notification';

export { WIZARD_TIER_CARDS, type WizardTierCardInfo };

const TTL_PRESETS = WIZARD_TTL_PRESETS;

@customElement('ephemeral-environment-wizard-dialog')
export class EphemeralEnvironmentWizardDialog extends LitElement {
  static styles = ephemeralEnvironmentWizardDialogStyles;

  @property({ type: Boolean }) opened = false;

  @state() private projects: ProjectApiModel[] = [];

  @state() private selectedProject: ProjectApiModel | undefined;

  @state() private nonProdEnvironments: EnvironmentApiModel[] = [];

  @state() private templates: EnvironmentTemplateApiModel[] = [];

  @state() private selectedTemplate: EnvironmentTemplateApiModel | undefined;

  @state() private environmentName = '';

  @state() private nameManuallyEdited = false;

  @state() private shortSuffix = 'a1b2';

  @state() private selectedBaseEnvironmentId: number | null = null;

  @state() private selectedTier = DEFAULT_EPHEMERAL_TIER;

  @state() private ttlMinutes = DEFAULT_TTL_MINUTES;

  @state() private runValidationComponents = true;

  @state() private buildNum = '';

  @state() private buildUrl = '';

  @state() private buildText = '';

  @state() private adhocOverrides: Record<string, string> = {};

  @state() private adhocKey = '';

  @state() private adhocValue = '';

  @state() private previewLoading = false;

  @state() private previewData:
    EphemeralEnvironmentTierPreviewResponseApiModel | undefined;

  @state() private previewError = '';

  @state() private isProvisioning = false;

  @state() private templatesLoading = false;

  @state() private templatesLoadFailed = false;

  private previewDebounceTimer: number | undefined;

  private previewSubscription?: Subscription;

  private templatesSubscription?: Subscription;

  private previewRequestSeq = 0;

  public open(context?: {
    projectName?: string;
    baseEnvironmentId?: number;
    templateId?: number;
  }) {
    this.shortSuffix = this.generateShortSuffix();
    this.nameManuallyEdited = false;
    this.buildNum = '';
    this.buildUrl = '';
    this.buildText = '';
    this.previewError = '';
    this.opened = true;

    this.loadInitialData(context);
  }

  public close() {
    this.opened = false;
  }

  private openBlueprintsWorkspace = () => {
    const projectName = this.selectedProject?.ProjectName;
    if (!projectName) {
      return;
    }
    this.opened = false;
    void navigate(
      `/project-envs/${encodeURIComponent(projectName)}/blueprints`
    );
  };

  disconnectedCallback() {
    super.disconnectedCallback();
    if (this.previewDebounceTimer !== undefined) {
      window.clearTimeout(this.previewDebounceTimer);
      this.previewDebounceTimer = undefined;
    }
    this.previewSubscription?.unsubscribe();
    this.previewSubscription = undefined;
    this.templatesSubscription?.unsubscribe();
    this.templatesSubscription = undefined;
  }

  private showError(msg: string) {
    const notification = new ErrorNotification();
    notification.setAttribute('errorMessage', msg);
    this.shadowRoot?.appendChild(notification);
    notification.open();
  }

  private generateShortSuffix(): string {
    return Math.random().toString(36).substring(2, 6);
  }

  private sanitizeSlug(input: string): string {
    return input
      .toLowerCase()
      .replace(/[^a-z0-9]+/g, '-')
      .replace(/^-+|-+$/g, '')
      .slice(0, 24);
  }

  private computeAutoEnvironmentName(
    projectName: string | undefined,
    tier: string
  ): string {
    const projSlug = this.sanitizeSlug(projectName || 'proj') || 'proj';
    const tierSlug = this.sanitizeSlug(tier || 'ephemeral') || 'eph';
    return `${projSlug}-${tierSlug}-eph-${this.shortSuffix}`;
  }

  private maybeUpdateAutoEnvironmentName() {
    if (!this.nameManuallyEdited) {
      this.environmentName = this.computeAutoEnvironmentName(
        this.selectedProject?.ProjectName ?? undefined,
        this.selectedTier
      );
    }
  }

  private regenerateEnvironmentName = () => {
    this.shortSuffix = this.generateShortSuffix();
    this.nameManuallyEdited = false;
    this.environmentName = this.computeAutoEnvironmentName(
      this.selectedProject?.ProjectName ?? undefined,
      this.selectedTier
    );
    this.schedulePreviewRefresh();
  };

  private loadInitialData(context?: {
    projectName?: string;
    baseEnvironmentId?: number;
    templateId?: number;
  }) {
    const projectsApi = new RefDataProjectsApi(dorcApiConfiguration);
    projectsApi.refDataProjectsGet().subscribe({
      next: (projects: ProjectApiModel[]) => {
        const sorted = [...(projects || [])].sort((a, b) =>
          (a.ProjectName ?? '').localeCompare(b.ProjectName ?? '')
        );
        this.projects = sorted;

        if (context?.projectName) {
          const match = sorted.find(
            p =>
              p.ProjectName?.toLowerCase() ===
              context.projectName?.toLowerCase()
          );
          if (match) {
            this.selectProject(match, context.templateId);
            return;
          }
        }
        if (sorted.length > 0 && !this.selectedProject) {
          this.selectProject(sorted[0], context?.templateId);
        }
      },
      error: (err: unknown) => {
        const msg = retrieveErrorMessage(err, 'Failed to load DOrc projects.');
        this.showError(msg);
      }
    });

    const envApi = new RefDataEnvironmentsApi(dorcApiConfiguration);
    envApi.refDataEnvironmentsGet({ env: '' }).subscribe({
      next: (envs: EnvironmentApiModel[]) => {
        // Filter out production environments and ephemeral environments
        this.nonProdEnvironments = (envs || [])
          .filter(e => !e.EnvironmentIsProd && !e.IsEphemeral)
          .sort((a, b) =>
            (a.EnvironmentName ?? '').localeCompare(b.EnvironmentName ?? '')
          );

        const prevBaseId = this.selectedBaseEnvironmentId;
        if (context?.baseEnvironmentId) {
          this.selectedBaseEnvironmentId = context.baseEnvironmentId;
        } else if (
          !this.selectedTemplate &&
          !this.selectedBaseEnvironmentId &&
          this.nonProdEnvironments.length > 0
        ) {
          this.selectedBaseEnvironmentId =
            this.nonProdEnvironments[0].EnvironmentId ?? null;
        }
        if (this.selectedBaseEnvironmentId !== prevBaseId) {
          this.schedulePreviewRefresh(true);
        }
      }
    });
  }

  private selectProject(
    project: ProjectApiModel | undefined,
    selectTemplateId?: number
  ) {
    this.templatesSubscription?.unsubscribe();
    this.templatesSubscription = undefined;
    this.previewSubscription?.unsubscribe();
    this.previewSubscription = undefined;
    if (this.previewDebounceTimer !== undefined) {
      window.clearTimeout(this.previewDebounceTimer);
      this.previewDebounceTimer = undefined;
    }
    this.previewRequestSeq += 1;
    this.previewLoading = false;
    this.previewData = undefined;
    this.previewError = '';
    this.selectedProject = project;
    this.selectedTemplate = undefined;
    this.templates = [];
    this.templatesLoading = Boolean(project?.ProjectId);
    this.templatesLoadFailed = false;
    this.maybeUpdateAutoEnvironmentName();

    if (!project?.ProjectId) {
      return;
    }

    this.loadTemplatesForProject(project.ProjectId, selectTemplateId);
  }

  private loadTemplatesForProject(
    projectId: number,
    selectTemplateId?: number
  ) {
    this.templatesSubscription?.unsubscribe();
    this.previewSubscription?.unsubscribe();
    this.previewSubscription = undefined;
    this.previewRequestSeq++;
    this.previewData = undefined;
    this.previewLoading = true;
    this.templatesLoading = true;
    this.templatesLoadFailed = false;
    const api = new EphemeralEnvironmentsApi(dorcApiConfiguration);
    this.templatesSubscription = api
      .ephemeralEnvironmentsTemplatesGet({ projectId })
      .subscribe({
        next: (list: EnvironmentTemplateApiModel[]) => {
          this.templatesLoading = false;
          this.templates = list || [];
          if (selectTemplateId) {
            const found = this.templates.find(t => t.Id === selectTemplateId);
            if (found) {
              this.applySelectedTemplate(found);
              return;
            }
          }
          if (this.templates.length > 0) {
            this.applySelectedTemplate(this.templates[0]);
          } else {
            this.selectedTemplate = undefined;
            this.schedulePreviewRefresh(true);
          }
        },
        error: (err: unknown) => {
          this.templatesLoading = false;
          this.previewLoading = false;
          this.templatesLoadFailed = true;
          const msg = retrieveErrorMessage(
            err,
            'Failed to load Blueprint Templates.'
          );
          this.showError(msg);
        }
      });
  }

  private applySelectedTemplate(
    template: EnvironmentTemplateApiModel | undefined
  ) {
    const templateChanged = this.selectedTemplate?.Id !== template?.Id;
    this.selectedTemplate = template;
    if (template) {
      if (template.DefaultTier) {
        this.selectedTier = template.DefaultTier.toLowerCase();
      }
      this.selectedBaseEnvironmentId = template.BaseEnvironmentId ?? null;
      if (template.DefaultTtlMinutes && template.DefaultTtlMinutes > 0) {
        this.ttlMinutes = template.DefaultTtlMinutes;
      }
      this.maybeUpdateAutoEnvironmentName();
    }
    this.schedulePreviewRefresh(templateChanged);
  }

  private selectTier(tier: string) {
    const tierChanged = this.selectedTier !== tier;
    this.selectedTier = tier;
    this.maybeUpdateAutoEnvironmentName();
    this.schedulePreviewRefresh(tierChanged);
  }

  private addAdhocOverride = () => {
    const key = this.adhocKey.trim();
    if (!key) {
      return;
    }
    this.adhocOverrides = {
      ...this.adhocOverrides,
      [key]: this.adhocValue
    };
    this.adhocKey = '';
    this.adhocValue = '';
    this.schedulePreviewRefresh();
  };

  private removeAdhocOverride(key: string) {
    const next = { ...this.adhocOverrides };
    delete next[key];
    this.adhocOverrides = next;
    this.schedulePreviewRefresh();
  }

  private isSensitiveOverrideKey(key: string): boolean {
    const colonIdx = key.lastIndexOf(':');
    const dotIdx = colonIdx < 0 ? key.indexOf('.') : -1;
    const sepIdx = colonIdx >= 0 ? colonIdx : dotIdx;
    const compPrefix =
      colonIdx >= 0 ? key.slice(0, colonIdx).trim().toLowerCase() : '';
    const bareKey = (sepIdx >= 0 ? key.slice(sepIdx + 1) : key)
      .trim()
      .toLowerCase();
    if (!bareKey) {
      return false;
    }
    if (
      bareKey.includes('password') ||
      bareKey.includes('secret') ||
      bareKey.includes('token') ||
      bareKey.includes('apikey') ||
      bareKey.includes('api_key') ||
      bareKey.includes('private_key') ||
      bareKey.includes('connection_string') ||
      bareKey.endsWith('_key')
    ) {
      return true;
    }
    const matchingPreviews = (this.previewData?.ComponentPreviews ?? []).filter(
      cp => !compPrefix || (cp.ComponentName ?? '').toLowerCase() === compPrefix
    );
    const matchingEntries = matchingPreviews.flatMap(cp =>
      Object.entries(cp.ResolvedParameters ?? {}).filter(
        ([paramName]) => paramName.toLowerCase() === bareKey
      )
    );
    if (matchingEntries.some(([, val]) => val === '***REDACTED***')) {
      return true;
    }
    if (
      this.previewLoading ||
      !this.previewData ||
      Boolean(this.previewError)
    ) {
      return true;
    }
    return false;
  }

  private formatAdhocOverrideValue(key: string, value: string): string {
    return this.isSensitiveOverrideKey(key) ? '***REDACTED***' : value;
  }

  private schedulePreviewRefresh(invalidatePreview = false) {
    this.previewSubscription?.unsubscribe();
    this.previewSubscription = undefined;
    this.previewRequestSeq++;
    if (invalidatePreview) {
      this.previewData = undefined;
    }
    this.previewError = '';
    this.previewLoading = Boolean(this.selectedProject?.ProjectId);
    if (this.previewDebounceTimer !== undefined) {
      window.clearTimeout(this.previewDebounceTimer);
    }
    this.previewDebounceTimer = window.setTimeout(() => {
      this.fetchTierParameterPreview();
    }, 180);
  }

  private fetchTierParameterPreview() {
    this.previewSubscription?.unsubscribe();
    this.previewSubscription = undefined;
    const requestSeq = ++this.previewRequestSeq;

    if (!this.selectedProject?.ProjectId) {
      this.previewLoading = false;
      this.previewData = undefined;
      return;
    }

    this.previewLoading = true;
    this.previewError = '';

    const api = new EphemeralEnvironmentsApi(dorcApiConfiguration);
    this.previewSubscription = api
      .ephemeralEnvironmentsPreviewTierParametersPost({
        ephemeralEnvironmentTierPreviewRequestApiModel: {
          ProjectId: this.selectedProject.ProjectId,
          TemplateId: this.selectedTemplate?.Id ?? null,
          BaseEnvironmentId: this.getEffectiveBaseEnvironmentIdPayload(),
          EnvironmentName:
            this.environmentName.trim() || 'preview-ephemeral-env',
          EnvironmentTier: this.selectedTier,
          ParameterOverrides:
            Object.keys(this.adhocOverrides).length > 0
              ? this.adhocOverrides
              : null
        }
      })
      .subscribe({
        next: (res: EphemeralEnvironmentTierPreviewResponseApiModel) => {
          if (requestSeq !== this.previewRequestSeq) {
            return;
          }
          this.previewLoading = false;
          this.previewData = res;
        },
        error: (err: unknown) => {
          if (requestSeq !== this.previewRequestSeq) {
            return;
          }
          this.previewLoading = false;
          this.previewData = undefined;
          this.previewError = retrieveErrorMessage(
            err,
            'Unable to resolve tier parameter preview.'
          );
        }
      });
  }

  private getEffectiveBaseEnvironmentIdPayload(): number | null {
    if (this.selectedBaseEnvironmentId !== null) {
      return this.selectedBaseEnvironmentId;
    }
    return this.selectedTemplate?.BaseEnvironmentId ? 0 : null;
  }

  private getEffectiveMaxTtlMinutes(): number {
    return this.selectedTemplate?.MaxTtlMinutes &&
      this.selectedTemplate.MaxTtlMinutes > 0
      ? this.selectedTemplate.MaxTtlMinutes
      : DEFAULT_MAX_TTL_MINUTES;
  }

  private isTtlValid(): boolean {
    const maxCap = this.getEffectiveMaxTtlMinutes();
    return this.ttlMinutes >= 1 && this.ttlMinutes <= maxCap;
  }

  private submitProvision = () => {
    if (!this.selectedProject?.ProjectId) {
      this.showError('Please select a Project.');
      return;
    }
    const envName = this.environmentName.trim();
    if (!envName) {
      this.showError('Please provide an Environment Name.');
      return;
    }
    if (!this.isTtlValid()) {
      this.showError(
        `TTL must be between 1 and ${this.getEffectiveMaxTtlMinutes()} minutes.`
      );
      return;
    }

    this.isProvisioning = true;
    const api = new EphemeralEnvironmentsApi(dorcApiConfiguration);
    const provisionPayload: EphemeralEnvironmentProvisionRequestApiModel = {
      ProjectId: this.selectedProject.ProjectId,
      TemplateId: this.selectedTemplate?.Id ?? null,
      BaseEnvironmentId: this.getEffectiveBaseEnvironmentIdPayload(),
      EnvironmentName: envName,
      EnvironmentTier: this.selectedTier,
      TtlMinutes: this.ttlMinutes,
      RunValidationComponents: this.runValidationComponents,
      BuildNum: this.buildNum.trim() || undefined,
      BuildUrl: this.buildUrl.trim() || undefined,
      BuildText: this.buildText.trim() || undefined,
      ParameterOverrides:
        Object.keys(this.adhocOverrides).length > 0 ? this.adhocOverrides : null
    };
    api
      .ephemeralEnvironmentsProvisionPost({
        ephemeralEnvironmentProvisionRequestApiModel: provisionPayload
      })
      .subscribe({
        next: (resp: EphemeralEnvironmentProvisionResponseApiModel) => {
          this.isProvisioning = false;
          const state = resp.Environment?.EphemeralState || 'Provisioning';
          const reqIds = (resp.ProvisionRequestIds || []).join(', #') || 'N/A';

          Notification.show(
            `Ephemeral environment '${envName}' created (${state}) — provisioning request #${reqIds} submitted.`,
            {
              theme: 'success',
              position: 'bottom-start',
              duration: 6000
            }
          );

          this.dispatchEvent(
            new CustomEvent('environment-created', {
              detail: {
                environment: resp.Environment,
                provisionResponse: resp
              },
              bubbles: true,
              composed: true
            })
          );

          this.opened = false;
          if (resp.Environment?.EnvironmentName) {
            void navigate(
              `/environment/${encodeURIComponent(resp.Environment.EnvironmentName)}/monitor`
            );
          }
        },
        error: (err: unknown) => {
          this.isProvisioning = false;
          const msg = retrieveErrorMessage(
            err,
            'Failed to provision temporary ephemeral environment.'
          );
          this.showError(msg);
        }
      });
  };

  private renderDialogHeader = () => html`
    <div style="display: flex; align-items: center; gap: 8px;">
      <vaadin-icon
        icon="dorc:environment-history"
        style="color: var(--lumo-primary-color); width: 20px; height: 20px;"
      ></vaadin-icon>
      <span style="font-weight: 700; font-size: 1.05rem;">
        Spin Up Temporary Environment
      </span>
    </div>
  `;

  private renderComponentPreviewCard(
    comp: EphemeralComponentParameterPreviewApiModel
  ) {
    const paramsObj = comp.ResolvedParameters || {};
    const isolation = resolveComponentIsolation(comp);
    const forcedInvariantEntries = Object.entries(comp.ForcedInvariants ?? {});

    return html`
      <div class="preview-comp-card">
        <div class="preview-comp-header">
          <span class="preview-comp-title">
            ${comp.ComponentName || `Component #${comp.ComponentId}`}
            ${
              comp.TemplateName
                ? html`<span
                    style="font-weight: 400; color: var(--dorc-text-secondary); font-size: 0.78rem;"
                  >
                    (${comp.TemplateName})
                  </span>`
                : nothing
            }
          </span>
          <div class="preview-badges">
            <span
              class="badge ${isolation.badgeClass}"
              title=${isolation.tooltip}
            >
              ${isolation.label}
            </span>
            ${
              forcedInvariantEntries.length > 0
                ? forcedInvariantEntries.map(
                    ([invKey, invVal]) => html`
                      <span
                        class="badge badge-safety"
                        title="Forced non-prod safety invariant"
                      >
                        ${invKey} = ${invVal ?? 'false'}
                      </span>
                    `
                  )
                : html`
                    <span
                      class="badge badge-safety"
                      title="Forced non-prod safety invariant"
                    >
                      termination_protection = false
                    </span>
                  `
            }
          </div>
        </div>
        <div class="json-viewer-box">
          <hegs-json-viewer
            .data=${paramsObj}
            ${ref((el?: Element) => {
              if (el) {
                setTimeout(() => (el as HegsJsonViewer).expandAll(), 0);
              }
            })}
          ></hegs-json-viewer>
        </div>
      </div>
    `;
  }

  private renderDialogBody = () => {
    const maxTtlCap = this.getEffectiveMaxTtlMinutes();
    const ttlValid = this.isTtlValid();
    const expiryDate = new Date(Date.now() + this.ttlMinutes * 60 * 1000);
    const expiryUtcStr = expiryDate.toUTCString();
    const expiryLocalStr = expiryDate.toLocaleString();
    const componentPreviews = this.previewData?.ComponentPreviews || [];

    return html`
      <div class="wizard-container">
        <!-- 1. Project & Blueprint Template Selector -->
        <div class="section-card">
          <div class="section-header">
            <h3 class="section-title">
              <span class="step-num">1</span>
              Project &amp; Blueprint Template
            </h3>
            <div class="section-actions">
              <vaadin-button
                theme="small tertiary"
                ?disabled=${!this.selectedProject?.ProjectName}
                @click=${this.openBlueprintsWorkspace}
              >
                <vaadin-icon icon="dorc:bundles" slot="prefix"></vaadin-icon>
                Manage Blueprints
              </vaadin-button>
            </div>
          </div>

          <div class="form-grid-2">
            <vaadin-combo-box
              label="Project"
              item-label-path="ProjectName"
              item-value-path="ProjectId"
              .items=${this.projects}
              .selectedItem=${this.selectedProject ?? null}
              @selected-item-changed=${(
                e: CustomEvent<{ value: ProjectApiModel | null | undefined }>
              ) => {
                if (
                  e.detail.value &&
                  e.detail.value.ProjectId !== this.selectedProject?.ProjectId
                ) {
                  this.selectProject(e.detail.value);
                }
              }}
            ></vaadin-combo-box>

            <vaadin-combo-box
              label="Blueprint Template"
              placeholder="Select a Blueprint Template"
              item-label-path="Name"
              item-value-path="Id"
              clear-button-visible
              .items=${this.templates}
              .selectedItem=${this.selectedTemplate ?? null}
              @selected-item-changed=${(
                e: CustomEvent<{
                  value: EnvironmentTemplateApiModel | null | undefined;
                }>
              ) => {
                const next = e.detail.value ?? undefined;
                if (next?.Id !== this.selectedTemplate?.Id) {
                  this.applySelectedTemplate(next);
                }
              }}
            ></vaadin-combo-box>
          </div>

          ${
            this.selectedTemplate
              ? html`
                  <div class="blueprint-summary">
                    <div class="blueprint-summary-top">
                      <span class="blueprint-summary-title">
                        ${this.selectedTemplate.Name}
                      </span>
                      <div class="blueprint-meta-chips">
                        <span class="blueprint-meta-chip">
                          Default Tier:
                          ${(
                            this.selectedTemplate.DefaultTier || 'ephemeral'
                          ).toUpperCase()}
                        </span>
                        <span class="blueprint-meta-chip">
                          Provision Components:
                          ${
                            (this.selectedTemplate.ProvisionComponentIds || [])
                              .length
                          }
                        </span>
                        <span class="blueprint-meta-chip">
                          Validation Components:
                          ${
                            (this.selectedTemplate.ValidationComponentIds || [])
                              .length
                          }
                        </span>
                        ${
                          (this.selectedTemplate.TeardownComponentIds || [])
                            .length > 0
                            ? html`
                                <span class="blueprint-meta-chip">
                                  Teardown Components:
                                  ${
                                    (
                                      this.selectedTemplate
                                        .TeardownComponentIds || []
                                    ).length
                                  }
                                </span>
                              `
                            : nothing
                        }
                        <span class="blueprint-meta-chip">
                          TTL Cap:
                          ${this.selectedTemplate.MaxTtlMinutes || 1440}m
                        </span>
                      </div>
                    </div>
                    ${
                      this.selectedTemplate.Description
                        ? html`<span class="blueprint-summary-desc"
                            >${this.selectedTemplate.Description}</span
                          >`
                        : nothing
                    }
                  </div>
                `
              : !this.templatesLoading &&
                  !this.templatesLoadFailed &&
                  this.selectedProject &&
                  this.templates.length === 0
                ? html`
                    <div class="info-banner">
                      <vaadin-icon icon="dorc:info"></vaadin-icon>
                      <span>
                        No Blueprint Templates are saved for
                        <strong>${this.selectedProject.ProjectName}</strong>
                        yet. Click <strong>Manage Blueprints</strong> above to
                        author or capture a reusable blueprint, or continue
                        below using project defaults.
                      </span>
                    </div>
                  `
                : nothing
          }
        </div>

        <!-- 2. Environment Identity & Inheritance -->
        <div class="section-card">
          <div class="section-header">
            <h3 class="section-title">
              <span class="step-num">2</span>
              Environment Identity &amp; Non-Prod Inheritance
            </h3>
          </div>

          <div class="form-grid-2">
            <vaadin-text-field
              label="Ephemeral Environment Name"
              helper-text="Auto-generated non-prod identifier ({project}-{tier}-eph-{short})"
              required
              .value=${this.environmentName}
              @input=${(e: Event) => {
                const target = e.target as HTMLInputElement;
                this.environmentName = target.value;
                this.nameManuallyEdited = true;
                this.schedulePreviewRefresh();
              }}
            >
              <button
                type="button"
                slot="suffix"
                class="inline-refresh-btn"
                title="Regenerate short environment name"
                aria-label="Regenerate short environment name"
                @click=${this.regenerateEnvironmentName}
              >
                <vaadin-icon icon="dorc:refresh"></vaadin-icon>
              </button>
            </vaadin-text-field>

            <vaadin-combo-box
              label="Base Environment (Non-Prod Parent)"
              helper-text="Production environments are excluded by safety policy"
              item-label-path="EnvironmentName"
              item-value-path="EnvironmentId"
              clear-button-visible
              .items=${this.nonProdEnvironments}
              .selectedItem=${
                this.nonProdEnvironments.find(
                  env => env.EnvironmentId === this.selectedBaseEnvironmentId
                ) ?? null
              }
              @selected-item-changed=${(
                e: CustomEvent<{
                  value: EnvironmentApiModel | null | undefined;
                }>
              ) => {
                const nextId = e.detail.value?.EnvironmentId ?? null;
                if (nextId !== this.selectedBaseEnvironmentId) {
                  this.selectedBaseEnvironmentId = nextId;
                  this.schedulePreviewRefresh(true);
                }
              }}
            ></vaadin-combo-box>
          </div>

          <div class="info-banner">
            <vaadin-icon icon="dorc:deployment-tree"></vaadin-icon>
            <span>
              <strong>Property &amp; Credential Inheritance:</strong> The
              temporary environment links to the selected Base Environment via
              <code>ParentId</code>. Cloud credentials, shared Aiven/Kafka host
              endpoints, and base configuration variables inherit automatically
              while tier-weighted overrides are scoped to this child
              environment.
            </span>
          </div>
        </div>

        <!-- 3. Tier Sizing Profile Selector -->
        <div class="section-card">
          <div class="section-header">
            <h3 class="section-title">
              <span class="step-num">3</span>
              Tier Sizing Profile &amp; Isolation Strategy
            </h3>
          </div>

          <div
            class="tier-grid"
            role="radiogroup"
            aria-label="Tier Sizing Profile"
          >
            ${WIZARD_TIER_CARDS.map(card => {
              const isSelected =
                this.selectedTier === card.tier ||
                (card.tier === 'it' && this.selectedTier === 'in');
              const pillClass =
                card.strategyType === 'shared'
                  ? 'strategy-shared'
                  : card.strategyType === 'dedicated'
                    ? 'strategy-dedicated'
                    : 'strategy-preprod';
              return html`
                <button
                  type="button"
                  class="tier-card ${isSelected ? 'selected' : ''}"
                  role="radio"
                  aria-checked=${isSelected ? 'true' : 'false'}
                  @click=${() => this.selectTier(card.tier)}
                >
                  <div class="tier-card-top">
                    <span class="tier-card-title">${card.title}</span>
                    <span class="strategy-pill ${pillClass}">
                      ${card.strategyBadge}
                    </span>
                  </div>
                  <p class="tier-card-desc">${card.summary}</p>
                  <ul class="tier-spec-list">
                    ${card.specs.map(spec => html`<li>${spec}</li>`)}
                  </ul>
                </button>
              `;
            })}
          </div>
        </div>

        <!-- 4. TTL Duration & Expiry Policy -->
        <div class="section-card">
          <div class="section-header">
            <h3 class="section-title">
              <span class="step-num">4</span>
              TTL Duration &amp; Automated Reaper Policy
            </h3>
            <span
              style="font-size: 0.78rem; color: var(--dorc-text-secondary);"
            >
              Policy Cap: Max ${maxTtlCap} minutes
              (${Math.round((maxTtlCap / 60) * 10) / 10}h)
            </span>
          </div>

          <div class="ttl-row">
            <div class="ttl-pills">
              ${TTL_PRESETS.map(
                preset => html`
                  <button
                    type="button"
                    class="ttl-pill ${
                      this.ttlMinutes === preset.minutes ? 'active' : ''
                    }"
                    ?disabled=${preset.minutes > maxTtlCap}
                    @click=${() => {
                      this.ttlMinutes = preset.minutes;
                    }}
                  >
                    ${preset.label}
                  </button>
                `
              )}
            </div>

            <vaadin-number-field
              label="Custom TTL (minutes)"
              min="1"
              .max=${maxTtlCap}
              step="15"
              .value=${String(this.ttlMinutes)}
              @value-changed=${(e: CustomEvent<{ value: string }>) => {
                const parsed = Number.parseInt(e.detail.value, 10);
                if (!Number.isNaN(parsed)) {
                  this.ttlMinutes = parsed;
                }
              }}
            ></vaadin-number-field>

            <vaadin-checkbox
              label="Run Validation / Smoke Test Components after provisioning"
              ?checked=${this.runValidationComponents}
              @checked-changed=${(e: CustomEvent<{ value: boolean }>) => {
                this.runValidationComponents = Boolean(e.detail.value);
              }}
            ></vaadin-checkbox>
          </div>

          <div class="form-grid-2">
            <vaadin-text-field
              label="Build Number / Tag (Optional)"
              placeholder="e.g. 20261114.1 or v1.4.2-rc1"
              helper-text="Optional build number or tag for artifact-backed or validation components"
              clear-button-visible
              .value=${this.buildNum}
              @value-changed=${(e: CustomEvent<{ value: string }>) => {
                this.buildNum = e.detail.value ?? '';
              }}
            ></vaadin-text-field>
            <vaadin-text-field
              label="Build Artifact URL (Optional)"
              placeholder="e.g. https://dev.azure.com/... or UNC/drop path"
              helper-text="Optional build artifact URI or drop location"
              clear-button-visible
              .value=${this.buildUrl}
              @value-changed=${(e: CustomEvent<{ value: string }>) => {
                this.buildUrl = e.detail.value ?? '';
              }}
            ></vaadin-text-field>
          </div>
          <div class="form-grid-1" style="margin-top: 8px;">
            <vaadin-text-field
              label="Build Definition / Workflow Name (Optional)"
              placeholder="e.g. CI-Pipeline or deploy.yml"
              helper-text="Optional Azure DevOps build definition or GitHub Actions workflow name"
              clear-button-visible
              .value=${this.buildText}
              @value-changed=${(e: CustomEvent<{ value: string }>) => {
                this.buildText = e.detail.value ?? '';
              }}
            ></vaadin-text-field>
          </div>
          ${
            !ttlValid
              ? html`
                  <div class="warning-banner">
                    <vaadin-icon icon="dorc:warning"></vaadin-icon>
                    <span>
                      Requested TTL (${this.ttlMinutes}m) exceeds the Blueprint
                      Template policy cap of ${maxTtlCap} minutes.
                    </span>
                  </div>
                `
              : html`
                  <div class="expiry-summary">
                    <span>
                      <strong>Calculated Expiry:</strong> ${expiryUtcStr}
                      (Local: ${expiryLocalStr})
                    </span>
                    <span>
                      <vaadin-icon
                        icon="dorc:config-options"
                        style="width: 14px; height: 14px;"
                      ></vaadin-icon>
                      <code>Dorc.Monitor</code> reaper automatically queues
                      reverse-order <code>terraform destroy</code> upon expiry.
                    </span>
                  </div>
                `
          }
        </div>

        <!-- 5. Live Tier-Weighted Parameter Preview -->
        <div class="section-card">
          <div class="section-header">
            <h3 class="section-title">
              <span class="step-num">5</span>
              Live Tier-Weighted Parameter Preview
            </h3>
            <vaadin-button
              theme="small tertiary"
              ?disabled=${this.previewLoading}
              @click=${() => this.fetchTierParameterPreview()}
            >
              <vaadin-icon icon="dorc:refresh" slot="prefix"></vaadin-icon>
              Refresh Preview
            </vaadin-button>
          </div>

          <div class="kv-row">
            <vaadin-text-field
              label="Ad-Hoc Override Parameter"
              placeholder="e.g. kafka_partitions"
              .value=${this.adhocKey}
              @value-changed=${(e: CustomEvent<{ value: string }>) => {
                this.adhocKey = e.detail.value;
              }}
            ></vaadin-text-field>
            ${
              this.isSensitiveOverrideKey(this.adhocKey)
                ? html`
                    <vaadin-password-field
                      label="Override Value"
                      placeholder="e.g. 3"
                      data-sensitive="true"
                      .value=${this.adhocValue}
                      @value-changed=${(e: CustomEvent<{ value: string }>) => {
                        this.adhocValue = e.detail.value;
                      }}
                    ></vaadin-password-field>
                  `
                : html`
                    <vaadin-text-field
                      label="Override Value"
                      placeholder="e.g. 3"
                      data-sensitive="false"
                      .value=${this.adhocValue}
                      @value-changed=${(e: CustomEvent<{ value: string }>) => {
                        this.adhocValue = e.detail.value;
                      }}
                    ></vaadin-text-field>
                  `
            }
            <vaadin-button theme="small" @click=${this.addAdhocOverride}>
              Add Override
            </vaadin-button>
          </div>

          ${
            Object.keys(this.adhocOverrides).length > 0
              ? html`
                  <div class="override-chips">
                    ${Object.entries(this.adhocOverrides).map(
                      ([k, v]) => html`
                        <span class="override-chip">
                          <code
                            >${k} = ${this.formatAdhocOverrideValue(k, v)}</code
                          >
                          <button
                            type="button"
                            title="Remove override"
                            @click=${() => this.removeAdhocOverride(k)}
                          >
                            &times;
                          </button>
                        </span>
                      `
                    )}
                  </div>
                `
              : nothing
          }
          ${
            this.previewError
              ? html`<div class="warning-banner">${this.previewError}</div>`
              : nothing
          }
          ${
            componentPreviews.length > 0
              ? html`
                  <div class="preview-list">
                    ${componentPreviews.map(comp =>
                      this.renderComponentPreviewCard(comp)
                    )}
                  </div>
                `
              : html`
                  <div class="json-viewer-box">
                    <div
                      style="font-size: 0.78rem; font-weight: 600; margin-bottom: 6px; color: #cbd5e1;"
                    >
                      Tier Default Resolved Parameters
                      (${this.previewData?.EnvironmentTier || this.selectedTier})
                    </div>
                    <hegs-json-viewer
                      .data=${{
                        environment_tier:
                          this.previewData?.EnvironmentTier ||
                          this.selectedTier,
                        termination_protection: 'false',
                        service_termination_protection: 'false',
                        ...Object.fromEntries(
                          Object.entries(this.adhocOverrides).map(([k, v]) => [
                            k,
                            this.formatAdhocOverrideValue(k, v)
                          ])
                        )
                      }}
                      ${ref((el?: Element) => {
                        if (el) {
                          setTimeout(
                            () => (el as HegsJsonViewer).expandAll(),
                            0
                          );
                        }
                      })}
                    ></hegs-json-viewer>
                  </div>
                `
          }
        </div>
      </div>
    `;
  };

  private renderDialogFooter = () => {
    const canProvision =
      Boolean(this.selectedProject?.ProjectId) &&
      !this.templatesLoading &&
      !this.templatesLoadFailed &&
      !this.previewLoading &&
      !this.previewError &&
      Boolean(this.previewData) &&
      (this.templates.length === 0 || Boolean(this.selectedTemplate?.Id)) &&
      Boolean(this.environmentName.trim()) &&
      this.isTtlValid() &&
      !this.isProvisioning;

    return html`
      <div class="wizard-footer">
        <span style="font-size: 0.78rem; color: var(--dorc-text-secondary);">
          Non-production ephemeral plans auto-approve during provisioning &amp;
          teardown.
        </span>
        <div class="wizard-footer-right">
          <vaadin-button
            theme="tertiary"
            ?disabled=${this.isProvisioning}
            @click=${() => {
              this.opened = false;
            }}
          >
            Cancel
          </vaadin-button>
          <vaadin-button
            theme="primary"
            ?disabled=${!canProvision}
            @click=${this.submitProvision}
          >
            <vaadin-icon icon="dorc:play" slot="prefix"></vaadin-icon>
            ${
              this.isProvisioning
                ? 'Spinning Up Environment...'
                : 'Spin Up Environment'
            }
          </vaadin-button>
        </div>
      </div>
    `;
  };

  render() {
    return html`
      <vaadin-dialog
        aria-label="Spin Up Temporary Environment"
        theme="wide"
        draggable
        .opened=${this.opened}
        @opened-changed=${(e: CustomEvent<{ value: boolean }>) => {
          this.opened = e.detail.value;
        }}
        ${dialogHeaderRenderer(this.renderDialogHeader, [])}
        ${dialogRenderer(this.renderDialogBody, [
          this.projects,
          this.selectedProject,
          this.nonProdEnvironments,
          this.templates,
          this.templatesLoading,
          this.templatesLoadFailed,
          this.selectedTemplate,
          this.environmentName,
          this.selectedBaseEnvironmentId,
          this.selectedTier,
          this.ttlMinutes,
          this.runValidationComponents,
          this.buildNum,
          this.buildUrl,
          this.buildText,
          this.adhocOverrides,
          this.adhocKey,
          this.adhocValue,
          this.previewLoading,
          this.previewData,
          this.previewError
        ])}
        ${dialogFooterRenderer(this.renderDialogFooter, [
          this.selectedProject,
          this.templatesLoading,
          this.templatesLoadFailed,
          this.previewLoading,
          this.previewData,
          this.previewError,
          this.templates,
          this.environmentName,
          this.ttlMinutes,
          this.selectedTemplate,
          this.isProvisioning
        ])}
      ></vaadin-dialog>
    `;
  }
}
