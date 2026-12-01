import { columnBodyRenderer } from '@vaadin/grid/lit';
import { comboBoxRenderer } from '@vaadin/combo-box/lit';
import '@vaadin/button';
import '@vaadin/combo-box';
import { ComboBox } from '@vaadin/combo-box';
import '@vaadin/details';
import '@vaadin/dialog';
import '@vaadin/confirm-dialog';
import '@vaadin/grid/vaadin-grid';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/horizontal-layout';
import '@vaadin/icon';
import '../../icons/dorc-icons.js';
import '@vaadin/notification';
import '@vaadin/text-field';
import { TextField } from '@vaadin/text-field';
import { css, LitElement, nothing, PropertyValues } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import {
  ComponentApiModel,
  DeployArtefactDto,
  DeployComponentDto,
  DeploymentDefinitionsApi,
  GetDeploymentDefinitionsResponse,
  PropertiesApi,
  PropertyApiModel,
  RequestApi,
  RequestProperty,
  RequestStatusDto
} from '../../apis/dorc-api';
import type {
  ProjectApiModel,
  PropertyResolutionTraceApiModel,
  RequestPostRequest
} from '../../apis/dorc-api';
import '../hegs-json-viewer';
import './property-override-controls';
import { ErrorNotification } from '../notifications/error-notification';
import './component-tree/hegs-tree';
import { HegsTree } from './component-tree/hegs-tree';
import { TreeNode } from './component-tree/TreeNode';
import { SuccessfulDeployNotification } from './notifications/successful-deploy-notification';
import { HegsJsonViewer } from '../hegs-json-viewer';
import { parseScriptPathValue } from '../../helpers/generic-scripts';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import { defaultPropertyResolutionClientCache } from '../../variable-resolution/property-resolution-client-cache';
import {
  extractReferencedPropertyNames,
  parsePropertyTokens
} from '../../variable-resolution/property-token-parser';
import { lookupTrace } from '../../variable-resolution/resolution-presentation';

type ConfirmDialogWithOverlay = HTMLElement & {
  _overlayElement?: HTMLElement;
};

export interface PreflightResolutionSummary {
  totalReferencedCount: number;
  unresolvedVariableNames: string[];
  fallbackToDefaultVariableNames: string[];
  resolvedInEnvironmentVariableNames: string[];
}

function collectSelectedLeafTreeNodes(
  nodes: TreeNode[] | undefined
): TreeNode[] {
  if (!nodes || nodes.length === 0) {
    return [];
  }
  const selected: TreeNode[] = [];
  const visit = (items: TreeNode[]) => {
    for (const node of items) {
      if (node.disabled) {
        continue;
      }
      if (node.children && node.children.length > 0) {
        if (node.checked && !hasDisabledDescendant(node)) {
          selected.push(node);
        }
        visit(node.children);
      } else if (node.checked) {
        selected.push(node);
      }
    }
  };
  visit(nodes);
  return selected;
}

function hasDisabledDescendant(node: TreeNode): boolean {
  if (!node.children || node.children.length === 0) {
    return false;
  }
  return node.children.some(
    child => Boolean(child.disabled) || hasDisabledDescendant(child)
  );
}

export function collectDeployReferencedVariables(
  requestDto: unknown,
  propertyOverrides: RequestProperty[] | undefined,
  componentNodes: TreeNode[] | undefined,
  componentDefinitionsById?: ReadonlyMap<number, ComponentApiModel>
): string[] {
  const seen = new Set<string>();
  const ordered: string[] = [];

  const addName = (candidate: string | null | undefined) => {
    const trimmed = candidate?.trim();
    if (!trimmed || seen.has(trimmed)) {
      return;
    }
    seen.add(trimmed);
    ordered.push(trimmed);
  };

  if (requestDto !== undefined) {
    for (const name of extractReferencedPropertyNames(
      requestDto,
      'deploy-request'
    )) {
      addName(name);
    }
  }

  for (const override of propertyOverrides ?? []) {
    if (typeof override.PropertyValue === 'string') {
      for (const token of parsePropertyTokens(
        override.PropertyValue,
        'standard'
      )) {
        if (token.kind === 'property') {
          addName(token.propertyName);
        }
      }
    }
  }

  if (componentNodes && componentNodes.length > 0) {
    for (const name of extractReferencedPropertyNames(
      componentNodes,
      'deploy-request'
    )) {
      addName(name);
    }

    if (componentDefinitionsById && componentDefinitionsById.size > 0) {
      const selectedNodes = collectSelectedLeafTreeNodes(componentNodes);
      for (const selectedNode of selectedNodes) {
        const compDef = componentDefinitionsById.get(selectedNode.id);
        if (!compDef?.ScriptPath) {
          continue;
        }
        const parsedScript = parseScriptPathValue(compDef.ScriptPath);
        for (const arg of parsedScript.arguments) {
          for (const token of parsePropertyTokens(arg.value, 'brace-only')) {
            if (token.kind === 'property') {
              addName(token.propertyName);
            }
          }
        }
      }
    }
  }

  return ordered;
}

