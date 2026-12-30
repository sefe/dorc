import { css } from 'lit';

export const ephemeralEnvironmentWizardDialogStyles = css`
  :host {
    display: contents;
  }

  .wizard-container {
    display: flex;
    flex-direction: column;
    gap: 16px;
    width: 100%;
    min-width: 0;
    padding: 2px 4px 8px 2px;
    box-sizing: border-box;
  }

  .section-card {
    background: var(--dorc-bg-secondary, #f5f6f8);
    border: 1px solid var(--dorc-border-color, #dde2e8);
    border-radius: 8px;
    padding: 14px 16px;
    display: flex;
    flex-direction: column;
    gap: 12px;
    min-width: 0;
    box-sizing: border-box;
  }

  .section-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px 12px;
    flex-wrap: wrap;
  }

  .section-actions {
    display: inline-flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 6px;
  }

  .section-title {
    display: inline-flex;
    align-items: center;
    gap: 8px;
    font-size: 0.95rem;
    font-weight: 600;
    color: var(--dorc-text-primary, #111827);
    margin: 0;
  }

  .step-num {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 22px;
    height: 22px;
    border-radius: 50%;
    background: var(--lumo-primary-color, #1676f3);
    color: var(--lumo-primary-contrast-color, #ffffff);
    font-size: 0.75rem;
    font-weight: 700;
    flex-shrink: 0;
  }

  .inline-refresh-btn {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 24px;
    height: 24px;
    padding: 0;
    margin: 0;
    border: none;
    border-radius: 4px;
    background: transparent;
    color: var(--dorc-icon-interactive, #3f6ac4);
    cursor: pointer;
  }

  .inline-refresh-btn:hover {
    background: var(--lumo-contrast-10pct, rgba(0, 0, 0, 0.06));
  }

  .inline-refresh-btn vaadin-icon {
    width: 15px;
    height: 15px;
  }

  .form-grid-1 {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    gap: 12px;
    align-items: start;
    min-width: 0;
  }

  .form-grid-2 {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 280px), 1fr));
    gap: 12px 16px;
    align-items: start;
    min-width: 0;
  }

  .form-grid-3 {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 220px), 1fr));
    gap: 12px 16px;
    align-items: start;
    min-width: 0;
  }

  .form-grid-1 > *,
  .form-grid-2 > *,
  .form-grid-3 > * {
    width: 100%;
    min-width: 0;
  }

  .blueprint-summary {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 10px 12px;
    border-radius: 6px;
    background: var(--dorc-bg-primary, #ffffff);
    border: 1px solid var(--dorc-border-color, #dde2e8);
    font-size: 0.8rem;
  }

  .blueprint-summary-top {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: 6px 12px;
  }

  .blueprint-summary-title {
    font-weight: 600;
    color: var(--dorc-text-primary);
  }

  .blueprint-summary-desc {
    color: var(--dorc-text-secondary-strong, var(--dorc-text-secondary));
    line-height: 1.4;
  }

  .blueprint-meta-chips {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .blueprint-meta-chip {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--lumo-contrast-5pct);
    border: 1px solid var(--dorc-border-color, #dde2e8);
    color: var(--dorc-text-primary);
    font-size: 0.72rem;
    font-weight: 600;
  }

  .info-banner {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    padding: 8px 12px;
    border-radius: 6px;
    background: var(--lumo-primary-color-10pct);
    color: var(--dorc-text-primary, #1f2937);
    font-size: 0.8rem;
    line-height: 1.4;
  }

  .info-banner vaadin-icon {
    width: 16px;
    height: 16px;
    color: var(--lumo-primary-color);
    flex-shrink: 0;
    margin-top: 2px;
  }

  .warning-banner {
    display: flex;
    align-items: flex-start;
    gap: 8px;
    padding: 8px 12px;
    border-radius: 6px;
    background: var(--lumo-error-color-10pct);
    color: var(--lumo-error-text-color);
    font-size: 0.8rem;
    line-height: 1.4;
  }

  /* Blueprint Builder Panel */
  .builder-panel {
    border: 1px dashed var(--lumo-primary-color);
    border-radius: 8px;
    padding: 14px;
    background: var(--lumo-primary-color-10pct);
    display: flex;
    flex-direction: column;
    gap: 12px;
  }

  .components-picker {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(min(100%, 220px), 1fr));
    gap: 6px 10px;
    max-height: 175px;
    overflow-y: auto;
    padding: 8px 10px;
    border-radius: 6px;
    background: var(--dorc-bg-primary, #ffffff);
    border: 1px solid var(--dorc-border-color, #d1d5db);
  }

  .comp-chip {
    display: flex;
    align-items: center;
    gap: 6px;
    font-size: 0.78rem;
    min-width: 0;
  }

  .comp-type-tag {
    font-size: 0.65rem;
    padding: 1px 5px;
    border-radius: 4px;
    background: var(--lumo-contrast-10pct);
    color: var(--dorc-text-secondary);
    flex-shrink: 0;
  }

  /* Tier Cards */
  .tier-grid {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(min(100%, 285px), 1fr));
    gap: 10px;
    min-width: 0;
  }

  .tier-card {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding: 12px;
    border-radius: 8px;
    border: 2px solid var(--dorc-border-color, #e5e7eb);
    background: var(--dorc-bg-primary, #ffffff);
    cursor: pointer;
    text-align: left;
    min-width: 0;
    transition:
      border-color 0.15s ease,
      box-shadow 0.15s ease,
      background 0.15s ease;
  }

  .tier-card:hover {
    border-color: var(--lumo-primary-color-50pct);
  }

  .tier-card.selected {
    border-color: var(--lumo-primary-color);
    background: var(--lumo-primary-color-10pct);
    box-shadow: 0 2px 6px rgba(0, 0, 0, 0.08);
  }

  .tier-card-top {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: 4px 6px;
  }

  .tier-card-title {
    font-weight: 700;
    font-size: 0.88rem;
    color: var(--dorc-text-primary, #111827);
  }

  .strategy-pill {
    font-size: 0.68rem;
    font-weight: 600;
    padding: 2px 7px;
    border-radius: 999px;
    white-space: nowrap;
  }

  .strategy-shared {
    background: var(--dorc-tier-shared-bg, #e0f2fe);
    color: var(--dorc-tier-shared-text, #0369a1);
    border: 1px solid var(--dorc-tier-shared-border, #7dd3fc);
  }

  .strategy-dedicated {
    background: var(--dorc-tier-dedicated-bg, #fef3c7);
    color: var(--dorc-tier-dedicated-text, #92400e);
    border: 1px solid var(--dorc-tier-dedicated-border, #fcd34d);
  }

  .strategy-preprod {
    background: var(--dorc-tier-preprod-bg, #fce7f3);
    color: var(--dorc-tier-preprod-text, #9d174d);
    border: 1px solid var(--dorc-tier-preprod-border, #f9a8d4);
  }

  .tier-card-desc {
    margin: 0;
    font-size: 0.76rem;
    color: var(--dorc-text-secondary, #4b5563);
    line-height: 1.35;
  }

  .tier-spec-list {
    margin: 2px 0 0 0;
    padding-left: 16px;
    font-size: 0.73rem;
    color: var(--dorc-text-primary, #374151);
    line-height: 1.4;
  }

  /* TTL Pills */
  .ttl-row {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 10px;
  }

  .ttl-pills {
    display: inline-flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .ttl-pill {
    padding: 5px 12px;
    border-radius: 999px;
    border: 1px solid var(--dorc-border-color, #d1d5db);
    background: var(--dorc-bg-primary, #ffffff);
    color: var(--dorc-text-primary, #111827);
    font-size: 0.8rem;
    font-weight: 600;
    cursor: pointer;
  }

  .ttl-pill.active {
    background: var(--lumo-primary-color);
    color: var(--lumo-primary-contrast-color, #ffffff);
    border-color: var(--lumo-primary-color);
  }

  .ttl-pill:disabled {
    opacity: 0.4;
    cursor: not-allowed;
  }

  .expiry-summary {
    display: flex;
    flex-wrap: wrap;
    justify-content: space-between;
    gap: 8px;
    font-size: 0.8rem;
    padding: 8px 12px;
    border-radius: 6px;
    background: var(--dorc-bg-primary, #ffffff);
    border: 1px solid var(--dorc-border-color, #dde2e8);
    color: var(--dorc-text-primary);
  }

  /* Live Parameter Preview */
  .preview-list {
    display: flex;
    flex-direction: column;
    gap: 12px;
    min-width: 0;
  }

  .preview-comp-card {
    border: 1px solid var(--dorc-border-color, #e5e7eb);
    border-radius: 6px;
    padding: 10px 12px;
    background: var(--dorc-bg-primary, #ffffff);
    display: flex;
    flex-direction: column;
    gap: 8px;
    min-width: 0;
  }

  .preview-comp-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: 8px;
  }

  .preview-comp-title {
    font-weight: 600;
    font-size: 0.86rem;
    color: var(--dorc-text-primary);
  }

  .preview-badges {
    display: inline-flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .badge {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 8px;
    border-radius: 999px;
    font-size: 0.7rem;
    font-weight: 600;
  }

  .badge-shared {
    background: var(--dorc-tier-shared-bg, #e0f2fe);
    color: var(--dorc-tier-shared-text, #0369a1);
    border: 1px solid var(--dorc-tier-shared-border, #7dd3fc);
  }

  .badge-shared-rg {
    background: var(--dorc-tier-shared-rg-bg, #ede9fe);
    color: var(--dorc-tier-shared-rg-text, #5b21b6);
    border: 1px solid var(--dorc-tier-shared-rg-border, #c4b5fd);
  }

  .badge-dedicated {
    background: var(--dorc-tier-dedicated-bg, #fef3c7);
    color: var(--dorc-tier-dedicated-text, #92400e);
    border: 1px solid var(--dorc-tier-dedicated-border, #fcd34d);
  }

  .badge-safety {
    background: var(--dorc-safety-badge-bg, #dcfce7);
    color: var(--dorc-safety-badge-text, #166534);
    border: 1px solid var(--dorc-safety-badge-border, #86efac);
  }

  .json-viewer-box {
    background: #2a2f3a;
    border: 1px solid var(--dorc-border-color, #e5e7eb);
    border-radius: 6px;
    padding: 8px 10px;
    max-height: 240px;
    overflow: auto;
    min-width: 0;
  }

  .kv-row {
    display: flex;
    align-items: flex-end;
    gap: 8px 12px;
    flex-wrap: wrap;
    min-width: 0;
  }

  .kv-row > vaadin-text-field,
  .kv-row > vaadin-password-field {
    flex: 1 1 200px;
    min-width: 0;
  }

  .kv-row > vaadin-button {
    margin-bottom: 4px;
  }

  .override-chips {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .override-chip {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 2px 8px;
    border-radius: 999px;
    background: var(--lumo-contrast-10pct);
    font-size: 0.75rem;
  }

  .override-chip button {
    border: none;
    background: transparent;
    cursor: pointer;
    color: var(--lumo-error-text-color);
    font-weight: 700;
    padding: 0 2px;
  }

  .wizard-footer {
    display: flex;
    align-items: center;
    justify-content: space-between;
    width: 100%;
    gap: 12px;
    flex-wrap: wrap;
  }

  .wizard-footer-right {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  vaadin-text-field[data-sensitive='true']::part(value) {
    -webkit-text-security: disc;
  }
`;
