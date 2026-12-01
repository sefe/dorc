import { css } from 'lit';

export const addHegsTreeNodeStyles = css`
  :host(.selected) > .node-container > .node-row {
    background-color: var(--dorc-chip-bg);
    color: var(--dorc-chip-text);
  }
  :host(.selected) > .node-container > .node-row > #actions {
    display: inline-block;
  }
  .node-container {
    white-space: nowrap;
    display: block;
  }
  .node-row {
    padding-left: 4px;
    padding-right: 4px;
  }
  .node-preicon {
    padding-left: 18px;
  }
  .node-preicon.collapsed,
  .node-preicon.expanded {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    width: 18px;
    padding-left: 0px;
    vertical-align: middle;
  }
  .node-preicon vaadin-icon {
    width: 12px;
    height: 12px;
    color: currentColor;
    pointer-events: none;
  }
  .node-preicon,
  .node-name {
    cursor: pointer;
  }
  .node-icon {
    cursor: pointer;
    width: 24px;
    height: 24px;
  }
  #actions {
    position: relative;
    float: right;
    padding: 0;
  }
  #actions vaadin-button.actions-trigger {
    --lumo-button-size: 20px;
    --lumo-icon-size-m: 16px;
    padding: 0;
    margin: 0;
  }
  .actions-menu {
    position: absolute;
    right: 0;
    top: 100%;
    z-index: 10;
    min-width: 120px;
    padding: 4px 0;
    background: var(--dorc-dialog-bg);
    border: 1px solid var(--dorc-border-color);
    border-radius: var(--lumo-border-radius-m);
    box-shadow: var(--lumo-box-shadow-s);
  }
  .action-item {
    display: block;
    width: 100%;
    padding: 6px 12px;
    border: none;
    background: transparent;
    color: var(--dorc-text-primary);
    font-family: var(--lumo-font-family);
    font-size: var(--lumo-font-size-s);
    text-align: left;
    cursor: pointer;
  }
  .action-item:hover,
  .action-item:focus-visible {
    background: var(--dorc-bg-secondary);
  }
  vaadin-icon {
    color: var(--dorc-text-secondary);
  }
  span {
    color: var(--dorc-text-secondary);
    font-family: var(--lumo-font-family);
    font-size: var(--lumo-font-size-m);
  }
  label {
    color: var(--dorc-text-secondary);
    font-family: var(--lumo-font-family);
    font-size: var(--lumo-font-size-m);
    cursor: pointer;
  }
  input[type='checkbox']:hover:not(:disabled) {
    box-shadow: 0px 0px 10px var(--dorc-text-secondary);
  }
  .node-row.disabled {
    opacity: 0.6;
    cursor: not-allowed;
  }
  input[type='checkbox']:disabled {
    cursor: not-allowed;
  }
  input[type='checkbox']:disabled + label,
  label.disabled-label {
    cursor: not-allowed;
  }
  label.disabled-label .component-name {
    text-decoration: line-through;
    color: var(--dorc-text-secondary);
  }
  .badge {
    display: inline-block;
    margin-left: 6px;
    padding: 1px 6px;
    border-radius: 999px;
    font-size: 11px;
    font-weight: 600;
    line-height: 1.4;
    vertical-align: middle;
  }
  .badge-off {
    background: var(--dorc-bg-secondary, rgba(128, 128, 128, 0.2));
    border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.35));
    color: var(--dorc-text-secondary-strong, var(--dorc-text-secondary));
  }
  ul {
    margin: 0;
    padding-left: 20px;
  }
  li {
    list-style-type: none;
  }
  .node-container.selectable-container {
    white-space: normal;
  }
  .node-row.selectable-row {
    display: flex;
    align-items: flex-start;
    gap: 2px;
    padding: 1px 2px;
  }
  .node-row.selectable-row .node-preicon {
    flex-shrink: 0;
    width: 18px;
    height: 24px;
    padding-left: 0;
    display: inline-flex;
    align-items: center;
    justify-content: center;
    margin-top: 2px;
    border-radius: var(--lumo-border-radius-s);
    color: var(--dorc-text-secondary-strong, var(--dorc-text-secondary));
  }
  .node-row.selectable-row .node-preicon.collapsed:hover,
  .node-row.selectable-row .node-preicon.expanded:hover {
    background: var(--dorc-bg-secondary);
    color: var(--dorc-text-primary);
  }
  .node-select-btn {
    font: inherit;
    color: var(--dorc-text-primary);
    background: transparent;
    border: 0;
    border-radius: var(--lumo-border-radius-s);
    padding: 4px 8px;
    flex: 1;
    min-width: 0;
    text-align: start;
    overflow-wrap: anywhere;
    cursor: pointer;
    display: flex;
    flex-direction: column;
    gap: 1px;
    transition: background-color 0.12s ease;
  }
  .node-select-btn:hover {
    background: var(--dorc-bg-secondary);
  }
  .node-select-btn[aria-pressed='true'] {
    background: var(--dorc-chip-bg);
    color: var(--dorc-chip-text);
    box-shadow: inset 2px 0 0 var(--dorc-icon-interactive);
    font-weight: 600;
  }
  .node-select-btn:focus-visible {
    outline: 2px solid var(--dorc-icon-interactive);
    outline-offset: -2px;
  }
  .node-title-row {
    display: flex;
    align-items: center;
    gap: 6px;
    color: inherit;
    font-size: var(--lumo-font-size-xs);
    font-weight: inherit;
    line-height: 1.35;
  }
  .node-kind-icon {
    width: 13px;
    height: 13px;
    flex-shrink: 0;
    color: var(--dorc-text-secondary-strong, var(--dorc-text-secondary));
    opacity: 0.78;
  }
  .node-select-btn[aria-pressed='true'] .node-kind-icon {
    color: inherit;
    opacity: 1;
  }
  .node-title {
    color: inherit;
    font-size: inherit;
    flex: 1;
    min-width: 0;
  }
  .node-badge {
    display: inline-flex;
    align-items: center;
    justify-content: center;
    min-width: 18px;
    height: 16px;
    padding: 0 5px;
    border-radius: 999px;
    font-size: 10px;
    font-weight: 600;
    background: var(--dorc-bg-secondary);
    color: var(--dorc-text-secondary-strong, var(--dorc-text-secondary));
    flex-shrink: 0;
  }
  .node-subtitle {
    display: block;
    font-size: var(--lumo-font-size-xs);
    color: var(--dorc-text-secondary-strong, var(--dorc-text-secondary));
  }
  ul.selectable-children {
    margin-inline-start: 9px;
    padding-left: 14px;
  }
  li.selectable-child {
    position: relative;
  }
  li.selectable-child::before {
    content: '';
    position: absolute;
    inset-inline-start: -14px;
    top: 0;
    bottom: 0;
    border-inline-start: 1.5px solid var(--dorc-text-secondary);
    opacity: 0.55;
  }
  li.selectable-child:last-child::before {
    bottom: auto;
    height: 16px;
  }
  li.selectable-child::after {
    content: '';
    position: absolute;
    inset-inline-start: -14px;
    top: 16px;
    width: 12px;
    border-top: 1.5px solid var(--dorc-text-secondary);
    opacity: 0.55;
  }
  [hidden] {
    display: none;
  }
`;
