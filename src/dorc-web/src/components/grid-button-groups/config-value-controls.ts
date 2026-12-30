import { confirmPrompt } from '../confirm-prompt';
import '@vaadin/button';
import { Button } from '@vaadin/button';
import '@vaadin/icon';
import '@vaadin/password-field';
import { TextField } from '@vaadin/text-field';
import { css, LitElement } from 'lit';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { ConfigValueApiModel, RefDataConfigApi } from '../../apis/dorc-api';
import '../../icons/dorc-icons.js';
import '@vaadin/text-field';
import '@vaadin/tooltip';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import { defaultVariableResolutionClientCache } from '../../variable-resolution/variable-resolution-client-cache';

@customElement('config-value-controls')
export class ConfigValueControls extends LitElement {
  @property({ type: Object })
  value!: ConfigValueApiModel;

  @property({ type: Boolean }) editHidden = false;

  @property({ type: Boolean }) saveHidden = true;

  @property({ type: Boolean }) cancelHidden = true;

  @property({ type: String }) additionalInformation = '';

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
      vaadin-button:disabled,
      vaadin-button[disabled] {
        background-color: var(--dorc-border-color);
      }
    `;
  }

  render() {
    return html`
      ${
        this.value?.Secure
          ? html`<vaadin-password-field
              id="${`propValue${this.value?.Id}`}"
              value="Ex@mplePassw0rd"
              reveal-button-hidden
              readonly
              focus-target
              @value-changed="${(e: CustomEvent) => {
                const textField = e.detail as TextField;
                if (this.value) this.value.Value = textField.value;
              }}"
              style="width: 720px"
            ></vaadin-password-field>`
          : html` <vaadin-text-field
              id="${`propValue${this.value?.Id}`}"
              readonly
              focus-target
              .value="${this.value?.Value ?? ''}"
              @value-changed="${(e: CustomEvent) => {
                const textField = e.detail as TextField;
                if (this.value) this.value.Value = textField.value;
              }}"
              style="width: 720px"
            ></vaadin-text-field>`
      }

      <vaadin-button
        id="edit"
        aria-label="Edit"
        theme="icon"
        @click="${this._editClick}"
        ?hidden="${this.editHidden}"
      >
        <vaadin-tooltip slot="tooltip" text="Edit"></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:edit"
          style="color: var(--dorc-link-color)"
        ></vaadin-icon>
      </vaadin-button>
      <vaadin-button
        aria-label="Save"
        theme="primary"
        focus-target
        ?hidden="${this.saveHidden}"
        @click="${this._saveClick}"
        >Save</vaadin-button
      >
      <vaadin-button
        aria-label="Cancel"
        ?hidden="${this.cancelHidden}"
        @click="${this._cancelClick}"
        >Cancel</vaadin-button
      >
      <vaadin-button
        aria-label="Delete Value"
        theme="icon"
        @click="${this.removeConfigValue}"
      >
        <vaadin-tooltip slot="tooltip" text="Delete Value"></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:trash"
          style="color: var(--dorc-error-color)"
        ></vaadin-icon>
      </vaadin-button>
      ${
        this.additionalInformation !== ''
          ? html`<div style="display: inline-block">
              ${this.additionalInformation}
            </div>`
          : html``
      }
    `;
  }

  async removeConfigValue() {
    // Snapshot before awaiting: this control sits in a recycled grid cell, so
    // `this.value` can belong to a different row by the time the user answers.
    const configValue = this.value;
    const answer = await confirmPrompt(
      `Confirm removing value: ${configValue?.Key}?\nfor variable: ${
        configValue?.Value
      }`
    );
    if (answer && configValue?.Id) {
      const api = new RefDataConfigApi(dorcApiConfiguration);
      api
        .refDataConfigDelete({
          id: configValue.Id
        })
        .subscribe({
          next: (value: boolean) => {
            defaultVariableResolutionClientCache.clear();
            this.fireVariableValueDeletedEvent(value);
          },
          error: (err: any) => this.fireVariableValueDeletedEvent(err),
          complete: () => console.log('done deleting variable value')
        });
    }
  }

  private fireVariableValueDeletedEvent(data: any) {
    const event = new CustomEvent('config-value-deleted', {
      detail: {
        data
      },
      bubbles: true,
      composed: true
    });
    this.dispatchEvent(event);
  }

  _editClick() {
    const textField = this.shadowRoot?.querySelector(
      `#propValue${this.value?.Id}`
    ) as unknown as TextField;
    if (this.value.Secure) {
      textField.value = '';
    }
    textField.readonly = false;
    textField.focus();
    this.updateButtonsVisibility(true);
  }

  updateButtonsVisibility(editing: boolean) {
    this.editHidden = editing;
    this.saveHidden = !editing;
    this.cancelHidden = !editing;
  }

  _cancelClick() {
    this.updateButtonsVisibility(false);
    const edit = this.shadowRoot?.getElementById('edit') as Button;
    edit.focus();

    const textField = this.shadowRoot?.querySelector(
      `#propValue${this.value?.Id}`
    ) as unknown as TextField;
    if (textField) textField.readonly = true;
  }

  _saveClick() {
    const api = new RefDataConfigApi(dorcApiConfiguration);
    api
      .refDataConfigPut({
        id: this.value.Id,
        configValueApiModel: this.value
      })
      .subscribe(() => {
        defaultVariableResolutionClientCache.clear();
        this._cancelClick();

        const textField = this.shadowRoot?.querySelector(
          `#propValue${this.value?.Id}`
        ) as unknown as TextField;
        if (textField) textField.readonly = true;
      });
  }
}
