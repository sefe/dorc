import { css, nothing } from 'lit';
import { keyed } from 'lit/directives/keyed.js';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import '@vaadin/details';
import '@vaadin/dialog';
import '@vaadin/grid/vaadin-grid';
import '@vaadin/grid/vaadin-grid-sort-column';
import '../../icons/dorc-icons.js';
import '@vaadin/icon';
import '@vaadin/tooltip';
import { columnBodyRenderer } from '@vaadin/grid/lit';
import type { DialogOpenedChangedEvent } from '@vaadin/dialog';
import { dialogFooterRenderer, dialogRenderer } from '@vaadin/dialog/lit';
import { Notification } from '@vaadin/notification';
import { ContainerApiModel, RefDataContainersApi } from '../../apis/dorc-api';
import '../add-edit-container';
import '../attach-container';
import '../resource-tags';
import { joinTags, splitTags } from '../../helpers/tag-parser';
import { map } from 'lit/directives/map.js';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import { defaultVariableResolutionClientCache } from '../../variable-resolution/variable-resolution-client-cache';
import { navigate } from '../../router/router';
import { PageEnvBase } from './page-env-base';
import { confirmSharedResourceChange } from '../../helpers/shared-resource-confirm';

@customElement('env-containers')
export class EnvContainers extends PageEnvBase {
  @property({ type: Boolean }) private envReadOnly = true;

  @state() private canCreateDefinition = false;

  @property({ type: Array }) private containers: ContainerApiModel[] = [];

  @state() private attachDialogOpened = false;

  @state() private editDialogOpened = false;

  @state() private editing: ContainerApiModel = {};

  @state() private tagsDialogOpened = false;

  @state() private tagsItem: ContainerApiModel | undefined;

  static get styles() {
    return css`
      :host {
        display: flex;
        flex-direction: column;
        width: 100%;
        height: 100%;
      }
      vaadin-details {
        overflow: hidden;
        width: calc(100% - 4px);
        flex: 1;
        min-height: 0;
        display: flex;
        flex-direction: column;
      }
      vaadin-details::part(content) {
        flex: 1;
        min-height: 0;
        display: flex;
        flex-direction: column;
        overflow: hidden;
      }
      .details-content {
        display: flex;
        flex-direction: column;
        flex: 1;
        min-height: 0;
      }
      vaadin-grid {
        flex: 1;
        min-height: 0;
      }
      .row-button {
        font-size: var(--lumo-font-size-s);
        color: var(--dorc-link-color);
        padding: var(--lumo-space-xs);
      }
      .tag {
        font-size: var(--lumo-font-size-s);
        font-family: monospace;
        background-color: var(--dorc-chip-bg);
        color: var(--dorc-chip-text);
        display: inline-block;
        padding: 3px;
        margin: 3px;
        text-decoration: none;
        border-radius: 3px;
      }
      .summary-bar {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-s);
        font-weight: 400;
      }
      .summary-bar vaadin-icon {
        color: var(--dorc-link-color);
      }
      .count-badge {
        background-color: var(--dorc-link-color);
        color: var(--dorc-bg-primary);
        border-radius: 1em;
        font-size: var(--lumo-font-size-xs);
        font-weight: 600;
        padding: 0 var(--lumo-space-s);
        line-height: 1.6;
      }
      .toolbar {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-s);
        padding: var(--lumo-space-s) 0;
      }
      .empty-state[hidden],
      vaadin-grid[hidden] {
        display: none;
      }
      .empty-state {
        display: flex;
        flex-direction: column;
        align-items: center;
        justify-content: center;
        flex: 1;
        min-height: 120px;
        color: var(--dorc-text-secondary);
        gap: var(--lumo-space-s);
      }
      .empty-state vaadin-icon {
        width: 40px;
        height: 40px;
        opacity: 0.5;
      }
    `;
  }

  constructor() {
    super();
    super.loadEnvironmentInfo();
  }

