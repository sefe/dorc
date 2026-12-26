import { css } from 'lit';

export const ephemeralBlueprintEditorDialogStyles = css`
  :host {
    display: contents;
  }

  .editor-container {
    display: flex;
    flex-direction: column;
    gap: 16px;
    width: min(1080px, 92vw);
    max-width: 100%;
    padding: 4px;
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
    box-sizing: border-box;
  }

  .section-header {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px 12px;
    flex-wrap: wrap;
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

  .step-badge {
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
  }

  .form-grid-3 {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 240px), 1fr));
    gap: 12px 16px;
    align-items: start;
  }

  .form-grid-2 {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 320px), 1fr));
    gap: 12px 16px;
    align-items: start;
  }

  .components-box {
    display: flex;
    flex-direction: column;
    gap: 6px;
    background: var(--dorc-bg-primary, #ffffff);
    border: 1px solid var(--dorc-border-color, #d1d5db);
    border-radius: 6px;
    padding: 10px 12px;
    max-height: 210px;
    overflow-y: auto;
  }

  .comp-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
    font-size: 0.8rem;
    padding: 3px 4px;
    border-radius: 4px;
  }

  .comp-row:hover {
    background: var(--lumo-contrast-5pct);
  }

  .comp-row-left {
    display: flex;
    align-items: center;
    gap: 6px;
    min-width: 0;
  }

  .comp-row-right {
    display: flex;
    align-items: center;
    gap: 4px;
    flex-shrink: 0;
  }

  .badge-order {
    background: var(--lumo-primary-color, #1676f3);
    color: var(--lumo-primary-contrast-color, #ffffff);
    font-variant-numeric: tabular-nums;
  }

  .order-btn {
    min-width: 24px;
    height: 24px;
    padding: 0;
  }

  .badge {
    display: inline-flex;
    align-items: center;
    gap: 4px;
    padding: 2px 7px;
    border-radius: 999px;
    font-size: 0.68rem;
    font-weight: 600;
    white-space: nowrap;
  }

  .badge-catalog {
    background: var(--dorc-tier-shared-bg, #e0f2fe);
    color: var(--dorc-tier-shared-text, #0369a1);
    border: 1px solid var(--dorc-tier-shared-border, #7dd3fc);
  }

  .badge-ps {
    background: var(--lumo-contrast-10pct);
    color: var(--dorc-text-secondary);
  }

  .badge-warn {
    background: var(--dorc-tier-dedicated-bg, #fef3c7);
    color: var(--dorc-tier-dedicated-text, #92400e);
    border: 1px solid var(--dorc-tier-dedicated-border, #fcd34d);
  }

  .badge-lock {
    background: var(--dorc-safety-badge-bg, #dcfce7);
    color: var(--dorc-safety-badge-text, #166534);
    border: 1px solid var(--dorc-safety-badge-border, #86efac);
  }

  .badge-sensitive {
    background: var(--dorc-tier-preprod-bg, #fce7f3);
    color: var(--dorc-tier-preprod-text, #9d174d);
    border: 1px solid var(--dorc-tier-preprod-border, #f9a8d4);
  }

  .tier-tabs,
  .comp-tabs {
    display: flex;
    flex-wrap: wrap;
    gap: 6px;
  }

  .tab-pill {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    padding: 5px 11px;
    border-radius: 999px;
    border: 1px solid var(--dorc-border-color, #d1d5db);
    background: var(--dorc-bg-primary, #ffffff);
    color: var(--dorc-text-primary, #111827);
    font-size: 0.78rem;
    font-weight: 600;
    cursor: pointer;
  }

  .tab-pill.active {
    background: var(--lumo-primary-color);
    color: var(--lumo-primary-contrast-color, #ffffff);
    border-color: var(--lumo-primary-color);
  }

  .tab-count {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    min-width: 16px;
    height: 16px;
    padding: 0 4px;
    border-radius: 999px;
    font-size: 0.68rem;
    background: rgba(0, 0, 0, 0.12);
  }

  .tab-pill.active .tab-count {
    background: rgba(255, 255, 255, 0.25);
  }

  .matrix-table-wrap {
    background: var(--dorc-bg-primary, #ffffff);
    border: 1px solid var(--dorc-border-color, #dde2e8);
    border-radius: 6px;
    overflow-x: auto;
  }

  table.matrix-table {
    width: 100%;
    border-collapse: collapse;
    font-size: 0.8rem;
  }

  table.matrix-table th,
  table.matrix-table td {
    padding: 8px 10px;
    border-bottom: 1px solid var(--dorc-border-color, #e5e7eb);
    text-align: left;
    vertical-align: middle;
  }

  table.matrix-table th {
    background: var(--lumo-contrast-5pct);
    font-weight: 600;
    font-size: 0.75rem;
    color: var(--dorc-text-secondary);
  }

  tr.overridden-row {
    background: rgba(22, 118, 243, 0.05);
  }

  .param-name {
    font-family: monospace;
    font-weight: 600;
    color: var(--dorc-text-primary);
  }

  .param-desc {
    font-size: 0.72rem;
    color: var(--dorc-text-secondary);
    margin-top: 2px;
  }

  .default-val-code {
    font-family: monospace;
    font-size: 0.75rem;
    padding: 2px 6px;
    border-radius: 4px;
    background: var(--lumo-contrast-5pct);
    color: var(--dorc-text-primary);
  }

  .json-viewer-box {
    background: #2a2f3a;
    border-radius: 6px;
    padding: 10px 12px;
    max-height: 240px;
    overflow: auto;
  }

  .editor-footer {
    display: flex;
    align-items: center;
    justify-content: space-between;
    width: 100%;
    gap: 12px;
    flex-wrap: wrap;
  }

  .editor-footer-right {
    display: flex;
    align-items: center;
    gap: 8px;
  }

  .overrides-parse-error-banner {
    padding: 10px 14px;
    border-radius: 6px;
    border: 1px solid var(--lumo-error-color);
    background: var(--lumo-error-color-10pct);
    color: var(--lumo-error-text-color);
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: 12px;
  }
`;
