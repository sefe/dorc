import { confirmPrompt } from '../confirm-prompt';
import { css, nothing, PropertyValues } from 'lit';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/grid/vaadin-grid';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { Notification } from '@vaadin/notification';
import {
  AccessControlType,
  DatabaseApiModel,
  EnvironmentApiModel,
  RefDataEnvironmentsApi
} from '../../apis/dorc-api';
import '@vaadin/button';
import '@vaadin/icon';
import '@vaadin/details';
import '@vaadin/horizontal-layout';
import '../make-like-production-dialog';
import '../add-edit-environment';
import { PageEnvBase } from './page-env-base';
import { hasTag } from '../../helpers/tag-parser';
import '../add-edit-access-control';
import { AddEditAccessControl } from '../add-edit-access-control';
import GlobalCache from '../../global-cache';
import { ResetAppPasswordBehalf } from '../reset-app-password-behalf';
import '../reset-app-password-behalf';
import '../../icons/dorc-icons.js';
import '../dorc-spinner';
import { SuccessNotification } from '../notifications/success-notification';
import { ErrorNotification } from '../notifications/error-notification';
import { retrieveErrorMessage } from '../../helpers/errorMessage-retriever';
import { MakeLikeProductionDialog } from '../make-like-production-dialog.ts';
import '@vaadin/tooltip';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';

@customElement('env-control-center')
export class EnvControlCenter extends PageEnvBase {
  get userRoles(): string[] {
    return this._userRoles;
  }

  set userRoles(value: string[]) {
    this._userRoles = value;
    if (this._userRoles.find(p => p === 'Admin') === undefined) {
      this.isAdmin = false;
      return;
    }
    this.isAdmin = true;
  }

  private _userRoles: string[] = [];

  private envHistoryUriStart = '/env-history?id=';

  @state() private mappedProjects: string[] | undefined;

  @property({ type: String }) secureName = '';

  @state()
  private isEnvOwner = false;

  @state()
  private isAdmin = false;

  @state()
  private isDeletingEnvironment = false;

  private appDbServer: DatabaseApiModel | undefined;

  static get styles() {
    return css`
      :host {
        display: inline-block;
        width: 100%;
      }

      vaadin-button {
        color: var(--dorc-ctrl-btn-text, rgba(27, 43, 65, 0.72));
        background-color: var(--dorc-ctrl-btn-bg, var(--dorc-warning-bg));
      }

      vaadin-button:disabled,
      vaadin-button[disabled] {
        background-color: var(--dorc-ctrl-disabled-bg, var(--dorc-bg-tertiary));
        color: var(--dorc-ctrl-disabled-text, var(--dorc-text-secondary));
      }

      vaadin-button.not-endur {
        display: none;
      }

      a {
        color: inherit; /* blue colors for links too */
        text-decoration: inherit; /* no underline */
      }

      a.plain {
        text-decoration: underline;
        color: var(--dorc-link-color);
      }

      .delete-progress {
        padding: 8px 0 4px 0;
        color: var(--dorc-text-secondary);
      }

      .control-center-summary {
        display: inline-flex;
        align-items: center;
        gap: var(--lumo-space-xs, 0.375rem);
        white-space: nowrap;
      }

      .control-center-summary vaadin-icon {
        width: var(--lumo-icon-size-s);
        height: var(--lumo-icon-size-s);
        flex-shrink: 0;
      }
    `;
  }

