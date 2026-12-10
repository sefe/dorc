import { confirmPrompt } from '../confirm-prompt';
import { css, LitElement } from 'lit';
import '@vaadin/button';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { RequestProperty } from '../../apis/dorc-api/index.js';
import '@vaadin/icon';
import '../../icons/dorc-icons.js';
import '@vaadin/tooltip';

@customElement('variable-override-controls')
export class VariableOverrideControls extends LitElement {
  @property({ type: Object }) variableOverride: RequestProperty | undefined;

  static get styles() {
    return css`
      vaadin-button {
        padding: 0px;
        margin: 0px;
      }
    `;
  }

  render() {
    return html`
      <vaadin-button
        aria-label="Remove Variable Override"
        theme="icon"
        @click="${this.detailedResults}"
      >
        <vaadin-tooltip
          slot="tooltip"
          text="Remove Variable Override"
        ></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:clear-value"
          style="color: var(--dorc-error-color)"
        ></vaadin-icon>
      </vaadin-button>
    `;
  }

  async detailedResults() {
    // Snapshot before awaiting, and report the row in the detail: this control
    // sits in a recycled grid cell, and the listener the parent bound into that
    // cell is rebound on every re-render, so neither `this.variableOverride`
    // nor the parent's closure can be trusted once the await returns.
    const variableOverride = this.variableOverride;
    const answer = await confirmPrompt('Remove Variable Override?');
    if (answer) {
      const event = new CustomEvent('variable-override-removed', {
        detail: {
          variableOverride,
          message: 'Variable Override Removed!'
        }
      });
      this.dispatchEvent(event);
    }
  }
}
