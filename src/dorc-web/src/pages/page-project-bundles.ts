import { ref } from 'lit/directives/ref.js';
import { columnBodyRenderer, columnHeaderRenderer } from '@vaadin/grid/lit';
import { confirmPrompt } from '../components/confirm-prompt';
import { css, PropertyValues } from 'lit';
import '../components/dorc-spinner';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/grid/vaadin-grid';
import '@vaadin/combo-box';
import '@vaadin/button';
import '@vaadin/icon';
import { customElement, property, query, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { PageElement } from '../helpers/page-element';
import { ResponsiveMixin } from '../helpers/responsive-mixin';
import '@vaadin/details';
import '@vaadin/horizontal-layout';
import {
  BundledRequestsApi,
  BundledRequestsApiModel,
  RefDataProjectEnvironmentMappingsApi,
  EnvironmentApiModelTemplateApiModel,
  RequestProperty
} from '../apis/dorc-api';
import { ErrorNotification } from '../components/notifications/error-notification.ts';
import { Grid } from '@vaadin/grid';
import '../components/hegs-json-viewer';
import { HegsJsonViewer } from '../components/hegs-json-viewer.ts';
import '../components/grid-button-groups/bundle-request-controls';
import '../components/bundle-editor-dialog';
import { BundleEditorDialog } from '../components/bundle-editor-dialog';
import { navigate } from '../router/router';
import { ComboBox } from '@vaadin/combo-box';
import '@vaadin/grid/vaadin-grid-sorter';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import '../components/project-workspace-nav';
import {
  computeResolutionContextKey,
  type VariableResolutionContext
} from '../variable-resolution/variable-resolution-client-cache';

/**
 * Puts a row's JSON into a `hegs-json-viewer` and expands it.
 *
 * The viewer seeds `.data` from its own text exactly once, in
 * connectedCallback. Grid cells are recycled — Vaadin only clears a cell when
 * the renderer function itself changes — so the element survives into the next
 * row and would keep showing the first row's JSON even though its text had
 * been updated. Binding `.data` per render fixes that; returning a fresh
 * callback each time is what makes `ref` re-run, since expansion is only
 * exposed as a method.
 */
export function extractBundleRequestOverrides(
  parsed: unknown,
  environmentName?: string
): RequestProperty[] {
  const overrides: RequestProperty[] = [];
  if (environmentName) {
    overrides.push({
      PropertyName: 'TargetEnvironmentName',
      PropertyValue: environmentName
    });
  }
  if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
    const reqProps = (parsed as { RequestProperties?: RequestProperty[] })
      .RequestProperties;
    if (Array.isArray(reqProps)) {
      for (const rp of reqProps) {
        if (rp?.PropertyName?.trim()) {
          overrides.push(rp);
        }
      }
    }
  }
  return overrides;
}

const showJson =
  (
    raw: string | null | undefined,
    environmentName?: string,
    projectName?: string
  ) =>
  (element?: Element) => {
    if (!element) return;
    const viewer = element as unknown as HegsJsonViewer;
    const parsed = parseJson(raw);
    const requestOverrides = extractBundleRequestOverrides(
      parsed,
      environmentName
    );
    viewer.data = parsed;
    const nextContext: VariableResolutionContext = {
      environmentName: environmentName || undefined,
      projectName: projectName || undefined,
      requestOverrides:
        requestOverrides.length > 0 ? requestOverrides : undefined,
      locationKind: 'bundle-request'
    };
    const prevKey = viewer.resolutionContext
      ? computeResolutionContextKey(viewer.resolutionContext)
      : '';
    if (
      prevKey !== computeResolutionContextKey(nextContext) ||
      viewer.resolutionContext?.locationKind !== nextContext.locationKind
    ) {
      viewer.resolutionContext = nextContext;
    }
    viewer.expand('**');
  };

/** Malformed JSON renders as the raw string rather than blowing up the grid. */
function parseJson(raw: string | null | undefined): unknown {
  if (!raw) return {};
  try {
    return JSON.parse(raw);
  } catch {
    return raw;
  }
}

@customElement('page-project-bundles')
export class PageProjectBundles extends ResponsiveMixin(PageElement) {
  @property({ type: String })
  project: string | undefined;

  @property({ type: Boolean })
  loading = true;

  @property({ type: String })
  bundleNameFilter = '';

  static get styles() {
    return css`
      :host {
        display: flex;
        width: 100%;
        height: 100%;
        flex-direction: column;
      }

      .header {
        display: flex;
        align-items: center;
        gap: 10px;
        margin-bottom: var(--lumo-space-m);
        padding: var(--lumo-space-m) var(--lumo-space-m) 0 var(--lumo-space-m);
        flex-wrap: wrap;
      }

      .header vaadin-combo-box {
        padding: 0;
        margin: 0;
      }

      h2 {
        margin: 0;
        color: #333;
      }

      vaadin-grid {
        height: 100%;
      }

      @media (max-width: 768px) {
        vaadin-grid-cell-content {
          white-space: normal;
          word-wrap: break-word;
          overflow-wrap: break-word;
        }
      }
    `;
  }