  render() {
    return html`
      <dorc-spinner
        style="--dorc-spinner-z-index: 1000"
        ?hidden="${!this.isDeletingEnvironment}"
      ></dorc-spinner>
      <reset-app-password-behalf
        id="reset-app-password-behalf"
        .appUsers="${this.envContent?.EndurUsers ?? []}"
        .envFilter="${this.envFilter}"
        .environmentName="${this.environment?.EnvironmentName}"
        .serverName="${this.appDbServer?.ServerName}"
        .databaseName="${this.appDbServer?.Name}"
      ></reset-app-password-behalf>
      <make-like-production-dialog
        id="make-like-prod-dialog"
        .mappedProjects="${this.mappedProjects}"
        .targetEnv="${this.envContent?.EnvironmentName}"
      ></make-like-production-dialog>
      <add-edit-access-control
        id="add-edit-access-control"
        .secureName="${this.secureName}"
      ></add-edit-access-control>
      <vaadin-details
        opened
        style="border-top: 6px solid var(--dorc-ctrl-section-border, #ffad33) !important; background-color: var(--dorc-ctrl-section-bg, #fff5e6); padding-left: 4px; margin: 0px;"
      >
        <vaadin-details-summary slot="summary">
          <span class="control-center-summary">
            <vaadin-icon icon="dorc:control-center"></vaadin-icon>
            <span>Environment Control Center</span>
          </span>
        </vaadin-details-summary>
        <div style="padding-left: 30px">
          <vaadin-button
            title="${
              this.environment?.IsEphemeral &&
              this.environment?.EphemeralState?.toLowerCase() !== 'torndown' &&
              !(
                this.isAdmin &&
                this.environment?.EphemeralState?.toLowerCase() ===
                  'teardownfailed'
              )
                ? 'Active ephemeral environments must be torn down via Tear Down Now before deletion'
                : 'Delete Environment & Properties'
            }"
            @click="${this.deleteEnvironment}"
            ?disabled="${
              Boolean(
                this.environment?.IsEphemeral &&
                this.environment?.EphemeralState?.toLowerCase() !==
                  'torndown' &&
                !(
                  this.isAdmin &&
                  this.environment?.EphemeralState?.toLowerCase() ===
                    'teardownfailed'
                )
              ) ||
              !(
                this.isAdmin ||
                (this.isEnvOwner && !this.environment?.EnvironmentIsProd)
              ) ||
              this.isDeletingEnvironment
            }"
          >
            <vaadin-icon icon="dorc:trash" slot="prefix"></vaadin-icon>${
              this.isDeletingEnvironment
                ? 'Deleting Environment...'
                : 'Delete Environment...'
            }</vaadin-button
          >
          ${
            this.environment?.IsEphemeral &&
            this.environment?.EphemeralState?.toLowerCase() !== 'torndown' &&
            !(
              this.isAdmin &&
              this.environment?.EphemeralState?.toLowerCase() ===
                'teardownfailed'
            )
              ? html`<div
                  class="ephemeral-delete-hint"
                  style="font-size: 0.78rem; color: var(--dorc-text-secondary); margin: 2px 0 6px;"
                >
                  Active ephemeral environments must be torn down via
                  <strong>Tear Down Now</strong> before deletion.
                </div>`
              : ''
          }
          <vaadin-button
            title="Environment History"
            ?disabled="${this.environment === undefined}"
            @click="${this.openEnvHistory}"
          >
            <vaadin-icon
              slot="prefix"
              icon="dorc:environment-history"
            ></vaadin-icon
            >Environment History</vaadin-button
          >
          <vaadin-button
            aria-label="Access Control..."
            @click="${this.openAccessControl}"
          >
            <vaadin-tooltip
              slot="tooltip"
              text="Access Control..."
            ></vaadin-tooltip>
            <vaadin-icon
              slot="prefix"
              icon="dorc:access-control"
            ></vaadin-icon
            >Environment Access...</vaadin-button
          >
          <vaadin-button
            id="mlp"
            title="Configure with predefined suite of requests"
            @click="${this.makeLikeProd}"
            ?disabled="${
              Boolean(this.environment?.EnvironmentIsProd) ||
              !(
                this.environment?.UserEditable ||
                this.isEnvOwner ||
                this.isAdmin
              )
            }"
          >
            <vaadin-icon icon="dorc:bundles" slot="prefix"></vaadin-icon>Bundle
            Request...</vaadin-button
          >
          <vaadin-button
            id="reset-others-password"
            title="Reset SQL Account Password for another user for Database with '${this.environment?.Details?.ThinClient}' tag"
            @click="${this.resetAppPasswordBehalf}"
            ?hidden="${!this.isEndur}"
            .disabled="${
              this.environment?.EnvironmentIsProd ||
              !(
                this.environment?.UserEditable ||
                this.isEnvOwner ||
                this.isAdmin
              )
            }"
          >
            <vaadin-icon icon="dorc:password-reset" slot="prefix"></vaadin-icon
            >Reset SQL Account Password for...</vaadin-button
          >
          ${
            this.isDeletingEnvironment
              ? html`
                  <div class="delete-progress" role="status" aria-live="polite">
                    Deleting '${this.environment?.EnvironmentName}' and its
                    properties. This can take a minute or two for an environment
                    with a lot of history - please leave this page open.
                  </div>
                `
              : nothing
          }
        </div>
      </vaadin-details>
    `;
  }

  constructor() {
    super();

    this.addEventListener(
      'close-mlp-dialog',
      this.closeMlpDialog as EventListener
    );

    const gc = GlobalCache.getInstance();
    if (gc.userRoles === undefined) {
      gc.allRolesResp?.subscribe({
        next: (data: string[]) => {
          this.userRoles = data;
        },
        error: (err: string) => console.error(err),
        complete: () => console.log('finished loading user roles')
      });
    } else {
      this.userRoles = gc.userRoles;
    }
  }

