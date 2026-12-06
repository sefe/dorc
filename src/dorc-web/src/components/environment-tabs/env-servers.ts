import '@vaadin/details';
import '@vaadin/grid/vaadin-grid';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/dialog';
import '../../icons/dorc-icons.js';
import '@vaadin/icon';
import type { DialogOpenedChangedEvent } from '@vaadin/dialog';
import { css, PropertyValues } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import '../add-edit-server';
import '../attach-server';
import '../attached-servers';
import { Notification } from '@vaadin/notification';
import { PageEnvBase } from './page-env-base';
import { RefDataServersApi, ServerApiModel } from '../../apis/dorc-api';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import { defaultVariableResolutionClientCache } from '../../variable-resolution/variable-resolution-client-cache';
import { dialogFooterRenderer, dialogRenderer } from '@vaadin/dialog/lit';

@customElement('env-servers')
export class EnvServers extends PageEnvBase {
  @property({ type: Boolean }) envReadOnly = false;

  @property({ type: Array }) servers: Array<ServerApiModel> | undefined;

  @state()
  private attachServerDialogOpened = false;

  static get styles() {
    return css`
      :host {
        display: flex;
        flex-direction: column;
        width: 100%;
        height: 100%;
      }
      .span {
        font-family: var(--lumo-font-family);
      }
      .center {
        margin: 10px 20px 10px;
        width: 100%;
        padding: 10px;
      }
      .inline {
        display: flex;
        align-items: center;
        gap: var(--lumo-space-s);
        padding: var(--lumo-space-s) 0;
      }
      .buttons {
        font-size: var(--lumo-font-size-s);
        color: var(--dorc-link-color);
        padding: var(--lumo-space-xs);
      }
      vaadin-details {
        overflow: hidden;
        width: calc(100% - 4px);
        flex: 1;
        min-height: 0;
        --divider-color: var(--dorc-border-color);
        display: flex;
        flex-direction: column;
      }
      vaadin-details::part(content) {
        flex: 1;
        min-height: 0;
        display: flex;
        flex-direction: column;
        overflow: hidden;
        padding: 0;
      }
      .details-content {
        display: flex;
        flex-direction: column;
        flex: 1;
        min-height: 0;
      }
      .servers-wrapper {
        flex: 1;
        min-height: 0;
        display: flex;
        flex-direction: column;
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
    `;
  }

  render() {
    return html`
      <vaadin-details
        opened
        style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-right: 4px; margin: 0px; box-sizing: border-box;"
      >
        <vaadin-details-summary slot="summary">
          <div class="summary-bar">
            <vaadin-icon icon="dorc:server" theme="small"></vaadin-icon>
            Application Server Details
            <span class="count-badge">${this.servers?.length ?? 0}</span>
          </div>
        </vaadin-details-summary>
        <div class="details-content">
          <div class="inline">
            <vaadin-button
              title="Attach Server"
              @click="${this.openAttachServerDialog}"
              .disabled="${this.envReadOnly}"
            >
              <vaadin-icon icon="dorc:link" slot="prefix"></vaadin-icon>
              Attach Server
            </vaadin-button>
            <vaadin-dialog
              id="attach-server-dialog"
              header-title="Attach Server"
              .opened="${this.attachServerDialogOpened}"
              draggable
              @opened-changed="${(event: DialogOpenedChangedEvent) => {
                this.attachServerDialogOpened = event.detail.value;
              }}"
              ${dialogRenderer(this.renderAttachServerDialog, [this.environmentId])}
              ${dialogFooterRenderer(this.renderAttachServerFooter, [])}
            ></vaadin-dialog>
          </div>
          <div class="servers-wrapper">
            <attached-servers
              id="attached-servers"
              .envId="${this.environmentId ?? 0}"
              .envContent="${this.envContent}"
              .servers="${this.servers}"
              .readonly="${this.envReadOnly}"
            ></attached-servers>
          </div>
        </div>
      </vaadin-details>
    `;
  }

  private renderAttachServerDialog = () => html`
    <attach-server
      .envId="${this.environmentId}"
      @server-attached="${this._serverAttached}"
    ></attach-server>
  `;

  private renderAttachServerFooter = () => html`
    <vaadin-button @click="${this.closeAttachServerDialog}"
      >Close</vaadin-button
    >
  `;

  constructor() {
    super();

    super.loadEnvironmentInfo();
  }

  protected firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);

    this.addEventListener(
      'environment-stale',
      this.environmentStale as EventListener
    );
    this.addEventListener(
      'server-tags-updated',
      this.environmentStale as EventListener
    );
  }

  private environmentStale() {
    if (!this.environment) {
      console.error(
        'Cannot refresh server details before the environment loads.'
      );
      return;
    }
    this.loadServers();
  }

  _serverAttached(e: CustomEvent) {
    this.serverAttachSuccess(e.detail.message);
    this.closeAttachServerDialog();
  }

  serverAttachSuccess(text: string) {
    defaultVariableResolutionClientCache.clear();
    this.environmentStale();
    Notification.show(text, {
      theme: 'success',
      position: 'bottom-start',
      duration: 5000
    });
  }

  override notifyEnvironmentReady() {
    this.envReadOnly = !this.environment?.UserEditable;
    this.loadServers();
  }

  private loadServers() {
    // The base class assigns `environment` (which fires this hook) before it assigns
    // `environmentId` on the cold-cache path, so derive the id from the environment.
    const envId = this.environment?.EnvironmentId ?? this.environmentId;
    if (!envId || envId <= 0) return;
    new RefDataServersApi(dorcApiConfiguration)
      .refDataServersByEnvIdEnvIdGet({ envId })
      .subscribe({
        next: (data: ServerApiModel[]) => {
          this.servers = data;
        },
        error: (err: any) => console.error(err)
      });
  }

  private openAttachServerDialog() {
    this.attachServerDialogOpened = true;
  }

  private closeAttachServerDialog() {
    this.attachServerDialogOpened = false;
  }
}