  private bundledRequests: Array<BundledRequestsApiModel> = [];
  private filteredBundledRequests: Array<BundledRequestsApiModel> = [];
  private projectData: EnvironmentApiModelTemplateApiModel | undefined;

  @state()
  private uniqueBundleNames: string[] = [];

  @state()
  private previewEnvironmentName = '';

  @state()
  private projectEnvironmentNames: string[] = [];

  @query('bundle-editor-dialog')
  private bundleEditorDialog!: BundleEditorDialog;

  @query('#grid') grid: Grid | undefined;

  // Bound header renderer to avoid creating new function references on each render
  private _boundHandleBundleNameFilterChange =
    this.handleBundleNameFilterChange.bind(this);

  private updateUniqueBundleNames() {
    const names = new Set<string>();
    this.bundledRequests.forEach(bundle => {
      if (bundle.BundleName) {
        names.add(bundle.BundleName);
      }
    });
    this.uniqueBundleNames = Array.from(names).sort();
  }

  private applyBundleNameFilter() {
    if (!this.bundleNameFilter) {
      this.filteredBundledRequests = [...this.bundledRequests];
    } else {
      this.filteredBundledRequests = this.bundledRequests.filter(
        bundle => bundle.BundleName === this.bundleNameFilter
      );
    }
  }

  private handleBundleNameFilterChange(e: CustomEvent) {
    const comboBox = e.target as ComboBox;
    this.bundleNameFilter = comboBox.value || '';
    this.applyBundleNameFilter();
  }

  bundleNameHeaderRenderer() {
    return html`
      <vaadin-grid-sorter
        path="BundleName"
        direction="asc"
        style="align-items: normal"
        >Bundle Name</vaadin-grid-sorter
      >
      <vaadin-combo-box
        clear-button-visible
        focus-target
        .items="${this.uniqueBundleNames}"
        placeholder="Select bundle..."
        style="width: 200px"
        theme="small"
        .value="${this.bundleNameFilter}"
        @value-changed="${this._boundHandleBundleNameFilterChange}"
      ></vaadin-combo-box>
    `;
  }

  render() {
    return html`
      <project-workspace-nav
        .projectId=${this.projectData?.Project?.ProjectId}
        .projectName=${this.project ?? this.projectData?.Project?.ProjectName ?? ''}
        activeTab="bundles"
      ></project-workspace-nav>
      <dorc-spinner
        style="--dorc-spinner-z-index: 1000"
        ?hidden="${!this.loading}"
      ></dorc-spinner>

      <div class="header">
        <h2>${this.project} Bundles</h2>
        <vaadin-combo-box
          clear-button-visible
          .items="${this.projectEnvironmentNames}"
          placeholder="Preview as environment..."
          style="width: 240px"
          theme="small"
          .value="${this.previewEnvironmentName}"
          @value-changed="${(e: CustomEvent<{ value: string }>) => {
            this.previewEnvironmentName = e.detail.value ?? '';
          }}"
        ></vaadin-combo-box>
      </div>

      <vaadin-details
        opened
        summary="Bundles"
        style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; margin: 0px;"
      >
        <vaadin-button
          theme="primary small"
          @click=${this._openAddBundleDialog}
        >
          Add
        </vaadin-button>
      </vaadin-details>

      <vaadin-grid
        id="grid"
        .items="${this.filteredBundledRequests}"
        column-reordering-allowed
        multi-sort
        theme="compact row-stripes no-row-borders no-border"
        multi-sort-priority="append"
      >
        <vaadin-grid-column
          path="BundleName"
          header="Bundle Name"
          auto-width
          flex-grow="0"
          resizable
          ${columnHeaderRenderer(this.bundleNameHeaderRenderer, [
            this.uniqueBundleNames,
            this.bundleNameFilter
          ])}
        ></vaadin-grid-column>
        <vaadin-grid-column
          ${columnBodyRenderer(this._typeRenderer, [])}
          header="Type"
          auto-width
          flex-grow="0"
          resizable
          ?hidden="${this._narrowScreen}"
        ></vaadin-grid-column>
        <vaadin-grid-column
          path="RequestName"
          header="Request Name"
          auto-width
          flex-grow="0"
          resizable
        ></vaadin-grid-column>
        <vaadin-grid-sort-column
          path="Sequence"
          header="Sequence"
          auto-width
          flex-grow="0"
          resizable
          direction="asc"
          ?hidden="${this._narrowScreen}"
        ></vaadin-grid-sort-column>
        <vaadin-grid-column
          ${columnBodyRenderer(this.bundleControlsRenderer, [])}
          resizable
          flex-grow="0"
        ></vaadin-grid-column>
        <vaadin-grid-column
          path="Request"
          header="Request"
          resizable
          ${columnBodyRenderer(this._jsonRenderer, [
            this.previewEnvironmentName,
            this.project
          ])}
          ?hidden="${this._narrowScreen}"
        ></vaadin-grid-column>
      </vaadin-grid>

      <bundle-editor-dialog
        @bundle-saved=${this._handleBundleSaved}
      ></bundle-editor-dialog>
    `;
  }

