import { Notification } from '@vaadin/notification';
import { css, LitElement, nothing } from 'lit';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import type { ScopeOptionDescriptorApiModel } from '../apis/dorc-api';

@customElement('tag-token-hints')
export class TagTokenHints extends LitElement {
  @property({ type: Array }) descriptors: ScopeOptionDescriptorApiModel[] = [];

  @property({ type: String }) heading = 'Available tag tokens';

  static get styles() {
    return css`
      :host {
        display: block;
      }
      .hints-container {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 6px;
        padding: 4px 0;
        font-size: var(--lumo-font-size-xs, 12px);
      }
      .hints-heading {
        font-weight: 600;
        color: var(--dorc-text-secondary, #555);
      }
      .token-chip {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        padding: 2px 8px;
        border-radius: 999px;
        border: 1px solid var(--dorc-border-color, rgba(0, 0, 0, 0.2));
        background: var(--lumo-contrast-5pct, rgba(0, 0, 0, 0.04));
        color: var(--dorc-text-primary, inherit);
        font-family: var(--lumo-font-family-monospace, monospace);
        font-size: var(--lumo-font-size-xxs, 11px);
        cursor: pointer;
      }
      .token-chip.collision {
        border-color: var(--dorc-error-color, #c62828);
        background: var(--lumo-error-color-10pct, rgba(198, 40, 40, 0.1));
        color: var(--dorc-error-color, #c62828);
      }
      .collision-icon {
        font-weight: 700;
      }
    `;
  }

  private async copyToken(tokenName: string) {
    const token = `$${tokenName}$`;
    try {
      if (navigator?.clipboard?.writeText) {
        await navigator.clipboard.writeText(token);
        Notification.show(`Copied ${token} to clipboard`, {
          theme: 'contrast',
          position: 'bottom-start',
          duration: 2000
        });
      } else {
        throw new Error('Clipboard API unavailable');
      }
    } catch {
      Notification.show(`Unable to copy ${token} to clipboard`, {
        theme: 'error',
        position: 'bottom-start',
        duration: 3000
      });
    }
  }

  render() {
    if (!this.descriptors || this.descriptors.length === 0) {
      return nothing;
    }

    return html`
      <div class="hints-container" role="region" aria-label="${this.heading}">
        <span class="hints-heading">${this.heading}:</span>
        ${this.descriptors.map(desc => {
          const tokenName = (desc.TokenName ?? desc.ValueOption ?? '').replace(
            /^\$+|\$+$/g,
            ''
          );
          if (!tokenName) return nothing;
          const isCollision = Boolean(desc.HasCollision);
          const tooltip = isCollision
            ? (desc.CollisionDiagnostic ?? `Tag collision for $${tokenName}$`)
            : (desc.Description ?? `Click to copy $${tokenName}$`);
          return html`
            <button
              type="button"
              class="token-chip ${isCollision ? 'collision' : ''}"
              title="${tooltip}"
              aria-label="${isCollision
                ? `Collision warning for $${tokenName}$: ${tooltip}`
                : `Copy token $${tokenName}$`}"
              @click="${() => this.copyToken(tokenName)}"
            >
              ${isCollision
                ? html`<span class="collision-icon" aria-hidden="true">⚠</span>`
                : nothing}
              <span>$${tokenName}$</span>
            </button>
          `;
        })}
      </div>
    `;
  }
}