  openEnvHistory() {
    window.open(
      this.envHistoryUriStart + (this.environment?.EnvironmentId ?? 0)
    );
  }

  isEnvironmentOwner() {
    const api = new RefDataEnvironmentsApi(dorcApiConfiguration);
    api
      .refDataEnvironmentsIsEnvironmentOwnerGet({
        envName: this.environment?.EnvironmentName ?? ''
      })
      .subscribe(value => {
        this.isEnvOwner = value;
      });
  }

  notifyEnvironmentReady() {
    if (!this.environment?.EnvironmentName) {
      return;
    }
    this.isEnvironmentOwner();
  }

  firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);
  }

  openAccessControl() {
    this.secureName = this.environment?.EnvironmentName ?? '';

    const addEditAccessControl = this.shadowRoot?.getElementById(
      'add-edit-access-control'
    ) as AddEditAccessControl;

    addEditAccessControl.open(this.secureName, AccessControlType.Environment);
  }

  closeMlpDialog() {
    const dialog = this.shadowRoot?.getElementById(
      'make-like-prod-dialog'
    ) as MakeLikeProductionDialog;
    dialog.closeDialog();
    Notification.show('Completed Queuing Make Like Prod', {
      theme: 'success',
      position: 'bottom-start',
      duration: 5000
    });
  }

  async deleteEnvironment() {
    if (this.isDeletingEnvironment) {
      return;
    }

    // Snapshot before awaiting, so the environment deleted and the one named in
    // the success notification are the one the user was asked about.
    const environment = this.environment;
    const answer = await confirmPrompt(
      'Are you sure you want to delete your environment and properties?'
    );
    if (answer) {
      if (environment !== undefined) {
        const api = new RefDataEnvironmentsApi(dorcApiConfiguration);
        this.isDeletingEnvironment = true;
        api
          .refDataEnvironmentsDelete({ environmentApiModel: environment })
          .subscribe({
            next: (data: boolean) => {
              if (data) {
                const message = `The Environment ${
                  environment?.EnvironmentName
                } has been deleted from DOrc`;

                const notification = new SuccessNotification();
                notification.setAttribute('successMessage', message);
                this.shadowRoot?.appendChild(notification);
                notification.open();

                const event = new CustomEvent('environment-deleted', {
                  detail: {
                    Environment: environment
                  },
                  bubbles: true,
                  composed: true
                });
                this.dispatchEvent(event);
              } else {
                this.showDeleteError(
                  environment,
                  'The server reported that the environment was not deleted.'
                );
              }
            },
            error: (err: any) => {
              this.showDeleteError(environment, err);
              this.isDeletingEnvironment = false;
            },
            complete: () => {
              this.isDeletingEnvironment = false;
            }
          });
      }
    }
  }

  private showDeleteError(
    environment: EnvironmentApiModel | undefined,
    err: any
  ) {
    // The reason lives in the response the API sends back - a timeout, a privilege problem and an
    // environment that has already gone all need different things from the user, and the previous
    // 'Failed to delete your environment' alert told them apart from none of them.
    // The snapshot, not a fresh read: this runs after the confirmation and a
    // network round trip, so naming `this.environment` could report a failure
    // against whichever environment is loaded by then.
    const message = `Failed to delete environment '${
      environment?.EnvironmentName
    }'. ${retrieveErrorMessage(err)}`;

    const notification = new ErrorNotification();
    notification.setAttribute('errorMessage', message);
    this.shadowRoot?.appendChild(notification);
    notification.open();
    console.error(err);
  }

  resetAppPasswordBehalf() {
    const dialog = this.shadowRoot?.getElementById(
      'reset-app-password-behalf'
    ) as ResetAppPasswordBehalf;
    dialog.open();
  }

  makeLikeProd() {
    const mlp = this.shadowRoot?.getElementById(
      'make-like-prod-dialog'
    ) as MakeLikeProductionDialog;

    mlp.Open();
  }

  notifyEnvironmentContentReady(): void {
    if (
      this.environment?.EnvironmentName?.toLowerCase().indexOf('endur') !== -1
    ) {
      this.isEndur = true;
    } else {
      this.isEndur = false;
    }

    this.envFilter =
      this.environment?.Details?.ThinClient !== null
        ? this.environment?.Details?.ThinClient
        : undefined;

    this.mappedProjects = this.envContent?.MappedProjects?.map(
      p => p.ProjectName ?? ''
    );

    // since ThinClient is a DB tag and DB type and environment filter, we can use
    // it to find the app database server — matched as tag membership over the
    // semicolon-separated Tags list.
    this.appDbServer = this.envContent?.DbServers?.find(s =>
      hasTag(s.Tags, this.environment?.Details?.ThinClient)
    );
  }
}
