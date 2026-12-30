import { css, LitElement } from 'lit';
import '@vaadin/button';
import '@vaadin/icon';
import '../../icons/dorc-icons.js';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { DaemonStatusApi, DaemonStatusApiModel } from '../../apis/dorc-api';
import '@vaadin/tooltip';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';

@customElement('daemon-controls')
export class DaemonControls extends LitElement {
  @property({ type: Object }) daemonDetails: DaemonStatusApiModel | undefined;

  @property({ type: Number })
  envId = 0;

  @property({ type: String })
  error = '';

  @property({ type: Boolean })
  userEditable = false;

  static get styles() {
    return css`
      :host {
        display: inline-flex;
        align-items: center;
        flex-wrap: nowrap;
        gap: var(--lumo-space-xs);
      }
      vaadin-button {
        padding: 0px;
        margin: 0px;
      }
    `;
  }

  render() {
    return html`
      <div>
        <vaadin-button
          id="start"
          aria-label="Start"
          theme="icon"
          ?disabled="${this.startDisabled}"
          @click="${this.serviceStart}"
        >
          <vaadin-tooltip slot="tooltip" text="Start"></vaadin-tooltip>
          <vaadin-icon
            icon="dorc:play"
            style="color: ${
              this.startDisabled
                ? 'var(--dorc-text-secondary)'
                : 'var(--dorc-link-color)'
            }"
          ></vaadin-icon>
        </vaadin-button>
        <vaadin-button
          aria-label="Stop"
          theme="icon"
          ?disabled="${this.stopDisabled}"
          @click="${this.serviceStop}"
        >
          <vaadin-tooltip slot="tooltip" text="Stop"></vaadin-tooltip>
          <vaadin-icon
            icon="dorc:stop"
            style="color: ${this.stopDisabled ? 'var(--dorc-text-secondary)' : 'var(--dorc-link-color)'}"
          ></vaadin-icon>
        </vaadin-button>
        <vaadin-button
          aria-label="Restart"
          theme="icon"
          ?disabled="${this.restartDisabled}"
          @click="${this.serviceRestart}"
        >
          <vaadin-tooltip slot="tooltip" text="Restart"></vaadin-tooltip>
          <vaadin-icon
            icon="dorc:restart"
            style="color: ${
              this.restartDisabled
                ? 'var(--dorc-text-secondary)'
                : 'var(--dorc-link-color)'
            }"
          ></vaadin-icon>
        </vaadin-button>
        <span style="color: darkred">${this.error}</span>
      </div>
    `;
  }

  private get isUnsupported() {
    return this.daemonDetails?.Status?.toLowerCase() === 'unsupported';
  }

  get startDisabled() {
    return (
      this.isUnsupported ||
      this.daemonDetails?.Status?.toLowerCase() === 'running' ||
      this.userEditable !== true
    );
  }

  get stopDisabled() {
    return (
      this.isUnsupported ||
      this.daemonDetails?.Status?.toLowerCase() === 'stopped' ||
      this.userEditable !== true
    );
  }

  get restartDisabled() {
    return (
      this.isUnsupported ||
      this.daemonDetails?.Status?.toLowerCase() === 'stopped' ||
      this.userEditable !== true
    );
  }

  serviceStart() {
    this.requestChange('Starting');
  }

  serviceStop() {
    this.requestChange('Stopping');
  }

  serviceRestart() {
    this.requestChange('Restarting');
  }

  requestChange(requestedChange: string) {
    if (this.daemonDetails !== undefined) {
      const api = new DaemonStatusApi(dorcApiConfiguration);

      this.daemonDetails.Status = requestedChange;
      this.updateParentWith(this.daemonDetails);
      api
        .daemonStatusPut({ daemonStatusApiModel: this.daemonDetails })
        .subscribe(
          (data: DaemonStatusApiModel) => {
            this.daemonDetails = data;
            this.updateParentWith(data);
          },
          (err: any) => {
            if (err.response.ExceptionMessage !== undefined)
              this.error = err.response.ExceptionMessage;
            else this.error = err.response;

            console.log(
              `Error while trying to ${requestedChange} on ${
                this.daemonDetails?.ServerName
              }: ${this.daemonDetails?.DaemonName}`
            );
          }
        );
    }
  }

  private updateParentWith(data: DaemonStatusApiModel) {
    const event = new CustomEvent('daemon-status-changed', {
      detail: data,
      bubbles: true,
      composed: true
    });
    this.dispatchEvent(event);
  }
}