  render() {
    return html`
      <vaadin-details
        opened
        style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-right: 4px; margin: 0px; box-sizing: border-box;"
      >
        <vaadin-details-summary slot="summary">
          <div class="summary-bar">
            <vaadin-icon icon="dorc:container" theme="small"></vaadin-icon>
            Container Details
            <span class="count-badge">${this.containers.length}</span>
          </div>
        </vaadin-details-summary>
        <div class="details-content">
          <div class="toolbar">
            <vaadin-button
              title="Attach Container"
              .disabled="${this.envReadOnly}"
              @click="${() => (this.attachDialogOpened = true)}"
            >
              <vaadin-icon icon="dorc:link" slot="prefix"></vaadin-icon>
              Attach Container</vaadin-button
            >
            <vaadin-button
              title="New Container"
              .disabled="${this.envReadOnly || !this.canCreateDefinition}"
              @click="${this.openCreateDialog}"
            >
              <vaadin-icon icon="dorc:plus" slot="prefix"></vaadin-icon>
              New Container</vaadin-button
            >
          </div>
          <div class="empty-state" ?hidden="${this.containers.length !== 0}">
            <vaadin-icon icon="dorc:container"></vaadin-icon>
            <span>No containers attached to this environment yet</span>
          </div>
          <vaadin-grid
            id="containers-grid"
            ?hidden="${this.containers.length === 0}"
            .items="${this.containers}"
            theme="compact row-stripes no-row-borders no-border"
          >
            <vaadin-grid-sort-column
              path="Name"
              header="Name"
            ></vaadin-grid-sort-column>
            <vaadin-grid-sort-column
              path="Image"
              header="Image"
            ></vaadin-grid-sort-column>
            <vaadin-grid-sort-column
              path="Registry"
              header="Registry"
            ></vaadin-grid-sort-column>
            <vaadin-grid-sort-column
              path="HostServerName"
              header="Host Server"
            ></vaadin-grid-sort-column>
            <vaadin-grid-column
              ${columnBodyRenderer(this.tagsRenderer, [])}
              resizable
              header="Tags"
            ></vaadin-grid-column>
            <vaadin-grid-column
              ${columnBodyRenderer(this.actionsRenderer, [this.envReadOnly])}
              flex-grow="0"
              width="270px"
            ></vaadin-grid-column>
          </vaadin-grid>
        </div>
      </vaadin-details>

      <vaadin-dialog
        header-title="Attach Container"
        draggable
        .opened="${this.attachDialogOpened}"
        @opened-changed="${(e: DialogOpenedChangedEvent) => {
          this.attachDialogOpened = e.detail.value;
        }}"
        ${dialogRenderer(this.attachDialogRenderer, [this.environmentId])}
      ></vaadin-dialog>

      <vaadin-dialog
        header-title="${this.editing.Id ? 'Edit Container' : 'New Container'}"
        draggable
        .opened="${this.editDialogOpened}"
        @opened-changed="${(e: DialogOpenedChangedEvent) => {
          this.editDialogOpened = e.detail.value;
        }}"
        ${dialogRenderer(this.editDialogRenderer, [this.editing, this.environmentId])}
      ></vaadin-dialog>

      <vaadin-dialog
        header-title="Edit Container Tags for ${this.tagsItem?.Name ?? ''}"
        draggable
        .opened="${this.tagsDialogOpened}"
        @opened-changed="${(e: DialogOpenedChangedEvent) => {
          this.tagsDialogOpened = e.detail.value;
          if (!this.tagsDialogOpened) this.tagsItem = undefined;
        }}"
        ${dialogRenderer(this.tagsDialogRenderer, [this.tagsItem])}
        ${dialogFooterRenderer(this.tagsDialogFooterRenderer, [])}
      ></vaadin-dialog>
    `;
  }

  private attachDialogRenderer = () => html`
    <attach-container
      .envId="${this.environmentId}"
      @container-attached="${this.onMutated}"
    ></attach-container>
  `;

