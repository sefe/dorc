import '@vaadin/button';
import '@vaadin/icon';
import { css, LitElement, nothing } from 'lit';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import '../icons/dorc-icons.js';

@customElement('dismissible-item')
export class DismissibleItem extends LitElement {
  @property({ type: String }) public message = '';

  @property({ type: String, reflect: true }) public variant:
    'info' | 'warning' = 'info';

  @property({ type: String }) public heading = '';

  static get styles() {
    return css`
      :host {
        display: block;
        box-sizing: border-box;
        width: 100%;
        padding: 6px 12px;
      }

      .banner {
        display: flex;
        align-items: center;
        gap: 10px;
        padding: 8px 12px;
        border-radius: var(--lumo-border-radius-m, 6px);
        border: 1px solid var(--dorc-border-color, rgba(59, 130, 246, 0.28));
        border-left: 4px solid var(--dorc-link-color, #2563eb);
        background: var(--lumo-primary-color-10pct, rgba(59, 130, 246, 0.08));
        color: var(--dorc-text-primary, inherit);
        font-size: var(--lumo-font-size-xs, 0.8125rem);
        line-height: 1.45;
      }

      :host([variant='warning']) .banner {
        border-color: rgba(245, 158, 11, 0.35);
        border-left-color: #d97706;
        background: rgba(245, 158, 11, 0.1);
      }

      .banner__badge {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        padding: 2px 8px;
        border-radius: 999px;
        font-size: 0.7rem;
        font-weight: 700;
        letter-spacing: 0.02em;
        text-transform: uppercase;
        white-space: nowrap;
        flex-shrink: 0;
        background: rgba(59, 130, 246, 0.16);
        color: var(--dorc-link-color, #1d4ed8);
      }

      :host([variant='warning']) .banner__badge {
        background: rgba(245, 158, 11, 0.2);
        color: #b45309;
      }

      .banner__badge vaadin-icon {
        width: 13px;
        height: 13px;
      }

      .banner__text {
        flex: 1;
        min-width: 0;
      }

      .banner__close {
        margin-left: auto;
        flex-shrink: 0;
      }
    `;
  }

  render() {
    const isWarning = this.variant === 'warning';
    const badgeLabel =
      this.heading || (isWarning ? 'Secure Environment' : 'Standard Scope');
    const badgeIcon = isWarning ? 'dorc:secret' : 'dorc:info';
    return html`
      <div class="banner" role="status">
        <span class="banner__badge"
          ><vaadin-icon icon="${badgeIcon}" aria-hidden="true"></vaadin-icon
          ><span>${badgeLabel}</span></span
        >
        <div class="banner__text">${this.message}</div>
        ${
          this.message
            ? html`<vaadin-button
                class="banner__close"
                theme="small tertiary-inline"
                aria-label="Close"
                title="Dismiss notice"
                @click="${() => (this.style.display = 'none')}"
              >
                <vaadin-icon icon="dorc:close"></vaadin-icon>
              </vaadin-button>`
            : nothing
        }
      </div>
    `;
  }
}