export function computePreflightResolutionSummary(
  referencedNames: string[],
  tracesByProperty: Map<string, PropertyResolutionTraceApiModel>
): PreflightResolutionSummary {
  const unresolvedVariableNames: string[] = [];
  const fallbackToDefaultVariableNames: string[] = [];
  const resolvedInEnvironmentVariableNames: string[] = [];

  for (const name of referencedNames) {
    const trace = lookupTrace(tracesByProperty, name);
    if (!trace || trace.Source === 'Unresolved') {
      unresolvedVariableNames.push(name);
      continue;
    }

    const diag = trace.Diagnostic ?? 'Ok';
    if (
      diag === 'MissingInScope' ||
      diag === 'CircularReference' ||
      diag === 'ExpressionBlockedByOverride' ||
      diag === 'ScopeResolutionError'
    ) {
      unresolvedVariableNames.push(name);
    } else if (
      diag === 'FallbackToDefault' ||
      trace.Source === 'GlobalDefault'
    ) {
      fallbackToDefaultVariableNames.push(name);
    } else {
      resolvedInEnvironmentVariableNames.push(name);
    }
  }

  return {
    totalReferencedCount: referencedNames.length,
    unresolvedVariableNames,
    fallbackToDefaultVariableNames,
    resolvedInEnvironmentVariableNames
  };
}

@customElement('deploy-env')
export class DeployEnv extends LitElement {
  private _project!: ProjectApiModel;

  @property({ type: Object })
  get project(): ProjectApiModel {
    return this._project;
  }

  set project(value: ProjectApiModel) {
    const oldValue = this._project;
    this._project = value;
    this.requestUpdate('project', oldValue);

    if (oldValue !== this._project) this.loadBuildDefinitions();
  }

  private get isGitHubProject(): boolean {
    return String(this._project?.SourceControlType) === 'GitHub';
  }

  @property({ type: Array }) buildDefinitions: DeployArtefactDto[] = [];

  @property({ type: Array }) builds: DeployArtefactDto[] = [];

  @property({ type: String }) envName = '';
  @property({ type: Number }) preselectedComponentId = 0;

  @property({ type: Array }) data: TreeNode[];

  @property({ type: Array }) propertyOverrides: RequestProperty[] = [];

  @property({ type: Array }) properties: PropertyApiModel[] | undefined;

  @property({ type: Boolean }) buildDefsLoading = false;

  @property({ type: Boolean }) buildsLoading = false;

  @property({ type: Boolean }) bundleValidating = false;

  @property({ type: Boolean }) isFolderProject = false;

  @property({ type: String }) selectedBuildId: string | undefined;

  @property({ type: Number }) lastDeploymentId = 0;

  @property({ type: Boolean }) deploymentStarting = false;

  @property() ErrorMessage = '';

  @property({ type: Object }) req!: RequestPostRequest;

  @state()
  dialogOpened = false;

  @state() private requestedDeployment: RequestStatusDto | undefined;

  @state()
  private preflightSummary: PreflightResolutionSummary | undefined;

  @state()
  private projectComponentDefinitions: Map<number, ComponentApiModel> =
    new Map();

  private preflightGeneration = 0;
  private componentDefsGeneration = 0;

  static get styles() {
    return css`
      .preflight-banner {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
        gap: var(--lumo-space-s);
        box-sizing: border-box;
        width: 100%;
        max-width: 600px;
        margin: var(--lumo-space-s) 0 var(--lumo-space-s) var(--lumo-space-s);
        padding: var(--lumo-space-xs) var(--lumo-space-m);
        border-radius: var(--lumo-border-radius-m);
        font-size: var(--lumo-font-size-s);
      }
      .preflight-banner--dialog {
        margin: 0 0 var(--lumo-space-s) 0;
        max-width: 100%;
      }
      .preflight-banner--warning {
        background: var(--lumo-error-color-10pct, rgba(248, 81, 73, 0.12));
        border: 1px solid var(--dorc-error-color, #d93025);
        border-left: 4px solid var(--dorc-error-color, #d93025);
        color: var(--dorc-text-primary);
      }
      .preflight-banner--passed {
        background: var(--lumo-success-color-10pct, rgba(46, 160, 67, 0.12));
        border: 1px solid var(--lumo-success-color, #2ea043);
        border-left: 4px solid var(--lumo-success-color, #2ea043);
        color: var(--dorc-text-primary);
      }
      .preflight-banner__body {
        display: flex;
        flex-direction: column;
        gap: 2px;
        flex: 1 1 240px;
        min-width: 0;
      }
      .preflight-banner__title {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-xs);
        font-weight: 600;
      }
      .preflight-banner__missing-list {
        display: flex;
        flex-wrap: wrap;
        gap: 4px;
        margin-top: 2px;
      }
      .preflight-banner__chip {
        font-family: monospace;
        font-size: var(--lumo-font-size-xs);
        padding: 1px 6px;
        border-radius: var(--lumo-border-radius-s);
        background: rgba(248, 81, 73, 0.16);
        color: var(--dorc-text-primary);
        border: 1px solid rgba(248, 81, 73, 0.35);
      }
      .preflight-banner__meta {
        font-size: var(--lumo-font-size-xs);
        color: var(--dorc-text-secondary-strong);
      }
      .preflight-banner__link {
        font-weight: 600;
        color: var(--dorc-link-color);
        text-decoration: none;
        white-space: nowrap;
        min-height: 44px;
        display: inline-flex;
        align-items: center;
      }
      .preflight-banner__link:hover {
        text-decoration: underline;
      }
      .catalog-callout {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-s);
        box-sizing: border-box;
        width: 100%;
        max-width: 600px;
        margin: var(--lumo-space-s) 0 var(--lumo-space-s) 10px;
        padding: var(--lumo-space-s) var(--lumo-space-m);
        border: 1px solid var(--dorc-border-color);
        border-left: 4px solid var(--dorc-icon-interactive);
        border-radius: var(--lumo-border-radius-m);
        background: var(--dorc-bg-secondary);
        flex-wrap: wrap;
      }
      .catalog-callout vaadin-icon {
        color: var(--dorc-icon-interactive);
        flex-shrink: 0;
      }
      .catalog-callout__text {
        flex: 1 1 240px;
        min-width: 0;
        font-size: var(--lumo-font-size-s);
        color: var(--dorc-text-secondary-strong);
      }
      .catalog-callout__text strong {
        color: var(--dorc-text-primary);
        margin-right: 4px;
      }
      .catalog-callout__link {
        font-weight: 600;
        color: var(--dorc-link-color);
        text-decoration: none;
        white-space: nowrap;
        min-height: 44px;
        display: inline-flex;
        align-items: center;
      }
        :host{
            overflow-y: scroll;
        }
      [hidden] {
        display: none !important;
      }
      .deploy-dialog-content {
        min-width: min(560px, 80vw);
      }
      .deploy-dialog-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        margin-bottom: var(--lumo-space-s);
        font-size: var(--lumo-font-size-l);
        font-weight: 600;
      }
      .deploy-dialog-actions {
        display: flex;
        justify-content: flex-end;
        margin-top: var(--lumo-space-m);
      }
      .build-defs-section {
        display: flex;
        flex-direction: column;
        gap: var(--lumo-space-xs);
        width: 100%;
        max-width: 600px;
        margin-left: 10px;
      }
      .combo-row {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-s);
      }
      .folder-artifacts-section {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-s);
        width: 100%;
        max-width: 600px;
        margin-left: 10px;
      }
      vaadin-combo-box {
        padding-top: 0px;
      }
      vaadin-grid#grid {
        overflow: hidden;
        height: calc(30vh - 110px);
        min-height: 150px;
        --divider-color: var(--dorc-border-color);
      }
      .small-loader {
        border: 2px solid #f3f3f3; /* Light grey */
        border-top: 2px solid #3498db; /* Blue */
        border-radius: 50%;
        width: 12px;
        height: 12px;
        animation: spin 2s linear infinite;
      }
      .loader {
        border: 16px solid #f3f3f3; /* Light grey */
        border-top: 16px solid #3498db; /* Blue */
        border-radius: 50%;
        width: 120px;
        height: 120px;
        animation: spin 2s linear infinite;
      }
      @keyframes spin {
        0% {
          transform: rotate(0deg);
        }
        100% {
          transform: rotate(360deg);
        }

    `;
  }

