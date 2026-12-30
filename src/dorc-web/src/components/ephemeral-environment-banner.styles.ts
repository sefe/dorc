import { css } from 'lit';

export const ephemeralEnvironmentBannerStyles = css`
  :host {
    display: inline-block;
    box-sizing: border-box;
  }

  :host([full-width]) {
    display: block;
    width: 100%;
  }

  .banner {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: var(--dorc-space-sm, 8px) var(--dorc-space-md, 12px);
    padding: 6px 12px;
    border-radius: var(--dorc-radius-md, 6px);
    background: var(--lumo-primary-color-10pct);
    border: 1px solid var(--dorc-border-color, rgba(0, 0, 0, 0.12));
    font-size: var(--dorc-font-size-sm, 0.8125rem);
  }

  .banner.banner-warning {
    background: var(--lumo-warning-color-10pct);
    border-color: var(--lumo-warning-color-50pct);
  }

  .banner.banner-danger {
    background: var(--lumo-error-color-10pct);
    border-color: var(--lumo-error-color-50pct);
  }

  .banner.banner-muted {
    background: var(--lumo-contrast-5pct);
    border-color: var(--dorc-border-color, rgba(0, 0, 0, 0.12));
  }

  .badges-group {
    display: inline-flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 6px;
  }

  .compact-strip {
    display: inline-flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 4px 6px;
    vertical-align: middle;
    max-width: 100%;
  }

  .pill {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 8px;
    border-radius: 999px;
    font-size: 0.72rem;
    font-weight: 600;
    line-height: 1.35;
    letter-spacing: 0.02em;
    white-space: nowrap;
  }

  .compact-strip .pill {
    padding: 1px 6px;
    font-size: 0.68rem;
  }

  .pill vaadin-icon {
    width: 12px;
    height: 12px;
  }

  .pill-ephemeral {
    background: var(--dorc-ephemeral-pill-bg, #ede9fe);
    color: var(--dorc-ephemeral-pill-text, #5b21b6);
    border: 1px solid var(--dorc-ephemeral-pill-border, #c4b5fd);
  }

  .pill-tier {
    background: var(--lumo-contrast-10pct);
    color: var(--dorc-text-primary, #1f2937);
    border: 1px solid var(--dorc-border-color, rgba(0, 0, 0, 0.12));
    text-transform: uppercase;
  }

  .pill-tier.tier-shared {
    background: var(--dorc-tier-shared-bg, #e0f2fe);
    color: var(--dorc-tier-shared-text, #0369a1);
    border-color: var(--dorc-tier-shared-border, #7dd3fc);
  }

  .pill-tier.tier-dedicated {
    background: var(--dorc-tier-dedicated-bg, #fef3c7);
    color: var(--dorc-tier-dedicated-text, #92400e);
    border-color: var(--dorc-tier-dedicated-border, #fcd34d);
  }

  .pill-tier.tier-preprod {
    background: var(--dorc-tier-preprod-bg, #fce7f3);
    color: var(--dorc-tier-preprod-text, #9d174d);
    border-color: var(--dorc-tier-preprod-border, #f9a8d4);
  }

  .pill-state-provisioning,
  .pill-state-testing {
    background: var(--lumo-primary-color-10pct);
    color: var(--lumo-primary-text-color);
    border: 1px solid var(--lumo-primary-color-50pct);
  }

  .pill-state-ready {
    background: var(--lumo-success-color-10pct);
    color: var(--lumo-success-text-color);
    border: 1px solid var(--lumo-success-color-50pct);
  }

  .pill-state-tearingdown {
    background: var(--lumo-warning-color-10pct);
    color: var(--lumo-warning-text-color);
    border: 1px solid var(--lumo-warning-color-50pct);
  }

  .pill-state-torndown {
    background: var(--lumo-contrast-10pct);
    color: var(--dorc-text-secondary, #6b7280);
    border: 1px solid var(--dorc-border-color, rgba(0, 0, 0, 0.15));
  }

  .pill-state-teardownfailed,
  .pill-state-provisionfailed,
  .pill-state-validationfailed {
    background: var(--lumo-error-color-10pct);
    color: var(--lumo-error-text-color);
    border: 1px solid var(--lumo-error-color-50pct);
  }

  .pill-countdown {
    font-variant-numeric: tabular-nums;
    background: var(--dorc-bg-secondary, #ffffff);
    color: var(--dorc-text-primary, #1f2937);
    border: 1px solid var(--dorc-border-color, rgba(0, 0, 0, 0.15));
  }

  .pill-countdown.countdown-warning {
    background: var(--dorc-warning-bg, #fef3c7);
    color: var(--dorc-warning-text, #b45309);
    border-color: var(--dorc-warning-border, #f59e0b);
  }

  .pill-countdown.countdown-danger {
    background: var(--dorc-failure-bg, #fee2e2);
    color: var(--dorc-error-color, #b91c1c);
    border-color: var(--dorc-error-color, #ef4444);
  }

  .actions-group {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    flex-wrap: wrap;
  }

  .actions-group vaadin-button {
    margin: 0;
  }

  .dialog-content {
    display: flex;
    flex-direction: column;
    gap: 12px;
    width: 100%;
    max-width: 480px;
    min-width: 0;
    box-sizing: border-box;
  }

  .dialog-content vaadin-number-field,
  .dialog-content vaadin-text-field {
    width: 100%;
    min-width: 0;
  }

  .dialog-desc {
    margin: 0;
    font-size: 0.85rem;
    color: var(--dorc-text-secondary, #4b5563);
    line-height: 1.45;
  }

  .preset-buttons {
    display: flex;
    flex-wrap: wrap;
    gap: 8px;
  }

  .preset-btn {
    cursor: pointer;
  }

  .warning-callout {
    padding: 10px 12px;
    border-radius: 6px;
    background: var(--lumo-error-color-10pct);
    border-left: 4px solid var(--lumo-error-color);
    color: var(--dorc-text-primary);
    font-size: 0.82rem;
    line-height: 1.45;
  }

  .dialog-footer {
    display: flex;
    justify-content: flex-end;
    gap: 8px;
    width: 100%;
  }
`;