  private editDialogRenderer = () =>
    html`${keyed(
      this.editing,
      html`
        <add-edit-container
          .container="${this.editing}"
          .envId="${this.environmentId}"
          @container-saved="${this.onSaved}"
        ></add-edit-container>
      `
    )}`;

  private tagsDialogRenderer = () =>
    this.tagsItem
      ? html`<resource-tags
          .tags="${this.tagsItem.Tags}"
          tokenPrefix="ContainerNames_"
          @resource-tags-save="${this.saveTags}"
        ></resource-tags>`
      : nothing;

  private tagsDialogFooterRenderer = () => html`
    <vaadin-button @click="${() => (this.tagsDialogOpened = false)}"
      >Close</vaadin-button
    >
  `;

  private tagsRenderer = (item: ContainerApiModel) => html`
    ${map(
      splitTags(item.Tags),
      value => html`<button style="border: 0px" class="tag">${value}</button>`
    )}
  `;

  private actionsRenderer = (item: ContainerApiModel) => {
    const editColor = !item.CanEditDefinition
      ? 'var(--dorc-text-secondary)'
      : 'var(--dorc-link-color)';
    const detachColor = this.envReadOnly
      ? 'var(--dorc-text-secondary)'
      : 'var(--dorc-error-color)';
    return html`
      <vaadin-button
        class="row-button"
        aria-label="View audit history"
        theme="icon"
        @click="${() => this.openAudit(item)}"
      >
        <vaadin-tooltip
          slot="tooltip"
          text="View audit history"
        ></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:audit-history"
          style="color: var(--dorc-link-color)"
        ></vaadin-icon>
      </vaadin-button>
      <vaadin-button
        class="row-button"
        aria-label="Edit container"
        theme="icon"
        ?disabled="${!item.CanEditDefinition}"
        @click="${() => this.openEditDialog(item)}"
      >
        <vaadin-tooltip slot="tooltip" text="Edit container"></vaadin-tooltip>
        <vaadin-icon icon="dorc:edit" style="color: ${editColor}"></vaadin-icon>
      </vaadin-button>
      <vaadin-button
        class="row-button"
        aria-label="Edit Container Tags"
        theme="icon"
        ?disabled="${!item.CanEditDefinition}"
        @click="${() => this.openTagsDialog(item)}"
      >
        <vaadin-tooltip
          slot="tooltip"
          text="Edit Container Tags"
        ></vaadin-tooltip>
        <vaadin-icon icon="dorc:tags" style="color: ${editColor}"></vaadin-icon>
      </vaadin-button>
      <vaadin-button
        class="row-button"
        aria-label="Detach container"
        theme="icon"
        ?disabled="${this.envReadOnly}"
        @click="${() => this.detach(item)}"
      >
        <vaadin-tooltip slot="tooltip" text="Detach container"></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:unlink"
          style="color: ${detachColor}"
        ></vaadin-icon>
      </vaadin-button>
      <vaadin-button
        class="row-button"
        aria-label="Delete container definition globally"
        theme="icon error"
        ?disabled="${!item.CanEditDefinition}"
        @click="${() => this.deleteDefinition(item)}"
      >
        <vaadin-tooltip
          slot="tooltip"
          text="Delete definition from all environments"
        ></vaadin-tooltip>
        <vaadin-icon icon="dorc:trash"></vaadin-icon>
      </vaadin-button>
    `;
  };

  private openAudit(item: ContainerApiModel) {
    const id = item.Id ?? 0;
    if (id <= 0) return;
    void navigate(`/containers/audit?containerId=${id}`);
  }

  override notifyEnvironmentReady() {
    this.envReadOnly = true;
    this.canCreateDefinition = false;
    // The base class assigns `environment` (which fires this hook) before it assigns
    // `environmentId` on the cold-cache path, so derive the id from the environment.
    this.loadContainers(this.environment?.EnvironmentId ?? this.environmentId);
  }