  protected override firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);

    this.addEventListener(
      'edit-bundle-request',
      this._handleEditBundle as EventListener
    );
    this.addEventListener(
      'delete-bundle-request',
      this._handleDeleteBundle as unknown as EventListener
    );

    // Get project name from URL
    const projectName = location.pathname.split('/')[2];
    this.project = decodeURIComponent(projectName);

    this.loadProjectData();
  }

  private loadProjectData() {
    const api = new RefDataProjectEnvironmentMappingsApi(dorcApiConfiguration);
    if (this.project !== undefined) {
      api
        .refDataProjectEnvironmentMappingsGet({
          project: this.project,
          includeRead: true
        })
        .subscribe(
          (data: EnvironmentApiModelTemplateApiModel) => {
            this.projectData = data;
            this.projectEnvironmentNames = (data.Items ?? [])
              .map(e => e.EnvironmentName ?? '')
              .filter(Boolean)
              .sort();
            this.fetchBundledRequests();
          },
          (err: any) => {
            console.error(err);
            void navigate('not-found');
          }
        );
    }
  }

  private _openAddBundleDialog() {
    const projects = this.projectData?.Project
      ? [this.projectData.Project]
      : [];
    this.bundleEditorDialog.openNew(projects, this.uniqueBundleNames);
  }

  private _handleBundleSaved() {
    this.fetchBundledRequests();
  }

  bundleControlsRenderer(item: BundledRequestsApiModel) {
    return html` <bundle-request-controls .value="${item}">
    </bundle-request-controls>`;
  }

  private _handleEditBundle(e: CustomEvent) {
    const projects = this.projectData?.Project
      ? [this.projectData.Project]
      : [];
    this.bundleEditorDialog.openEdit(
      e.detail.value,
      projects,
      this.uniqueBundleNames
    );
  }

  private async _handleDeleteBundle(e: CustomEvent) {
    const bundle = e.detail.value as BundledRequestsApiModel;

    if (bundle.Id) {
      const confirmDelete = await confirmPrompt(
        'Are you sure you want to delete this bundle request: ' +
          bundle.BundleName +
          '-' +
          bundle.RequestName +
          '?'
      );

      if (confirmDelete) {
        const api = new BundledRequestsApi(dorcApiConfiguration);
        api.bundledRequestsDelete({ id: bundle.Id }).subscribe({
          next: () => {
            this.fetchBundledRequests();
          },
          error: error => {
            console.error('Error deleting bundle request:', error);
            new ErrorNotification().open();
          }
        });
      }
    }
  }

  _jsonRenderer(bundle: BundledRequestsApiModel) {
    // The viewer is configured through a method, so `ref` fires exactly when
    // the element exists rather than querying it back out of the cell.
    return html`<hegs-json-viewer
      style="font-size: small"
      ${ref(
        showJson(
          bundle.Request,
          this.previewEnvironmentName,
          this.project ?? undefined
        )
      )}
    ></hegs-json-viewer>`;
  }

  _typeRenderer(bundle: BundledRequestsApiModel) {
    // API returns Type as string name ("JobRequest", "CopyEnvBuild") not number
    return html`<span
      >${(bundle.Type as unknown as string) || 'Unknown'}</span
    >`;
  }

  private fetchBundledRequests() {
    const api = new BundledRequestsApi(dorcApiConfiguration);
    const projectNames = this.project ? [this.project] : [];

    api.bundledRequestsGet({ projectNames }).subscribe({
      next: data => {
        this.bundledRequests = data.sort((a, b) => {
          const nameCompare = (a.BundleName || '').localeCompare(
            b.BundleName || ''
          );

          if (nameCompare === 0) {
            const seqA = a.Sequence || 0;
            const seqB = b.Sequence || 0;
            return seqA - seqB;
          }

          return nameCompare;
        });

        this.updateUniqueBundleNames();
        this.applyBundleNameFilter();

        this.grid?.clearCache();

        this.loading = false;
      },
      error: error => {
        console.error('Error fetching bundled requests:', error);
        new ErrorNotification().open();
        this.loading = false;
      }
    });
  }
}
