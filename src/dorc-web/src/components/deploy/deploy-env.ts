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
import { css, LitElement, PropertyValues } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { PropertiesApi, RequestApi } from '../../apis/dorc-api';
import type { RequestPostRequest } from '../../apis/dorc-api';
import {
  DeployArtefactDto,
  DeployComponentDto,
  PropertyApiModel,
  RequestProperty,
  RequestStatusDto
} from '../../apis/dorc-api';
import type { ProjectApiModel } from '../../apis/dorc-api';
import '../hegs-json-viewer';
import './property-override-controls';
import { ErrorNotification } from '../notifications/error-notification';
import './component-tree/hegs-tree';
import { HegsTree } from './component-tree/hegs-tree';
import { TreeNode } from './component-tree/TreeNode';
import { SuccessfulDeployNotification } from './notifications/successful-deploy-notification';
import { HegsJsonViewer } from '../hegs-json-viewer';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import {
  assessProjectArtifactSupport,
  assessSelectedArtifactRequirement,
  DeploymentArtifactMode,
  executeDeploymentPlan,
  fetchProjectDeploymentCatalog,
  ProjectArtifactSupport,
  ProjectStackProfile,
  SelectedArtifactAssessment,
  shouldShowBuildControls
} from './deployment-plan-client';

type ConfirmDialogWithOverlay = HTMLElement & {
  _overlayElement?: HTMLElement;
};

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

    if (oldValue !== this._project) {
      this.loadBuildDefinitions();
      this.loadStackProfiles();
    }
  }

  private loadStackProfiles() {
    this.stackProfiles = [];
    this.selectedProfileId = '';
    const projectId = this._project?.ProjectId;
    if (!projectId) {
      return;
    }
    fetchProjectDeploymentCatalog(projectId)
      .then(catalog => {
        if (this._project?.ProjectId !== projectId) return;
        this.stackProfiles = (catalog.Profiles ?? []).filter(
          p => p.ComponentNames && p.ComponentNames.length > 0
        );
      })
      .catch(() => {
        // Non-blocking: fall back to manual component tree selection.
      });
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
  @state() private stackProfiles: ProjectStackProfile[] = [];
  @state() private selectedProfileId = '';
  @state() private artifactAssessment: SelectedArtifactAssessment =
    assessSelectedArtifactRequirement([]);

  @state() private projectArtifactSupport: ProjectArtifactSupport = {
    hasRequiredBuild: false,
    hasOptionalBuild: false,
    shouldFetchBuildDefinitions: false,
    suppressMissingBuildDefinitionsError: true
  };
  private useUnifiedPlanSubmit = false;

  static get styles() {
    return css`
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

    const api = new PropertiesApi(dorcApiConfiguration);
    api.propertiesGet().subscribe({
      next: (data: PropertyApiModel[]) => {
        this.properties = data;
      },
      error: (err: any) => console.error(err),
      complete: () => console.log('done loading properties')
    });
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
          >Open Catalog</a
        >
      </div>
      ${this.stackProfiles.length > 0
        ? html`
            <div class="combo-row" style="max-width: 600px; margin-left: 10px;">
              <vaadin-combo-box
                id="stack-profile"
                style="flex: 1;"
                label="Stack Profile (Optional)"
                placeholder="Select a preset (Full Stack, Bundle, or Policy)"
                .items="${this.stackProfiles}"
                item-label-path="Name"
                item-value-path="Id"
                .value="${this.selectedProfileId}"
                clear-button-visible
                @value-changed="${this._stackProfileChanged}"
              ></vaadin-combo-box>
            </div>
          `
        : ''}
      ${this.artifactAssessment.anySelected &&
      !this.artifactAssessment.requiresBuildArtifact
        ? html`
            <div
              class="catalog-callout"
              data-testid="artifact-optional-notice"
              style="border-left-color: var(--lumo-success-color);"
            >
              <vaadin-icon icon="dorc:check"></vaadin-icon>
              <div class="catalog-callout__text">
                <strong>No build artifact required.</strong>
                ${this.artifactAssessment.summaryText}
              </div>
            </div>
          `
        : ''}
      <div
        class="build-defs-section"
        ?hidden="${this.isFolderProject ||
        !shouldShowBuildControls(
          this.projectArtifactSupport,
          this.artifactAssessment,
          this.buildDefinitions.length,
          this.buildDefsLoading,
          this.isFolderProject
        )}"
      >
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
      <div
        class="folder-artifacts-section"
        ?hidden="${!this.isFolderProject ||
        !shouldShowBuildControls(
          this.projectArtifactSupport,
          this.artifactAssessment,
          this.buildDefinitions.length,
          this.buildDefsLoading,
          this.isFolderProject
        )}"
      >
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
        <hegs-tree
          id="hegs-tree"
          .data="${this.data}"
          @click="${this.refreshArtifactAssessment}"
          @change="${this.refreshArtifactAssessment}"
        ></hegs-tree>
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
          this.projectArtifactSupport = assessProjectArtifactSupport(this.data);
          this.updateComplete.then(() => this.refreshArtifactAssessment());
          const projectId = this._project?.ProjectId ?? 0;
          if (this.projectArtifactSupport.shouldFetchBuildDefinitions) {
            this.fetchBuildDefinitions(projectId);
          } else {
            this.buildDefsLoading = false;
            this.buildsLoading = false;
            this.lastProjectIdBuildDefs = projectId;
          }
        },
        (err: any) => {
          console.error(err);
          this.buildDefsLoading = false;
          this.buildsLoading = false;
        },
        () => console.log('done loading project components')
      );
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
      disabled: deploy.IsEnabled === false,
      componentType: (deploy as DeployComponentDto & { ComponentType?: string })
        .ComponentType,
      terraformSourceType: (
        deploy as DeployComponentDto & { TerraformSourceType?: string }
      ).TerraformSourceType,
      artifactMode: (
        deploy as DeployComponentDto & {
          ArtifactMode?: DeploymentArtifactMode;
        }
      ).ArtifactMode
    };
    return child;
  }

  private refreshArtifactAssessment = () => {
    const hegsTree = this.shadowRoot?.getElementById('hegs-tree') as
      | HegsTree
      | null;
    if (!hegsTree) {
      return;
    }
    const checked = hegsTree.getCheckedComponents().map(e => e.data);
    this.artifactAssessment = assessSelectedArtifactRequirement(checked);
  };

  private _stackProfileChanged(e: CustomEvent) {
    const profileId = (e.detail as { value?: string })?.value ?? '';
    this.selectedProfileId = profileId;
    if (!profileId || !this.data?.length) {
      return;
    }
    const profile = this.stackProfiles.find(p => p.Id === profileId);
    if (profile && profile.ComponentNames.length > 0) {
      this.applyBundleComponentSelection(profile.ComponentNames);
      this.updateComplete.then(() => this.refreshArtifactAssessment());
    }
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
    const assessment = assessSelectedArtifactRequirement(
      checkedElems.map(e => e.data)
    );
    this.artifactAssessment = assessment;

    const resolvedBuildUrl = this.isFolderProject
      ? this.selectedBuild
        ? `${folder}/${this.selectedBuild}`
        : undefined
      : this.selectedBuildId;

    this.req = {
      requestDto: {
        Project: this.project.ProjectName,
        Environment: this.envName,
        BuildUrl: resolvedBuildUrl,
        BuildText: this.buildDef || undefined,
        BuildNum: this.selectedBuild || undefined,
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

    if (this.req.requestDto?.Components?.length === 0) {
      if (alertUser)
        alert('Please select at least one component for deployment!');
      return false;
    }

    const hasBuild =
      this.req.requestDto?.BuildUrl !== '' &&
      this.req.requestDto?.BuildUrl !== undefined;

    if (!hasBuild && assessment.requiresBuildArtifact) {
      if (alertUser) alert('Please select a build for deployment!');
      return false;
    }

    this.useUnifiedPlanSubmit = !hasBuild;

    const jsonViewer = this.shadowRoot?.getElementById(
      'jsonviewer'
    ) as HegsJsonViewer | null;
    if (jsonViewer) {
      Object.assign(jsonViewer.data, this.req.requestDto);
      jsonViewer.expand('**');
    }
    this.dialogOpened = true;
    return true;
  }

  startDeployment() {
    this.ErrorMessage = '';
    this.deploymentStarting = true;

    if (this.useUnifiedPlanSubmit && this.req?.requestDto) {
      const dto = this.req.requestDto;
      executeDeploymentPlan({
        Project: dto.Project ?? '',
        TargetMode: 'ExistingEnvironment',
        Environment: dto.Environment ?? '',
        Components: dto.Components ?? [],
        RequestProperties: dto.RequestProperties ?? []
      })
        .then(result => {
          this.requestedDeployment = {
            Id: result.RequestId,
            Status: result.Status
          };
          const not = new SuccessfulDeployNotification();
          not.setAttribute('envName', this.envName);
          not.setAttribute('selectedBuild', result.EffectiveArtifactMode);
          not.setAttribute(
            'requestedDeploymentId',
            result.RequestId?.toString() ?? ''
          );
          this.shadowRoot?.appendChild(not);
          not.open();
          this.lastDeploymentId = result.RequestId ?? 0;
          this.deploymentStarting = false;
          const tree = this.shadowRoot?.getElementById('hegs-tree') as HegsTree;
          if (tree) {
            tree.ResetCheckedStates();
          }
        })
        .catch(err => {
          this.ErrorMessage =
            err instanceof Error ? err.message : String(err);
          this.deploymentStarting = false;
        });
      return;
    }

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
    const projectId = this._project?.ProjectId ?? 0;
    if (this._project !== undefined && this.lastProjectIdBuildDefs !== projectId) {
      this.clearComboboxSelectedItem('build-defs');
      this.clearComboboxSelectedItem('builds');
      this.clearComboboxSelectedItem('folders');

      this.builds = [];
      this.buildDefinitions = [];
      this.buildDefsLoading = true;
      this.getProjectComponents();
    }
  }

  private fetchBuildDefinitions(projectId: number) {
    if (!projectId) {
      this.buildDefsLoading = false;
      this.buildsLoading = false;
      return;
    }

    const reqApi = new RequestApi(dorcApiConfiguration);
    reqApi
      .requestBuildDefinitionsGet({ projectId })
      .subscribe({
        next: (data: DeployArtefactDto[]) => {
          this.setBuildDefinitions(data);
          this.lastProjectIdBuildDefs = projectId;
        },
        error: (err: any) => {
          const message =
            err.response?.ExceptionMessage ??
            err.response?.Message ??
            (typeof err.response === 'string'
              ? err.response
              : 'An unexpected error occurred');

          if (this.projectArtifactSupport.suppressMissingBuildDefinitionsError) {
            console.info(
              'Build definitions unavailable for artifact-optional project:',
              message
            );
            this.lastProjectIdBuildDefs = projectId;
          } else {
            console.error(err);
            const notification = new ErrorNotification();
            notification.setAttribute('errorMessage', message);

            this.shadowRoot?.appendChild(notification);
            notification.open();
          }
          this.buildDefsLoading = false;
          this.buildsLoading = false;
        },
        complete: () => console.log('done loading build definitions')
      });
  }

  private clearComboboxSelectedItem(comboName: string) {
    const combo = this.shadowRoot?.getElementById(comboName) as ComboBox;
    if (combo) combo.selectedItem = undefined;
  }
}