  private loadContainers(envId: number = this.environmentId) {
    if (envId <= 0) return;
    new RefDataContainersApi(dorcApiConfiguration)
      .refDataContainersCapabilitiesEnvIdGet({ envId })
      .subscribe({
        next: capabilities => {
          this.envReadOnly = !capabilities.CanManageMembership;
          this.canCreateDefinition = !!capabilities.CanCreateDefinition;
        },
        error: () => {
          this.envReadOnly = true;
          this.canCreateDefinition = false;
        }
      });
    new RefDataContainersApi(dorcApiConfiguration)
      .refDataContainersByEnvIdEnvIdGet({ envId })
      .subscribe({
        next: (data: ContainerApiModel[]) => {
          this.containers = data;
        },
        error: (err: any) => console.error(err)
      });
  }

  private openCreateDialog() {
    if (this.envReadOnly || !this.canCreateDefinition) return;
    this.editing = {};
    this.editDialogOpened = true;
  }

  private openEditDialog(item: ContainerApiModel) {
    if (!item.CanEditDefinition) return;
    this.editing = { ...item };
    this.editDialogOpened = true;
  }

  private openTagsDialog(item: ContainerApiModel) {
    if (!item.CanEditDefinition) return;
    this.tagsItem = item;
    this.tagsDialogOpened = true;
  }

  private async saveTags(e: CustomEvent) {
    const item = this.tagsItem && { ...this.tagsItem };
    const tags = joinTags(e.detail.tags);
    if (!item?.Id) return;
    if (!(await confirmSharedResourceChange(item, 'edit tags'))) return;
    new RefDataContainersApi(dorcApiConfiguration)
      .refDataContainersIdTagsPut({
        id: item.Id,
        resourceTagsUpdate: { ExpectedTags: item.Tags, Tags: tags }
      })
      .subscribe({
        next: () => {
          Notification.show(`Updated tags for container ${item.Name}`, {
            theme: 'success',
            position: 'bottom-start',
            duration: 5000
          });
          defaultVariableResolutionClientCache.clear();
          this.tagsDialogOpened = false;
          this.loadContainers();
        },
        error: (err: any) => {
          Notification.show(
            `Failed to update container tags: ${err.response ?? err.message ?? err}`,
            { theme: 'error', position: 'bottom-start', duration: 5000 }
          );
        }
      });
  }

  private detach(item: ContainerApiModel) {
    if (!item.Id) return;
    new RefDataContainersApi(dorcApiConfiguration)
      .refDataContainersIdEnvironmentsEnvIdDelete({
        id: item.Id,
        envId: this.environmentId
      })
      .subscribe({
        next: () => {
          defaultVariableResolutionClientCache.clear();
          Notification.show(`Container ${item.Name} detached`, {
            theme: 'success',
            position: 'bottom-start',
            duration: 5000
          });
          this.loadContainers();
        },
        error: (err: any) => {
          Notification.show(
            `Failed to detach container: ${err.response ?? err.message ?? err}`,
            { theme: 'error', position: 'bottom-start', duration: 5000 }
          );
        }
      });
  }

  private async deleteDefinition(item: ContainerApiModel) {
    if (!item.Id || !item.CanEditDefinition) return;
    if (!(await confirmSharedResourceChange(item, 'delete'))) return;
    new RefDataContainersApi(dorcApiConfiguration)
      .refDataContainersIdDelete({ id: item.Id })
      .subscribe({
        next: () => {
          defaultVariableResolutionClientCache.clear();
          this.loadContainers();
        },
        error: (err: any) =>
          Notification.show(
            `Failed to delete container definition: ${err.response ?? err.message ?? err}`,
            { theme: 'error', position: 'bottom-start', duration: 5000 }
          )
      });
  }

  private onMutated(e: CustomEvent) {
    this.attachDialogOpened = false;
    defaultVariableResolutionClientCache.clear();
    if (e.detail?.message) {
      Notification.show(e.detail.message, {
        theme: 'success',
        position: 'bottom-start',
        duration: 5000
      });
    }
    this.loadContainers();
  }

  private onSaved() {
    this.editDialogOpened = false;
    defaultVariableResolutionClientCache.clear();
    this.loadContainers();
  }
}