  private buildDef = '';

  private lastProjectIdBuildDefs = 0;

  private propertyName = '';

  private propertyValue = '';

  private selectedBuild = '';

  private pendingBundleComponents: string[] = [];

  constructor() {
    super();
    this.data = [];
  }

  sortBuildDefinitions(a: DeployArtefactDto, b: DeployArtefactDto): number {
    if (String(a.Name) > String(b.Name)) return 1;
    return -1;
  }

  protected firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);

    const dialog = this.shadowRoot?.getElementById(
      'dialog'
    ) as ConfirmDialogWithOverlay | null;
    dialog?._overlayElement?.addEventListener(
      'vaadin-overlay-outside-click',
      this.closeDeployDialog
    );

    this.addEventListener('tree-node-changed', () => {
      requestAnimationFrame(() => {
        void this.refreshPreflightResolution();
      });
    });

    const api = new PropertiesApi(dorcApiConfiguration);
    api.propertiesGet().subscribe({
      next: (data: PropertyApiModel[]) => {
        this.properties = data;
      },
      error: (err: any) => console.error(err),
      complete: () => console.log('done loading properties')
    });
  }

  protected updated(changedProperties: PropertyValues) {
    super.updated(changedProperties);
    if (
      changedProperties.has('envName') ||
      changedProperties.has('data') ||
      changedProperties.has('propertyOverrides') ||
      changedProperties.has('req') ||
      changedProperties.has('project') ||
      changedProperties.has('dialogOpened') ||
      changedProperties.has('projectComponentDefinitions')
    ) {
      this.refreshPreflightResolution();
    }
  }

  public async refreshPreflightResolution(): Promise<void> {
    const activeRequestDto = this.dialogOpened
      ? this.req?.requestDto
      : undefined;
    const referencedNames = collectDeployReferencedVariables(
      activeRequestDto,
      this.propertyOverrides,
      this.data,
      this.projectComponentDefinitions
    );
    const currentEnvironment =
      activeRequestDto?.Environment?.trim() || this.envName.trim();

    if (referencedNames.length === 0 || !currentEnvironment) {
      this.preflightGeneration++;
      if (this.preflightSummary !== undefined) {
        this.preflightSummary = undefined;
      }
      return;
    }

    const generation = ++this.preflightGeneration;
    if (this.preflightSummary !== undefined) {
      this.preflightSummary = undefined;
    }

    try {
      const tracesByProperty =
        await defaultPropertyResolutionClientCache.resolveProperties(
          {
            environmentName: currentEnvironment,
            projectName:
              activeRequestDto?.Project ??
              this.project?.ProjectName ??
              undefined,
            requestOverrides:
              activeRequestDto?.RequestProperties ?? this.propertyOverrides,
            locationKind: 'deploy-request'
          },
          referencedNames
        );
      if (generation !== this.preflightGeneration) {
        return;
      }
      this.preflightSummary = computePreflightResolutionSummary(
        referencedNames,
        tracesByProperty
      );
    } catch (err) {
      console.error('Preflight variable resolution failed:', err);
      if (generation !== this.preflightGeneration) {
        return;
      }
      this.preflightSummary = undefined;
    }
  }

  private renderPreflightBanner(inDialog: boolean) {
    const summary = this.preflightSummary;
    const targetEnv =
      (inDialog ? this.req?.requestDto?.Environment?.trim() : undefined) ||
      this.envName.trim();
    if (!summary || summary.totalReferencedCount === 0 || !targetEnv) {
      return nothing;
    }

    const dialogModifier = inDialog ? ' preflight-banner--dialog' : '';
    const hasMissing = summary.unresolvedVariableNames.length > 0;

    if (hasMissing) {
      const variablesHref = `/environment/${encodeURIComponent(targetEnv)}/variables`;
      return html`
        <div
          class="preflight-banner preflight-banner--warning${dialogModifier}"
          role="alert"
        >
          <div class="preflight-banner__body">
            <div class="preflight-banner__title">
              <vaadin-icon icon="dorc:warning" aria-hidden="true"></vaadin-icon>
              <span>
                Missing or unresolved variables in ${targetEnv}
                (${summary.unresolvedVariableNames.length} of
                ${summary.totalReferencedCount})
              </span>
            </div>
            <div class="preflight-banner__missing-list">
              ${summary.unresolvedVariableNames.map(
                varName =>
                  html`<span class="preflight-banner__chip">${varName}</span>`
              )}
            </div>
            ${
              summary.fallbackToDefaultVariableNames.length > 0
                ? html`
                    <div class="preflight-banner__meta">
                      Using Default fallback:
                      ${summary.fallbackToDefaultVariableNames.join(', ')}
                    </div>
                  `
                : nothing
            }
          </div>
          <a class="preflight-banner__link" href=${variablesHref}>
            Configure variables in ${targetEnv}
          </a>
        </div>
      `;
    }

    return html`
      <div
        class="preflight-banner preflight-banner--passed${dialogModifier}"
        role="status"
      >
        <div class="preflight-banner__body">
          <div class="preflight-banner__title">
            <vaadin-icon icon="dorc:check" aria-hidden="true"></vaadin-icon>
            <span
              >${`Preflight passed: ${summary.totalReferencedCount} variable(s) resolved for ${targetEnv}`}</span
            >
          </div>
          ${
            summary.fallbackToDefaultVariableNames.length > 0
              ? html`
                  <div class="preflight-banner__meta">
                    ${summary.resolvedInEnvironmentVariableNames.length} in
                    environment ·
                    ${summary.fallbackToDefaultVariableNames.length} using
                    Default fallback
                    (${summary.fallbackToDefaultVariableNames.join(', ')})
                  </div>
                `
              : nothing
          }
        </div>
      </div>
    `;
  }

  render() {
    return html`
      <vaadin-confirm-dialog
        id="dialog"
        theme="deploy-preview"
        header="New deployment"
        confirm-text="Deploy"
        .opened="${this.dialogOpened}"
        @opened-changed="${(e: CustomEvent) => {
          this.dialogOpened = (e.detail as { value: boolean }).value;
        }}"
        @confirm="${this.startDeployment}"
      >
        <div slot="header" class="deploy-dialog-header">
          <span>New deployment</span>
          <vaadin-button
            theme="tertiary icon"
            aria-label="Close"
            @click="${this.deployConfirmDialogClosed}"
          >
            <vaadin-icon icon="dorc:close"></vaadin-icon>
          </vaadin-button>
        </div>
        <div style="margin-bottom: 5px;">
          Please confirm you want to submit this deployment request?
        </div>
        ${this.renderPreflightBanner(true)}
        <hegs-json-viewer id="jsonviewer">{}</hegs-json-viewer>
      </vaadin-confirm-dialog>
      <div class="catalog-callout">
        <vaadin-icon icon="dorc:module-catalog"></vaadin-icon>
        <div class="catalog-callout__text">
          <strong>Deploying infrastructure?</strong>
          Plan a stock Terraform module into ${this.envName} without a build
          artifact.
        </div>
        <a
          class="catalog-callout__link"
          href=${`/module-catalog?project=${encodeURIComponent(this.project?.ProjectName ?? '')}&environment=${encodeURIComponent(this.envName)}`}
          >Open module catalog</a
        >
      </div>
      <div class="build-defs-section" ?hidden="${this.isFolderProject}">
        <div class="combo-row">
          <vaadin-combo-box
            id="build-defs"
            style="flex: 1;"
            @value-changed="${this._buildDefValueChanged}"
            .items="${this.buildDefinitions}"
            ${comboBoxRenderer(this._buildRenderer, [])}
            placeholder="${this.isGitHubProject ? 'Select Workflow' : 'Select Build Definition'}"
            label="${this.isGitHubProject ? 'Workflow' : 'Build Definition'}"
            clear-button-visible
            item-label-path="Name"
            item-value-path="Name"
          ></vaadin-combo-box>
          ${
            this.buildDefsLoading
              ? html` <div class="small-loader"></div> `
              : html``
          }
        </div>
        <div class="combo-row">
          <vaadin-combo-box
            id="builds"
            style="flex: 1;"
            @value-changed="${this._buildValueChanged}"
            .items="${this.builds}"
            ${comboBoxRenderer(this._buildRenderer, [])}
            placeholder="${this.isGitHubProject ? 'Select Workflow Run' : 'Select Build Number'}"
            label="${this.isGitHubProject ? 'Workflow Run' : 'Build Number'}"
            clear-button-visible
            item-label-path="Name"
            item-value-path="Name"
          ></vaadin-combo-box>
          ${
            this.buildsLoading
              ? html` <div class="small-loader"></div> `
              : html``
          }
        </div>
      </div>
      <div class="folder-artifacts-section" ?hidden="${!this.isFolderProject}">
        <vaadin-combo-box
          id="folders"
          style="flex: 1;"
          @value-changed="${this._buildValueChanged}"
          .items="${this.builds}"
          ${comboBoxRenderer(this._buildRenderer, [])}
          placeholder="Select Folder"
          label="Folder Artifacts"
          clear-button-visible
          item-label-path="Name"
          item-value-path="Name"
        ></vaadin-combo-box>
        ${
          this.buildsLoading ? html` <div class="small-loader"></div> ` : html``
        }
      </div>
      <vaadin-details
        opened
        summary="Components"
        style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-left: 10px"
      >
        <hegs-tree id="hegs-tree" .data="${this.data}"></hegs-tree>
      </vaadin-details>
      <vaadin-details
        closed
        summary="Property Overrides (Optional)"
        style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-left: 10px"
      >
        <vaadin-vertical-layout style="align-items: stretch">
          <vaadin-combo-box
            @value-changed="${this._propNameValueChanged}"
            .items="${this.properties}"
            placeholder="Select Property"
            clear-button-visible
            item-label-path="Name"
            item-value-path="Name"
            style="width: 100%; max-width: 600px"
          ></vaadin-combo-box>
          <vaadin-text-field
            required
            placeholder="Property Value"
            @value-changed="${this._propValueChanged}"
            style="width: 100%; max-width: 500px"
          ></vaadin-text-field>
          <vaadin-button
            @click="${this.AddOverrideProperty}"
            style="width: 96px"
            theme="primary"
            >Add
          </vaadin-button>
          <vaadin-grid
            id="grid"
            .items="${this.propertyOverrides}"
            column-reordering-allowed
            multi-sort
            theme="compact row-stripes no-row-borders no-border"
          >
            <vaadin-grid-sort-column
              header="Property Name"
              path="PropertyName"
              width="300px"
              flex-grow="0"
              resizable
            ></vaadin-grid-sort-column>
            <vaadin-grid-sort-column
              header="Property Value"
              path="PropertyValue"
              flex-grow="0"
              width="300px"
              resizable
            ></vaadin-grid-sort-column>
            <vaadin-grid-column
              ${columnBodyRenderer(this._boundPropOverridesButtonsRenderer, [])}
              resizable
            ></vaadin-grid-column>
          </vaadin-grid>
        </vaadin-vertical-layout>
      </vaadin-details>
      ${this.renderPreflightBanner(false)}
      <vaadin-button
        style="width: 100%; max-width: 600px; margin-left: var(--lumo-space-s); margin-bottom: var(--lumo-space-xl)"
        ?disabled="${this.bundleValidating || this.buildsLoading}"
        @click="${this.openDeployDialog}"
        theme="primary"
        >${this.bundleValidating ? 'Validating Bundle...' : 'Deploy'}
      </vaadin-button>
      ${this.deploymentStarting ? html` <div class="loader"></div> ` : html``}
      <div style="color: var(--dorc-error-color)">${this.ErrorMessage}</div>
    `;
  }

  _boundPropOverridesButtonsRenderer(item: RequestProperty) {
    const propertyOverride = item as RequestProperty;

    return html`<property-override-controls
      .propertyOverride="${propertyOverride}"
      @property-override-removed="${(e: CustomEvent) => {
        this.removePropertyOverride(e.detail.propertyOverride);
      }}"
    ></property-override-controls>`;
  }

  _buildRenderer(item: DeployArtefactDto) {
    const template = item as DeployArtefactDto;

    return html`
      <vaadin-horizontal-layout>
        ${template.Name?.replace('[PINNED]', '')}
        ${
          template.Name?.includes('[PINNED]')
            ? html`<vaadin-icon icon="dorc:pin"></vaadin-icon>`
            : html``
        }
      </vaadin-horizontal-layout>
    `;
  }

  setBuildDefinitions(projects: DeployArtefactDto[]) {
    const sortedBuildDefinitions = projects.sort(this.sortBuildDefinitions);
    this.buildDefinitions = sortedBuildDefinitions;
    const firstBuildDefinition = this.buildDefinitions[0];
    if (
      firstBuildDefinition &&
      (firstBuildDefinition.Name === 'Not a CI/CD Server Project' ||
        firstBuildDefinition.Name === 'Not an Azure DevOps Server Project')
    ) {
      this.isFolderProject = true;
    } else {
      this.isFolderProject = false;
    }
    if (this.buildDefinitions.length > 0) {
      const buildDefs = this.shadowRoot?.getElementById(
        'build-defs'
      ) as ComboBox;
      if (buildDefs) {
        buildDefs.selectedItem = this.buildDefinitions[0].Name ?? '';
      }
    }
    this.buildDefsLoading = false;
  }

  deployConfirmDialogClosed() {
    this.dialogOpened = false;
  }

  private closeDeployDialog = () => {
    this.dialogOpened = false;
  };

  private setBuilds(data: DeployArtefactDto[]) {
    this.builds = data;
    if (this.builds.length > 0) {
      const itemComboBox = this.shadowRoot?.getElementById(
        'builds'
      ) as ComboBox;
      if (itemComboBox) {
        itemComboBox.selectedItem = this.builds[0].Name ?? '';
      }
    }
    this.buildsLoading = false;
  }

  public EnvironmentChange(env: string) {
    this.envName = env;
    if (this._project !== undefined) {
      this.LoadBuilds();
    }
  }

  _buildDefValueChanged(data: any) {
    this.buildDef = data.target.value as string;
    if (this._project !== undefined) {
      this.LoadBuilds();
    }
  }

  private LoadBuilds() {
    this.buildsLoading = true;
    const api = new RequestApi(dorcApiConfiguration);
    api
      .requestBuildsGet({
        projectId: this._project?.ProjectId ?? 0,
        environment: this.envName,
        buildDefinitionName: this.buildDef
      })
      .subscribe({
        next: (deployArtefactDtos: DeployArtefactDto[]) => {
          this.setBuilds(deployArtefactDtos);
        },
        error: (err: any) => {
          console.error(err);

          const notification = new ErrorNotification();
          const message = err.response.Message ?? err.response.ExceptionMessage;
          if (message) {
            notification.setAttribute('errorMessage', message);
          } else {
            notification.setAttribute('errorMessage', err.response);
          }
          this.shadowRoot?.appendChild(notification);
          notification.open();
          this.buildsLoading = false;
        },
        complete: () => console.log('done loading build definitions')
      });
  }

  getProjectComponents() {
    const tree = this.shadowRoot?.getElementById('hegs-tree') as HegsTree;
    if (tree) tree.componentsLoading = true;
    const reqApi = new RequestApi(dorcApiConfiguration);
    reqApi
      .requestComponentsGet({ projectId: this._project?.ProjectId ?? 0 })
      .subscribe(
        (data: DeployComponentDto[]) => {
          this.data = this.createTreeFromList(
            data.map(node => this.convertDeployCompToTree(node)),
            undefined
          );
          this.data.forEach(root => this.propagateDisabled(root));
          if (this.preselectedComponentId) {
            let disabledTargetName: string | undefined;
            const select = (nodes: TreeNode[], inherited = false): boolean => {
              let anySelected = false;
              for (const node of nodes) {
                const isTarget = node.id === this.preselectedComponentId;
                if (isTarget && node.disabled) {
                  disabledTargetName = node.name;
                  node.checked = false;
                  node.indeterminate = false;
                  continue;
                }
                const shouldSelect = !node.disabled && (inherited || isTarget);
                if (node.children && node.children.length > 0) {
                  const descendantSelected = select(
                    node.children,
                    shouldSelect
                  );
                  const allChildrenChecked =
                    node.children.length > 0 &&
                    node.children.every(
                      child => child.checked && !child.indeterminate
                    );
                  node.checked = shouldSelect && allChildrenChecked;
                  node.indeterminate = !node.checked && descendantSelected;
                  node.open = descendantSelected || isTarget;
                  anySelected ||= node.checked || descendantSelected;
                } else {
                  node.checked = shouldSelect;
                  node.indeterminate = false;
                  anySelected ||= node.checked;
                }
              }
              return anySelected;
            };
            if (!select(this.data)) {
              this.ErrorMessage = disabledTargetName
                ? `Component "${disabledTargetName}" is disabled and cannot be queued for deployment.`
                : 'The linked component is not available in this project. Reload its current definition before deploying.';
            }
          } else if (this.pendingBundleComponents.length > 0) {
            this.applyBundleComponentSelection(this.pendingBundleComponents);
          }
          const hegsTree = this.shadowRoot?.getElementById(
            'hegs-tree'
          ) as HegsTree;
          if (hegsTree) {
            hegsTree.componentsLoading = false;
          }
          this.loadProjectExecutableDefinitions(this._project?.ProjectId ?? 0);
        },
        (err: any) => console.error(err),
        () => console.log('done loading project components')
      );
  }

  private loadProjectExecutableDefinitions(projectId: number) {
    if (!projectId) {
      this.projectComponentDefinitions = new Map();
      return;
    }
    const generation = ++this.componentDefsGeneration;
    const defsApi = new DeploymentDefinitionsApi(dorcApiConfiguration);
    const byId = new Map<number, ComponentApiModel>();
    const pageLimit = 200;

    const fetchPage = (page: number) => {
      defsApi
        .deploymentDefinitionsGet({ projectId, page, limit: pageLimit })
        .subscribe({
          next: (resp: GetDeploymentDefinitionsResponse) => {
            if (generation !== this.componentDefsGeneration) {
              return;
            }
            const items = resp?.Items ?? [];
            for (const item of items) {
              if (item.Component?.ComponentId != null) {
                byId.set(item.Component.ComponentId, item.Component);
              }
            }
            const totalItems = resp?.TotalItems ?? byId.size;
            if (items.length === pageLimit && byId.size < totalItems) {
              fetchPage(page + 1);
              return;
            }
            this.projectComponentDefinitions = new Map(byId);
          },
          error: () => {
            if (generation !== this.componentDefsGeneration) {
              return;
            }
            this.projectComponentDefinitions = new Map();
          }
        });
    };

    fetchPage(1);
  }

  private createTreeFromList(
    list: TreeNode[],
    parent: TreeNode | undefined
  ): TreeNode[] {
    const output: TreeNode[] = [];

    const id = parent === undefined ? 0 : parent.id;

    const parents = list.filter(node => node.parentId === id);

    if (parents.length > 0) {
      output.push(...parents);
      output.forEach(root => {
        if (parent?.disabled) {
          root.disabled = true;
        }
        if (root.numOfChildren > 0)
          root.children = this.createTreeFromList(list, root);
      });
      return output;
    }
    return [];
  }

  private propagateDisabled(node: TreeNode, parentDisabled = false) {
    if (parentDisabled) {
      node.disabled = true;
    }
    node.children?.forEach(child =>
      this.propagateDisabled(child, Boolean(node.disabled))
    );
  }

  private convertDeployCompToTree(deploy: DeployComponentDto): TreeNode {
    console.log(
      `Converting ${deploy.Name} with ${deploy.NumOfChildren} children to tree`
    );
    const numChildren = deploy.NumOfChildren ?? 0;
    const child: TreeNode = {
      id: deploy.Id ?? 0,
      icon: '',
      name: deploy.Name ?? '',
      open: false,
      children: [],
      numOfChildren: numChildren,
      hasParent: (numChildren ?? 0) > 0,
      parentId: deploy.ParentId ?? 0,
      checked: false,
      indeterminate: false,
      disabled: deploy.IsEnabled === false
    };
    return child;
  }

  private AddOverrideProperty() {
    const find = this.properties?.find(
      value => value.Name === this.propertyName
    );

    if (find === undefined) {
      alert('Please select a property from the list!');
      return;
    }

    if (this.propertyValue === '') {
      alert('The property must contain a value!');
      return;
    }

    this.propertyOverrides.push({
      PropertyName: find.Name,
      PropertyValue: this.propertyValue
    });
    this.propertyOverrides = JSON.parse(JSON.stringify(this.propertyOverrides));
  }

  _propNameValueChanged(data: any) {
    if (data) {
      const combo = data.target as ComboBox;
      this.propertyName = combo.value;
    }
  }

  private _propValueChanged(data: any) {
    if (data) {
      const field = data.target as TextField;
      this.propertyValue = field.value as string;
    }
  }

  removeItem<T>(arr: Array<T>, value: T): Array<T> {
    const index = arr.indexOf(value);
    if (index > -1) {
      arr.splice(index, 1);
    }
    return arr;
  }

  private removePropertyOverride(propertyOverride: RequestProperty) {
    const splicedArray = this.removeItem(
      this.propertyOverrides,
      propertyOverride
    );

    this.propertyOverrides = JSON.parse(JSON.stringify(splicedArray));
  }

  private _buildValueChanged(data: Event) {
    const combo = data.target as ComboBox;
    if (combo) {
      this.selectedBuild = combo.value as string;

      const found = this.builds?.find(
        value => value.Name === this.selectedBuild
      )?.Id;

      this.selectedBuildId = found !== null ? found : undefined;
      this.validateAndSelectBundleComponents();
    }
  }

  private validateAndSelectBundleComponents() {
    this.pendingBundleComponents = [];
    if (!this._project || !this.selectedBuild) {
      return;
    }

    let folder = this._project.ArtefactsUrl ?? '';
    if (folder.endsWith('/')) {
      folder = folder.substring(0, folder.length - 1);
    }

    const buildUrl = this.isFolderProject
      ? `${folder}/${this.selectedBuild}`
      : this.selectedBuildId;

    if (!buildUrl) {
      return;
    }

    const isPotentialBundle =
      (this.buildDef && this.buildDef.toLowerCase().includes('bundle')) ||
      buildUrl.toLowerCase().endsWith('bundle.json');

    if (!isPotentialBundle) {
      return;
    }

    this.bundleValidating = true;
    const api = new RequestApi(dorcApiConfiguration);
    api
      .requestBundleComponentsGet({
        projectId: this._project.ProjectId ?? 0,
        buildDefinitionName: this.buildDef,
        buildUrl
      })
      .subscribe({
        next: (bundleComponents: string[]) => {
          this.bundleValidating = false;
          this.ErrorMessage = '';
          this.pendingBundleComponents = bundleComponents ?? [];
          if (
            this.pendingBundleComponents.length > 0 &&
            this.data?.length > 0
          ) {
            this.applyBundleComponentSelection(this.pendingBundleComponents);
          }
        },
        error: (err: any) => {
          this.bundleValidating = false;
          console.error(err);
          const message =
            err?.response?.Message ??
            err?.response?.ExceptionMessage ??
            (typeof err?.response === 'string'
              ? err.response
              : 'Failed to validate bundle.json for selected build.');
          this.ErrorMessage = message;
          const notification = new ErrorNotification();
          notification.setAttribute('errorMessage', message);
          this.shadowRoot?.appendChild(notification);
          notification.open();
        }
      });
  }

  private applyBundleComponentSelection(bundleComponentNames: string[]) {
    const targetNames = new Set(
      bundleComponentNames.map(name => name.trim().toLowerCase())
    );

    const applySelection = (
      nodes: TreeNode[],
      inheritedMatch = false
    ): { allChecked: boolean; anySelected: boolean } => {
      let allChecked = nodes.length > 0;
      let anySelected = false;

      for (const node of nodes) {
        if (node.disabled) {
          node.checked = false;
          node.indeterminate = false;
          if (node.children && node.children.length > 0) {
            applySelection(node.children, false);
          }
          allChecked = false;
          continue;
        }

        const isDirectMatch =
          inheritedMatch || targetNames.has(node.name.trim().toLowerCase());
        if (node.children && node.children.length > 0) {
          const childResult = applySelection(node.children, isDirectMatch);
          node.checked = childResult.allChecked;
          node.indeterminate = !node.checked && childResult.anySelected;
          node.open = childResult.anySelected || isDirectMatch;
        } else {
          node.checked = isDirectMatch;
          node.indeterminate = false;
        }

        allChecked = allChecked && node.checked;
        anySelected = anySelected || node.checked || node.indeterminate;
      }

      return { allChecked, anySelected };
    };

    const cloned = JSON.parse(JSON.stringify(this.data)) as TreeNode[];
    applySelection(cloned);
    this.data = cloned;
  }

  private openDeployDialog() {
    this.checkDeployment(true);
  }

  private checkDeployment(alertUser: boolean) {
    const hegsTree = this.shadowRoot?.getElementById('hegs-tree') as HegsTree;

    if (this.project === null || this.project === undefined) {
      if (alertUser) alert('Please select a project!');
      return false;
    }
    let folder = this.project.ArtefactsUrl;
    if (this.project.ArtefactsUrl?.endsWith('/')) {
      folder = this.project.ArtefactsUrl?.substring(
        0,
        (this.project.ArtefactsUrl?.length ?? 0) - 1
      );
    }

    const checkedElems = hegsTree.getCheckedComponents();
    const components = checkedElems.map(e => e.data.name);

    // (v1 partial): the deploy-page's source-type awareness requires
    // DeployComponentDto + TreeNode to carry TerraformSourceType, which
    // isn't in v1. Catalog-only deployments via the deploy page therefore
    // still require the user to supply a (dummy) build artifact today; the
    // artifact is unused for Catalog components at runtime because the
    // runner's CatalogReferenceCodeSourceProvider resolves source from the
    // manifest. Wizard remains the canonical entry point for
    // first-time catalog deployments. v2 will extend the DTO + TreeNode.

    this.req = { requestDto: {} };
    this.req = {
      requestDto: {
        Project: this.project.ProjectName,
        Environment: this.envName,
        BuildUrl: this.isFolderProject
          ? `${folder}/${this.selectedBuild}`
          : this.selectedBuildId,
        BuildText: this.buildDef,
        BuildNum: this.selectedBuild,
        RequestProperties: this.propertyOverrides,
        Components: components
      }
    };

    if (
      this.req.requestDto?.Project === '' ||
      this.req.requestDto?.Project === undefined
    ) {
      if (alertUser) alert('Please select a project!');
      return false;
    }

    if (
      this.req.requestDto?.Environment === '' ||
      this.req.requestDto?.Environment === undefined
    ) {
      if (alertUser) alert('Please select an environment!');
      return false;
    }

    if (
      this.req.requestDto?.BuildUrl === '' ||
      this.req.requestDto?.BuildUrl === undefined
    ) {
      if (alertUser) alert('Please select a build for deployment!');
      return false;
    }

    if (this.req.requestDto?.Components?.length === 0) {
      if (alertUser)
        alert('Please select at least one component for deployment!');
      return false;
    }

    const jsonViewer = this.shadowRoot?.getElementById(
      'jsonviewer'
    ) as HegsJsonViewer | null;
    if (jsonViewer) {
      jsonViewer.data = { ...this.req.requestDto };
      jsonViewer.resolutionContext = {
        environmentName:
          this.req.requestDto?.Environment ?? this.envName ?? undefined,
        projectName:
          this.req.requestDto?.Project ??
          this.project?.ProjectName ??
          undefined,
        requestOverrides: this.req.requestDto?.RequestProperties ?? undefined,
        locationKind: 'deploy-request'
      };
      jsonViewer.expand('**');
    }
    this.dialogOpened = true;
    return true;
  }

  startDeployment() {
    this.ErrorMessage = '';
    this.deploymentStarting = true;
    const api = new RequestApi(dorcApiConfiguration);
    api.requestPost(this.req).subscribe({
      next: (data: RequestStatusDto) => {
        this.requestedDeployment = data;

        const not = new SuccessfulDeployNotification();
        not.setAttribute('envName', this.envName);
        not.setAttribute('selectedBuild', this.selectedBuild);
        not.setAttribute(
          'requestedDeploymentId',
          this.requestedDeployment?.Id?.toString() ?? ''
        );
        this.shadowRoot?.appendChild(not);
        not.open();
        this.lastDeploymentId = data.Id ?? 0;
        this.deploymentStarting = false;
      },
      error: (err: any) => {
        console.error(err.response);
        this.ErrorMessage = err.response;
        this.deploymentStarting = false;
      },
      complete: () => {
        const tree = this.shadowRoot?.getElementById('hegs-tree') as HegsTree;
        if (tree) {
          tree.ResetCheckedStates();
        }
        console.log('done starting new deployment request');
      }
    });
  }

  private loadBuildDefinitions() {
    if (
      this._project !== undefined &&
      this.lastProjectIdBuildDefs !== this._project
    ) {
      this.clearComboboxSelectedItem('build-defs');
      this.clearComboboxSelectedItem('builds');
      this.clearComboboxSelectedItem('folders');

      this.builds = [];
      this.buildDefinitions = [];
      this.buildDefsLoading = true;

      const reqApi = new RequestApi(dorcApiConfiguration);
      reqApi
        .requestBuildDefinitionsGet({ projectId: this._project.ProjectId ?? 0 })
        .subscribe({
          next: (data: DeployArtefactDto[]) => {
            this.setBuildDefinitions(data);
            this.lastProjectIdBuildDefs = this._project?.ProjectId ?? 0;
          },
          error: (err: any) => {
            console.error(err);

            const message =
              err.response?.ExceptionMessage ??
              err.response?.Message ??
              (typeof err.response === 'string'
                ? err.response
                : 'An unexpected error occurred');

            const notification = new ErrorNotification();
            notification.setAttribute('errorMessage', message);

            this.shadowRoot?.appendChild(notification);
            notification.open();
            this.buildDefsLoading = false;
            this.buildsLoading = false;
          },
          complete: () => console.log('done loading build definitions')
        });
      this.getProjectComponents();
    }
  }

  private clearComboboxSelectedItem(comboName: string) {
    const combo = this.shadowRoot?.getElementById(comboName) as ComboBox;
    if (combo) combo.selectedItem = undefined;
  }
}
