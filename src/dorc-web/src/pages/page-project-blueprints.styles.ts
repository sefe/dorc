import { css } from 'lit';

export const pageProjectBlueprintsStyles = css`
  :host {
    display: flex;
    flex-direction: column;
    width: 100%;
    height: 100%;
    overflow: hidden;
    font-family: var(--lumo-font-family);
  }

  .workspace-toolbar {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: 8px 12px;
    padding: 10px var(--lumo-space-m);
    border-bottom: 1px solid var(--dorc-border-color);
    background: var(--dorc-bg-primary);
    flex-shrink: 0;
  }

  .toolbar-left {
    display: flex;
    align-items: center;
    gap: 12px;
    flex-wrap: wrap;
  }

  .toolbar-title {
    margin: 0;
    font-size: 1rem;
    font-weight: 700;
    color: var(--dorc-text-primary);
  }

  .stat-pill {
    display: inline-flex;
    align-items: center;
    gap: 5px;
    padding: 2px 9px;
    border-radius: 999px;
    font-size: 0.74rem;
    font-weight: 600;
    background: var(--dorc-bg-secondary);
    color: var(--dorc-text-secondary);
    border: 1px solid var(--dorc-border-color);
  }

  .stat-pill.healthy {
    background: rgba(21, 128, 61, 0.1);
    color: var(--dorc-Badge-green-text, #15803d);
    border-color: rgba(21, 128, 61, 0.25);
  }

  .stat-pill.drift {
    background: rgba(180, 83, 9, 0.12);
    color: var(--dorc-warning-text, #b45309);
    border-color: rgba(180, 83, 9, 0.3);
  }

  .toolbar-actions {
    display: inline-flex;
    align-items: center;
    flex-wrap: wrap;
    gap: 8px;
  }

  .content-area {
    flex: 1;
    overflow-y: auto;
    padding: var(--lumo-space-m);
    display: flex;
    flex-direction: column;
    gap: 14px;
  }

  .blueprints-grid {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(380px, 1fr));
    gap: 14px;
    align-items: stretch;
  }

  .blueprint-card {
    display: flex;
    flex-direction: column;
    justify-content: space-between;
    gap: 12px;
    padding: 14px 16px;
    border-radius: 8px;
    border: 1px solid var(--dorc-border-color);
    background: var(--dorc-bg-secondary);
    box-shadow: 0 1px 3px rgba(0, 0, 0, 0.06);
    transition: border-color 0.15s ease;
  }

  .blueprint-card:hover {
    border-color: var(--dorc-link-color);
  }

  .blueprint-card.has-drift {
    border-left: 4px solid var(--dorc-warning-border, #d97706);
  }

  .card-top {
    display: flex;
    flex-direction: column;
    gap: 8px;
  }

  .card-header-row {
    display: flex;
    align-items: flex-start;
    justify-content: space-between;
    gap: 8px;
  }

  .card-title {
    font-size: 0.96rem;
    font-weight: 700;
    color: var(--dorc-text-primary);
    margin: 0;
    word-break: break-word;
  }

  .badges-row {
    display: flex;
    align-items: center;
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

  .badge-tier {
    background: rgba(9, 105, 218, 0.12);
    color: var(--dorc-link-color);
  }

  .badge-healthy {
    background: rgba(21, 128, 61, 0.12);
    color: var(--dorc-Badge-green-text, #15803d);
  }

  .badge-drift {
    background: rgba(180, 83, 9, 0.14);
    color: var(--dorc-warning-text, #b45309);
  }

  .badge-meta {
    background: var(--lumo-contrast-5pct);
    color: var(--dorc-text-secondary);
  }

  .card-desc {
    font-size: 0.8rem;
    color: var(--dorc-text-secondary);
    margin: 0;
    line-height: 1.4;
  }

  .drift-warnings-box {
    padding: 8px 10px;
    border-radius: 6px;
    background: rgba(245, 158, 11, 0.1);
    border: 1px solid rgba(245, 158, 11, 0.35);
    font-size: 0.75rem;
    color: var(--dorc-text-primary);
    display: flex;
    flex-direction: column;
    gap: 4px;
  }

  .drift-warning-item {
    display: flex;
    align-items: center;
    gap: 6px;
  }

  .components-summary {
    display: flex;
    flex-direction: column;
    gap: 6px;
    padding-top: 4px;
    border-top: 1px dashed var(--dorc-border-color);
  }

  .comp-group-label {
    font-size: 0.7rem;
    font-weight: 700;
    text-transform: uppercase;
    letter-spacing: 0.04em;
    color: var(--dorc-text-secondary);
  }

  .comp-pills {
    display: flex;
    flex-wrap: wrap;
    gap: 4px;
  }

  .comp-pill {
    font-size: 0.72rem;
    font-family: var(--lumo-font-family-monospace, monospace);
    padding: 2px 7px;
    border-radius: 4px;
    background: var(--dorc-bg-primary);
    border: 1px solid var(--dorc-border-color);
    color: var(--dorc-text-primary);
  }

  .card-footer {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: 8px;
    padding-top: 8px;
    border-top: 1px solid var(--dorc-border-color);
  }

  .card-actions-left,
  .card-actions-right {
    display: inline-flex;
    align-items: center;
    gap: 6px;
    flex-wrap: wrap;
  }

  .empty-state {
    padding: 36px 24px;
    text-align: center;
    border: 1px dashed var(--dorc-border-color);
    border-radius: 8px;
    background: var(--dorc-bg-secondary);
    display: flex;
    flex-direction: column;
    align-items: center;
    gap: 10px;
  }

  .empty-state h3 {
    margin: 0;
    font-size: 1rem;
    color: var(--dorc-text-primary);
  }

  .empty-state p {
    margin: 0;
    max-width: 560px;
    font-size: 0.84rem;
    color: var(--dorc-text-secondary);
  }

  .modal-form {
    display: flex;
    flex-direction: column;
    gap: 12px;
    width: 560px;
    max-width: 92vw;
    padding: 4px;
  }
`;
