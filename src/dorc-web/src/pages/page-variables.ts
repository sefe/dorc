import { comboBoxRenderer } from '@vaadin/combo-box/lit';
import { columnBodyRenderer, columnHeaderRenderer } from '@vaadin/grid/lit';
import { confirmPrompt } from '../components/confirm-prompt';
import '@vaadin/button';
import { Checkbox } from '@vaadin/checkbox';
import '@vaadin/combo-box';
import '@vaadin/checkbox';
import { ComboBox } from '@vaadin/combo-box';
import '@vaadin/details';
import '@vaadin/grid';
import { GridCellPartNameGenerator } from '@vaadin/grid';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/grid/vaadin-grid-sorter';
import '@vaadin/horizontal-layout';
import '@vaadin/icon';
import '@vaadin/item';
import '@vaadin/list-box';
import { Notification } from '@vaadin/notification';
import '@vaadin/radio-group';
import '@vaadin/text-area';
import '@vaadin/text-field';
import { TextField } from '@vaadin/text-field';
import { css, PropertyValueMap } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { VariableValueControls } from '../components/grid-button-groups/variable-value-controls';
import { retrieveErrorMessage } from '../helpers/errorMessage-retriever';
import { ErrorNotification } from '../components/notifications/error-notification';
import { WarningNotification } from '../components/notifications/warning-notification';
import {
  EnvironmentApiModel,
  PropertiesApi,
  PropertyApiModel,
  PropertyResolutionTraceApiModel,
  PropertyValueDto,
  PropertyValuesApi,
  PropertyValueScopeOptionApiModel,
  Response
} from '../apis/dorc-api';
import { RefDataEnvironmentsApi } from '../apis/dorc-api';
import { PageElement } from '../helpers/page-element';
import { VariableValueDtoExtended } from '../components/model-extensions/VariableValueDtoExtended';
import GlobalCache from '../global-cache';
import '../icons/dorc-icons.js';
import { navigate } from '../router/router';
import '@vaadin/tooltip';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import { defaultVariableResolutionClientCache } from '../variable-resolution/variable-resolution-client-cache';
import {
  parseVariableTokens,
  validateVariableName
} from '../variable-resolution/variable-token-parser';
import {
  applyDollarTokenCompletion,
  buildInsertableDollarTokens,
  detectActiveDollarCompletion,
  evaluateDollarValuePreview,
  filterInsertableDollarTokens,
  FN_EXPRESSION_CAPABILITY_SUMMARY,
  formatSampleResolvedPreview,
  InsertableDollarTokenOption,
  inspectUnescapedDollars,
  segmentizeDollarValueWithTraces,
  synthesizeScopePreviewTraces
} from '../variable-resolution/resolution-presentation';

@customElement('page-variables')
export class PageVariables extends PageElement {
  newVariableName = '';

  @property({ type: Boolean }) creatingVariable = false;

  @property({ type: Boolean }) deletingVariable = false;

  @property({ type: Array })
  variableValueScopeOptions: PropertyValueScopeOptionApiModel[] = [];

  @property({ type: Boolean }) loadingScopes = true;

  @property({ type: Boolean }) loadingScopeOptions = false;

  @property({ type: Boolean }) addingVariableValue = false;

  @property({ type: Boolean }) loadingVariables = true;

  @property({ type: Boolean }) loadingVariableValues = false;

  @property({ type: Array }) variables: PropertyApiModel[] | undefined;

  @property({ type: Array }) environments: string[] | undefined;

  @property({ type: Array }) filteredEnvironments: string[] | undefined;

  @property({ type: Array }) variableValues:
    VariableValueDtoExtended[] | undefined;

  private allVariableValues: VariableValueDtoExtended[] | undefined;

  @state() private _editingValueId: number | undefined;

  @state() newArrayItems: string[] = [];

  @state() selectedVariableIsArray = false;

  private scopeFilterValue = '';

  private valueFilterValue = '';

  @property({ type: Number })
  searchId = 0;

  private variableName = '';

  private newVariableScope = '';

  private scopeOptionsGeneration = 0;

  private variableValuesGeneration = 0;

  private addValueGeneration = 0;

  @state() selectedVariableScopes: string[] = [];

  @state() draftNewVariableValue = '';

  @state() private draftPreviewTraces = new Map<
    string,
    PropertyResolutionTraceApiModel
  >();

  private draftPreviewGeneration = 0;

  private valueSelectionStart: number | null = null;

  private valueSelectionEnd: number | null = null;

  @state() tokenPopoverOpen = false;

  @state() tokenExplorerMode = false;

  @state() inlineDollarQuery = '';

  @state() tokenExplorerSearchQuery = '';

  @state() activeTokenCompletionIndex = -1;

  @property({ type: Boolean }) existingVariableSelected = false;

  @property({ type: Boolean }) newVariableButtonDisabled = true;

  @property({ type: Boolean }) isAdmin = false;

  @property({ type: Boolean }) isPowerUser = false;

  @property({ type: Boolean }) hasEditableEnvironment = false;

  @property({ type: String }) radioValue = 'existing';

  public userRoles!: string[];

  static get styles() {
    return css`
      :host {
        display: flex;
        flex-direction: column;
        height: 100%;
        overflow: hidden;
      }
      .loader {
        border: 16px solid #f3f3f3; /* Light grey */
        border-top: 16px solid #3498db; /* Blue */
        border-radius: 50%;
        width: 120px;
        height: 120px;
        animation: spin 2s linear infinite;
      }
      .small-loader {
        border: 2px solid #f3f3f3; /* Light grey */
        border-top: 2px solid #3498db; /* Blue */
        border-radius: 50%;
        width: 12px;
        height: 12px;
        animation: spin 2s linear infinite;
      }
      @keyframes spin {
        0% {
          transform: rotate(0deg);
        }
        100% {
          transform: rotate(360deg);
        }
      }
      vaadin-grid#grid {
        flex: 1;
        min-height: 200px;
        margin: 8px 16px 12px;
        border: 1px solid var(--dorc-border-color);
        border-radius: var(--lumo-border-radius-m);
        overflow: hidden;
      }
      vaadin-grid#grid::part(variable-value-error) {
        background-color: var(--dorc-highlight-bg);
      }
      vaadin-text-field {
        padding: 0px;
        margin: 0px;
      }
      vaadin-grid-cell-content {
        padding-top: 0px;
        padding-bottom: 0px;
        margin: 0px;
      }
      vaadin-combo-box {
        padding: 0px;
      }

      .variables-toolbar {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: var(--lumo-space-m);
        padding: 6px 16px;
        border-bottom: 1px solid var(--dorc-border-color);
        background: var(--dorc-bg-secondary);
        flex-shrink: 0;
      }

      .variables-panel {
        margin: 8px 16px 0;
        padding: 4px 14px 10px;
        border: 1px solid var(--dorc-border-color);
        border-radius: var(--lumo-border-radius-m);
        background-color: var(--dorc-bg-secondary);
        flex-shrink: 0;
      }

      .variables-panel::part(summary) {
        padding: 4px 0;
        font-size: var(--lumo-font-size-s);
        font-weight: 600;
        color: var(--dorc-text-primary);
      }

      .variables-panel::part(content) {
        padding: 4px 0 2px;
      }

      .variable-selector-row {
        display: flex;
        flex-wrap: wrap;
        align-items: flex-start;
        gap: 12px;
        width: 100%;
      }

      .variable-selector-combo {
        flex: 1 1 380px;
        max-width: 680px;
        min-width: 260px;
      }

      .variable-selector-actions {
        display: inline-flex;
        align-items: center;
        gap: 12px;
        margin-top: 1.125rem;
        min-height: var(--lumo-size-m, 2.25rem);
        padding-top: 0;
        white-space: nowrap;
      }

      .add-value-grid {
        display: grid;
        grid-template-columns: minmax(260px, 340px) minmax(280px, 1fr) auto;
        gap: 6px 12px;
        align-items: start;
        width: 100%;
      }

      .scope-field-col,
      .value-field-col {
        display: flex;
        flex-direction: column;
        min-width: 0;
      }

      .scope-field-col vaadin-combo-box,
      .value-field-col vaadin-text-field {
        width: 100%;
      }

      .add-value-action-col {
        display: flex;
        align-items: center;
        gap: 8px;
        margin-top: 1.125rem;
        min-height: var(--lumo-size-m, 2.25rem);
        padding-top: 0;
        white-space: nowrap;
      }

      .array-badge {
        display: inline-block;
        margin-left: 6px;
        padding: 1px 6px;
        border-radius: 4px;
        font-size: var(--lumo-font-size-xxs);
        font-weight: 600;
        background-color: var(--lumo-primary-color-10pct);
        color: var(--dorc-link-color);
      }

      .array-builder-bar {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 6px;
        padding: 6px 8px;
        margin-top: 4px;
        border-radius: 4px;
        background-color: var(--lumo-contrast-5pct);
      }

      .array-item-chip {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        padding: 2px 8px;
        border-radius: 12px;
        font-size: var(--lumo-font-size-xs);
        background-color: var(--lumo-primary-color-10pct);
        color: var(--lumo-body-text-color);
        border: 1px solid var(--lumo-contrast-20pct);
      }

      .remove-array-item-btn {
        border: none;
        background: transparent;
        color: var(--dorc-error-color);
        cursor: pointer;
        font-weight: bold;
        padding: 0 2px;
        line-height: 1;
      }

      @media (max-width: 768px) {
        .variable-selector-combo {
          width: 100%;
          min-width: 0;
          max-width: none;
        }

        .variable-selector-actions,
        .add-value-action-col {
          padding-top: 4px;
        }

        .add-value-grid {
          grid-template-columns: 1fr;
        }
      }

      .scope-chips-row {
        display: flex;
        flex-wrap: wrap;
        gap: 6px;
        align-items: center;
        margin-top: 4px;
      }

      .scope-chip {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        padding: 2px 8px;
        border-radius: 999px;
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.3));
        background: var(--dorc-chip-bg, rgba(59, 130, 246, 0.14));
        color: var(--dorc-chip-text, inherit);
        font-size: var(--lumo-font-size-xs, 0.78rem);
      }

      .scope-chip-remove {
        border: none;
        background: transparent;
        color: inherit;
        cursor: pointer;
        padding: 0 2px;
        font-size: 0.85rem;
        line-height: 1;
      }

      .value-resolver-stack {
        position: relative;
        display: flex;
        flex-wrap: wrap;
        gap: 8px;
        align-items: flex-end;
        width: 100%;
      }

      .token-explorer-suffix-btn {
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.35));
        background: var(--dorc-chip-bg, rgba(59, 130, 246, 0.14));
        color: var(--dorc-link-color, #2563eb);
        font-family: monospace;
        font-size: 0.72rem;
        font-weight: 700;
        border-radius: 4px;
        padding: 1px 5px;
        cursor: pointer;
        line-height: 1.3;
        margin-right: 2px;
      }

      .token-explorer-suffix-btn:hover:not(:disabled) {
        background: rgba(59, 130, 246, 0.24);
      }

      .token-explorer-suffix-btn:disabled {
        opacity: 0.45;
        cursor: default;
      }

      .token-intellisense-popover {
        position: absolute;
        top: calc(100% + 2px);
        left: 0;
        z-index: 1200;
        width: min(520px, 100%);
        min-width: 420px;
        max-width: min(840px, 95vw);
        min-height: 0;
        max-height: min(420px, 65vh);
        display: flex;
        flex-direction: column;
        background: var(--lumo-base-color, #ffffff);
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.35));
        border-radius: 8px;
        box-shadow: 0 8px 24px rgba(0, 0, 0, 0.18);
        overflow: auto;
        resize: both;
      }

      .token-intellisense-header {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: 8px;
        padding: 6px 10px;
        background: var(--dorc-bg-secondary, rgba(128, 128, 128, 0.08));
        border-bottom: 1px solid
          var(--dorc-border-color, rgba(128, 128, 128, 0.2));
        font-size: var(--lumo-font-size-xxs, 0.72rem);
        color: var(--lumo-secondary-text-color);
      }

      .token-intellisense-search {
        flex: 1;
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.35));
        border-radius: 4px;
        padding: 3px 8px;
        font-size: var(--lumo-font-size-xs, 0.78rem);
        background: var(--lumo-base-color, #ffffff);
        color: var(--lumo-body-text-color, inherit);
      }

      .token-intellisense-list {
        flex: 1;
        min-height: 80px;
        overflow-y: auto;
        max-height: none;
      }

      .fn-capability-banner {
        padding: 8px 10px;
        background: rgba(124, 58, 237, 0.08);
        border-bottom: 1px solid rgba(124, 58, 237, 0.25);
        font-size: var(--lumo-font-size-xxs, 0.72rem);
        display: flex;
        flex-direction: column;
        gap: 4px;
      }

      .fn-capability-banner__title {
        display: inline-flex;
        align-items: center;
        gap: 5px;
        font-weight: 700;
        color: #6d28d9;
      }

      .fn-capability-banner__title vaadin-icon {
        width: 13px;
        height: 13px;
        flex-shrink: 0;
      }

      .fn-capability-grid {
        display: grid;
        grid-template-columns: repeat(2, minmax(0, 1fr));
        gap: 3px 8px;
      }

      .fn-capability-chip {
        font-size: 0.69rem;
        line-height: 1.3;
        color: var(--lumo-body-text-color, inherit);
      }

      .fn-capability-chip strong {
        color: #6d28d9;
      }

      .fn-capability-note {
        font-size: 0.68rem;
        color: var(--lumo-secondary-text-color);
      }

      .token-intellisense-item {
        display: flex;
        flex-direction: column;
        gap: 2px;
        padding: 6px 10px;
        cursor: pointer;
        border-bottom: 1px solid rgba(128, 128, 128, 0.1);
      }

      .token-intellisense-item:hover,
      .token-intellisense-item.active {
        background: rgba(59, 130, 246, 0.14);
      }

      .token-intellisense-item-top {
        display: flex;
        align-items: center;
        justify-content: space-between;
        gap: 8px;
      }

      .token-intellisense-name {
        font-family: monospace;
        font-size: var(--lumo-font-size-xs, 0.8rem);
        font-weight: 600;
        color: var(--lumo-body-text-color, inherit);
      }

      .token-intellisense-category {
        font-size: 0.68rem;
        padding: 1px 6px;
        border-radius: 999px;
        background: rgba(128, 128, 128, 0.14);
        color: var(--lumo-secondary-text-color);
        white-space: nowrap;
      }

      .token-intellisense-sample {
        font-size: var(--lumo-font-size-xs, 0.75rem);
        color: var(--lumo-secondary-text-color);
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
        max-width: 380px;
      }

      .dollar-token-segment-strip {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 6px;
        margin-top: 4px;
        padding: 5px 10px;
        border-radius: 6px;
        font-family: monospace;
        font-size: var(--lumo-font-size-xs, 0.78rem);
        background: rgba(59, 130, 246, 0.08);
        border: 1px solid rgba(59, 130, 246, 0.28);
      }

      .dollar-segment-literal {
        color: var(--lumo-body-text-color, inherit);
        white-space: pre-wrap;
      }

      .dollar-token-pill {
        display: inline-flex;
        align-items: center;
        gap: 5px;
        padding: 1px 7px;
        border-radius: 999px;
        font-family: monospace;
        font-size: 0.75rem;
        font-weight: 600;
        border: 1px solid transparent;
        cursor: help;
      }

      .dollar-token-pill-badge {
        font-size: 0.66rem;
        font-weight: 500;
        opacity: 0.88;
      }

      .dollar-token-pill--resolved {
        background: rgba(16, 185, 129, 0.16);
        border-color: rgba(16, 185, 129, 0.45);
        color: #047857;
      }

      .dollar-token-pill--fallback,
      .dollar-token-pill--runtime,
      .dollar-token-pill--warning {
        background: rgba(245, 158, 11, 0.16);
        border-color: rgba(245, 158, 11, 0.45);
        color: #b45309;
      }

      .dollar-token-pill--unresolved {
        background: rgba(239, 68, 68, 0.16);
        border-color: rgba(239, 68, 68, 0.45);
        color: #b91c1c;
      }

      .dollar-token-pill--masked {
        background: rgba(139, 92, 246, 0.16);
        border-color: rgba(139, 92, 246, 0.45);
        color: #6d28d9;
      }

      .dollar-token-pill--escaped {
        background: rgba(100, 116, 139, 0.16);
        border-color: rgba(100, 116, 139, 0.4);
        color: inherit;
      }

      .dollar-segment-arrow {
        color: var(--lumo-secondary-text-color);
        font-weight: 700;
      }

      .dollar-segment-resolved {
        color: var(--lumo-body-text-color, inherit);
      }

      .dollar-lint-banner {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
        gap: 8px;
        margin-top: 4px;
        padding: 4px 10px;
        border-radius: 6px;
        font-size: var(--lumo-font-size-xs, 0.78rem);
        background: rgba(245, 158, 11, 0.14);
        border: 1px solid rgba(245, 158, 11, 0.35);
      }

      .dollar-lint-btn {
        border: none;
        background: transparent;
        color: var(--dorc-link-color);
        font-size: var(--lumo-font-size-xs, 0.78rem);
        font-weight: 600;
        cursor: pointer;
        text-decoration: underline;
        padding: 0;
      }
    `;
  }

  render() {
    return html`
      <div class="variables-toolbar">
        <vaadin-radio-group
          theme="horizontal"
          .value="${this.radioValue}"
          @value-changed="${(e: CustomEvent) => {
            this.radioValue = e.detail.value;
          }}"
        >
          <vaadin-radio-button
            checked
            value="existing"
            label="Edit Existing"
          ></vaadin-radio-button>
          <vaadin-radio-button
            value="new"
            label="Create New"
          ></vaadin-radio-button>
        </vaadin-radio-group>
        <vaadin-button
          theme="small tertiary"
          aria-label="Value Lookup"
          @click="${() => {
            void navigate('/variables/value-lookup');
          }}"
        >
          <vaadin-tooltip slot="tooltip" text="Value Lookup"></vaadin-tooltip>
          <vaadin-icon
            slot="prefix"
            icon="dorc:search"
            style="color: var(--dorc-link-color)"
          ></vaadin-icon>
          Value Lookup
        </vaadin-button>
      </div>
      ${
        this.radioValue === 'existing'
          ? html`
              <vaadin-details
                opened
                class="variables-panel"
                summary="Select Variable Name"
              >
                <div class="variable-selector-row">
                  <vaadin-combo-box
                    class="variable-selector-combo"
                    id="variables"
                    @value-changed="${this._variableNameValueChanged}"
                    .items="${this.variables}"
                    ${comboBoxRenderer(this.variableNameRenderer, [])}
                    label="Existing Variable Name"
                    placeholder="Select Variable Name"
                    clear-button-visible
                    item-label-path="Name"
                    item-value-path="Name"
                    helper-text="${
                      this.variableValues
                        ? `Variable contains ${this.variableValues?.length} value(s)`
                        : 'Select Variable for info'
                    }"
                    ?disabled="${this.deletingVariable}"
                  ></vaadin-combo-box>
                  <div class="variable-selector-actions">
                    <vaadin-checkbox
                      id="is-variable-secure"
                      label="Secure"
                      ?disabled="${!((this.isPowerUser || this.isAdmin) && this.existingVariableSelected)}"
                      @click="${this.updateVariableSecure}"
                    ></vaadin-checkbox>
                    <vaadin-checkbox
                      id="is-variable-array"
                      label="is Array"
                      .checked="${this.selectedVariableIsArray}"
                      ?disabled="${!(
                        (this.isPowerUser || this.isAdmin) &&
                        this.existingVariableSelected &&
                        (this.allVariableValues?.length ?? 0) === 0
                      )}"
                      @click="${this.updateVariableArray}"
                    ></vaadin-checkbox>
                    <vaadin-button
                      theme="tertiary error"
                      ?disabled="${
                        !this.canDeleteSelectedVariable() ||
                        this.deletingVariable ||
                        !this.existingVariableSelected
                      }"
                      @click="${this.deleteVariable}"
                      >Delete Variable</vaadin-button
                    >
                    ${
                      this.loadingVariables || this.deletingVariable
                        ? html`<div class="small-loader"></div>`
                        : html``
                    }
                  </div>
                </div>
              </vaadin-details>
              <vaadin-details
                opened
                class="variables-panel"
                summary="Add Variable Value"
              >
                <div class="add-value-grid">
                  <div class="scope-field-col">
                    <vaadin-combo-box
                      id="envScope"
                      @value-changed="${this._newVariableValueScopeChanged}"
                      .items="${this.filteredEnvironments}"
                      ?disabled="${!this.existingVariableSelected}"
                      clear-button-visible
                      label="Scope"
                      placeholder="Default or environment scope..."
                      helper-text="Leave empty for (default) or queue multiple scopes"
                    ></vaadin-combo-box>
                    <div
                      class="scope-chips-row"
                      role="group"
                      aria-label="Selected target scopes"
                    >
                      <vaadin-button
                        id="addDefaultScopeBtn"
                        theme="small tertiary"
                        ?disabled="${!this.existingVariableSelected || this.hasDefaultScopedValue()}"
                        @click="${this.toggleDefaultScopeSelection}"
                      >
                        ${
                          this.selectedVariableScopes.includes('')
                            ? '✓ (default) queued'
                            : '+ Queue (default)'
                        }
                      </vaadin-button>
                      <vaadin-button
                        id="queueCurrentScopeBtn"
                        theme="small tertiary"
                        ?disabled="${!this.existingVariableSelected || !this.newVariableScope}"
                        @click="${this.queueCurrentEnvironmentScope}"
                      >
                        + Queue selected scope
                      </vaadin-button>
                      ${
                        this.loadingScopes || this.loadingScopeOptions
                          ? html`<div class="small-loader"></div>`
                          : html``
                      }
                      ${this.selectedVariableScopes.map(
                        scope => html`
                          <span class="scope-chip">
                            <span>${scope === '' ? '(default)' : scope}</span>
                            <button
                              type="button"
                              class="scope-chip-remove"
                              aria-label="Remove scope ${scope === '' ? '(default)' : scope}"
                              @click="${() => this.removeQueuedScope(scope)}"
                            >
                              ×
                            </button>
                          </span>
                        `
                      )}
                    </div>
                  </div>
                  <div class="value-field-col">
                    <div class="value-resolver-stack">
                      <vaadin-text-field
                        id="newVariableValue"
                        ?disabled="${!this.existingVariableSelected}"
                        clear-button-visible
                        label="${this.selectedVariableIsArray ? 'Array Item / Value' : 'Value'}"
                        placeholder="Variable value (type $ or Ctrl+Space for tokens)..."
                        helper-text="${
                          this.selectedVariableIsArray
                            ? 'Add items one by one with \'+ Add Item\' or enter a JSON array ["a","b"]'
                            : 'Use $VariableName$ for references; $$ escapes a literal $'
                        }"
                        @keydown="${(e: KeyboardEvent) => {
                          if (
                            e.key === 'Enter' &&
                            this.selectedVariableIsArray &&
                            !this.tokenPopoverOpen
                          ) {
                            e.preventDefault();
                            this._addArrayItemClick();
                            return;
                          }
                          this._onNewVariableValueKeyDown(e);
                        }}"
                        @blur="${(e: Event) => {
                          const target = e.currentTarget as TextField & {
                            inputElement?: HTMLInputElement;
                          };
                          if (target?.inputElement) {
                            this.valueSelectionStart =
                              target.inputElement.selectionStart;
                            this.valueSelectionEnd =
                              target.inputElement.selectionEnd;
                          }
                        }}"
                        @input="${(e: Event) => {
                          const target = e.currentTarget as TextField & {
                            inputElement?: HTMLInputElement;
                          };
                          this.handleNewVariableValueInput(target);
                        }}"
                        @value-changed="${(
                          e: CustomEvent<{ value?: string }>
                        ) => {
                          const nextVal = e.detail?.value ?? '';
                          if (nextVal !== this.draftNewVariableValue) {
                            this.draftNewVariableValue = nextVal;
                            this.updateInlineDollarTriggerFromValue(
                              nextVal,
                              nextVal.length
                            );
                            void this.refreshDraftValuePreview();
                          }
                        }}"
                      >
                        <button
                          type="button"
                          id="exploreDollarTokensBtn"
                          slot="suffix"
                          class="token-explorer-suffix-btn"
                          title="Explore $ tokens (or type $ / Ctrl+Space)"
                          aria-label="Explore $ tokens (or type $ / Ctrl+Space)"
                          ?disabled="${!this.existingVariableSelected}"
                          @mousedown="${(e: MouseEvent) => e.preventDefault()}"
                          @click="${(e: MouseEvent) => {
                            e.stopPropagation();
                            this.toggleTokenExplorerPopover();
                          }}"
                        >
                          $x$
                        </button>
                      </vaadin-text-field>
                      ${this.renderTokenIntellisensePopover()}
                    </div>
                    ${this.renderNewVariableValueHint()}
                  </div>
                  <div class="add-value-action-col">
                    ${
                      this.selectedVariableIsArray
                        ? html`<vaadin-button
                            id="add-array-item-btn"
                            ?disabled="${!this.existingVariableSelected}"
                            @click="${this._addArrayItemClick}"
                            >+ Add Item</vaadin-button
                          >`
                        : html``
                    }
                    <vaadin-button
                      id="add-variable-value-btn"
                      theme="primary"
                      ?disabled="${
                        !this.existingVariableSelected ||
                        this.addingVariableValue
                      }"
                      @click="${this._addVariableValueClick}"
                      >Add Variable Value</vaadin-button
                    >
                    ${
                      this.addingVariableValue
                        ? html`<div class="small-loader"></div>`
                        : html``
                    }
                  </div>
                </div>
                ${
                  this.selectedVariableIsArray
                    ? html`<div
                        id="new-array-items-list"
                        class="array-builder-bar"
                      >
                        <strong style="font-size: var(--lumo-font-size-xs);">
                          Array Items (${this.newArrayItems.length}):
                        </strong>
                        ${
                          this.newArrayItems.length === 0
                            ? html`<span
                                style="font-size: var(--lumo-font-size-xs); color: var(--lumo-secondary-text-color);"
                                >No items staged yet — type an item and click "+
                                Add Item", or click "Add Variable Value" to save
                                directly.</span
                              >`
                            : this.newArrayItems.map(
                                (item, idx) => html`
                                  <span class="array-item-chip">
                                    <span class="array-item-text">${item}</span>
                                    <button
                                      type="button"
                                      class="remove-array-item-btn"
                                      aria-label="Remove array item ${item}"
                                      @click="${() =>
                                        this._removeStagedArrayItem(idx)}"
                                    >
                                      ×
                                    </button>
                                  </span>
                                `
                              )
                        }
                        ${
                          this.newArrayItems.length > 0
                            ? html`<vaadin-button
                                id="clear-array-items-btn"
                                theme="small tertiary error"
                                @click="${() => {
                                  this.newArrayItems = [];
                                }}"
                                >Clear</vaadin-button
                              >`
                            : html``
                        }
                      </div>`
                    : html``
                }
              </vaadin-details>
              ${
                this.loadingVariableValues
                  ? html`<div
                      style="vertical-align: center"
                      class="small-loader"
                    ></div>`
                  : html`<vaadin-grid
                      id="grid"
                      .items="${this.variableValues}"
                      column-reordering-allowed
                      multi-sort
                      theme="compact row-stripes no-row-borders no-border"
                      all-rows-visible
                      ?disabled="${
                        this.deletingVariable || !this.existingVariableSelected
                      }"
                      .cellPartNameGenerator="${this.cellPartNameGenerator}"
                    >
                      <vaadin-grid-column
                        header="Scope"
                        path="PropertyValueFilter"
                        width="200px"
                        flex-grow="0"
                        resizable
                        ${columnHeaderRenderer(this.scopeHeaderRenderer, [])}
                        ${columnBodyRenderer(this.scopeValueRenderer, [])}
                      ></vaadin-grid-column>
                      <vaadin-grid-column
                        header="Value"
                        resizable
                        flex-grow="1"
                        width="20rem"
                        ${columnBodyRenderer(
                          this.variableValueControlsRenderer,
                          [this._editingValueId]
                        )}
                        ${columnHeaderRenderer(this.valueHeaderRenderer, [])}
                      ></vaadin-grid-column>
                    </vaadin-grid>`
              }
            `
          : html`
              <vaadin-details
                opened
                class="variables-panel"
                summary="Add Variable"
              >
                <div class="variable-selector-row">
                  <vaadin-text-field
                    id="newVariable"
                    class="variable-selector-combo"
                    label="New Variable Name"
                    placeholder="e.g. STP_ServiceAccount_User"
                    ?disabled="${!(this.isPowerUser || this.isAdmin || this.hasEditableEnvironment)}"
                    @value-changed="${this.newVariableChanged}"
                  ></vaadin-text-field>
                  <div class="variable-selector-actions">
                    <vaadin-checkbox
                      id="variable-secure"
                      label="Secure"
                      ?disabled="${!(this.isPowerUser || this.isAdmin || this.hasEditableEnvironment)}"
                    ></vaadin-checkbox>
                    <vaadin-checkbox
                      id="variable-array"
                      label="is Array"
                      ?disabled="${!(this.isPowerUser || this.isAdmin || this.hasEditableEnvironment)}"
                    ></vaadin-checkbox>
                    <vaadin-button
                      theme="primary"
                      ?disabled="${this.newVariableButtonDisabled}"
                      @click="${this.createVariable}"
                      >Add Variable</vaadin-button
                    >
                    ${
                      this.creatingVariable
                        ? html`<div class="small-loader"></div>`
                        : html``
                    }
                  </div>
                </div>
              </vaadin-details>
            `
      }
    `;
  }

  constructor() {
    super();
    this.getUserRoles();
  }

  private getUserRoles() {
    const gc = GlobalCache.getInstance();
    if (gc.userRoles === undefined) {
      gc.allRolesResp?.subscribe({
        next: (userRoles: string[]) => {
          this.setUserRoles(userRoles);
        }
      });
    } else {
      this.setUserRoles(gc.userRoles);
    }
  }

  private setUserRoles(userRoles: string[]) {
    this.userRoles = userRoles;
    this.isAdmin = this.userRoles.find(p => p === 'Admin') !== undefined;
    this.isPowerUser =
      this.userRoles.find(p => p === 'PowerUser') !== undefined;
  }

  cellPartNameGenerator: GridCellPartNameGenerator<VariableValueDtoExtended> = (
    _column,
    model
  ) => {
    const { item } = model;
    let parts = '';

    if (item.IsDuplicate) {
      parts += ' variable-value-error';
    }

    return parts;
  };

  scopeValueRenderer(item: VariableValueDtoExtended) {
    const scope = item.PropertyValueFilter;
    const isDefault = !scope;
    return html`<span
      style="${isDefault ? 'font-style: italic; color: var(--lumo-secondary-text-color);' : ''}"
    >
      ${isDefault ? '(default)' : scope}
    </span>`;
  }

  scopeHeaderRenderer = () => {
    return html`
      <vaadin-horizontal-layout style="align-items: center;" theme="spacing-xs">
        <vaadin-grid-sorter path="PropertyValueFilter"></vaadin-grid-sorter>
        <vaadin-text-field
          placeholder="Scope"
          clear-button-visible
          focus-target
          style="width: 100px"
          theme="small"
          @input="${(e: InputEvent) => {
            const textField = e.target as HTMLInputElement;
            this.scopeFilterValue = textField?.value ?? '';
            this.applyFilters();
          }}"
        ></vaadin-text-field>
      </vaadin-horizontal-layout>
    `;
  };

  valueHeaderRenderer = () => {
    return html`
      <vaadin-horizontal-layout style="align-items: center;" theme="spacing-xs">
        <vaadin-grid-sorter path="Value"></vaadin-grid-sorter>
        <vaadin-text-field
          placeholder="Value"
          clear-button-visible
          focus-target
          style="width: 100px"
          theme="small"
          @input="${(e: InputEvent) => {
            const textField = e.target as HTMLInputElement;
            this.valueFilterValue = textField?.value ?? '';
            this.applyFilters();
          }}"
        ></vaadin-text-field>
      </vaadin-horizontal-layout>
    `;
  };

  private variableNameRenderer = (variable: PropertyApiModel) =>
    html`<div title="${variable.Name}">
      ${variable.Name}
      ${
        variable.IsArray
          ? html`<span class="array-badge">[Array]</span>`
          : html``
      }
    </div>`;

  validateNewVariable() {
    const textField = this.shadowRoot?.querySelector(
      '#newVariable'
    ) as unknown as TextField;
    const found = this.variables?.find(value => value.Name === textField.value);
    if (found) {
      this.newVariableButtonDisabled = true;
      return;
    }
    if (textField.value === '') {
      this.newVariableButtonDisabled = true;
      return;
    }
    this.newVariableButtonDisabled = false;
  }

  newVariableChanged(data: CustomEvent) {
    if (data) {
      const combo = data.target as TextField;
      this.newVariableName = combo.value.trim();
      this.validateNewVariable();
    }
  }

  private canDeleteSelectedVariable(): boolean {
    if (this.isAdmin) return true;
    return (
      this.isPowerUser &&
      !this.loadingVariableValues &&
      this.allVariableValues !== undefined &&
      this.allVariableValues.length === 0
    );
  }

  async deleteVariable() {
    const existingVars = this.shadowRoot?.querySelector(
      '#variables'
    ) as unknown as ComboBox;
    const selected = existingVars.selectedItem as PropertyApiModel;

    const answer = await confirmPrompt(
      `Are you sure you want to delete the variable ${selected.Name} and all of its ${this.variableValues?.length} value(s)?`
    );

    if (existingVars && answer) {
      this.deletingVariable = true;
      const api = new PropertiesApi(dorcApiConfiguration);
      api
        .propertiesDelete({
          requestBody: [selected.Name ?? '']
        })
        .subscribe({
          next: (data: Response[]) => {
            if (data.every(r => r.Status === 'success')) {
              defaultVariableResolutionClientCache.clear();
              this.getAllVariableNames();
              existingVars.selectedItem = undefined;

              const msg = `Variable with name: ${selected.Name} deleted`;
              Notification.show(msg, {
                theme: 'success',
                position: 'bottom-start'
              });
            } else if (data.some(r => r.Status === 'success')) {
              this.errorAlert(data);
              this.getAllVariableNames();
              existingVars.selectedItem = undefined;

              const msg = `Variable with name: ${selected.Name} removed with errors`;
              const notification = new WarningNotification();
              notification.setAttribute('warningMessage', msg);
              this.shadowRoot?.appendChild(notification);
              notification.open();
            } else {
              this.errorAlert(data);
            }
            this.deletingVariable = false;
          },
          error: (err: any) => {
            this.deletingVariable = false;
            this.errorAlert(err);
          },
          complete: () => console.log('done deleting variable')
        });
    }
  }

  createVariable() {
    const validationError = validateVariableName(this.newVariableName);
    if (validationError) {
      const notification = new ErrorNotification();
      notification.setAttribute('errorMessage', validationError);
      this.shadowRoot?.appendChild(notification);
      notification.open();
      return;
    }
    this.creatingVariable = true;
    const checkboxSecure = this.shadowRoot?.querySelector(
      '#variable-secure'
    ) as unknown as Checkbox;
    const checkboxArray = this.shadowRoot?.querySelector(
      '#variable-array'
    ) as unknown as Checkbox;
    const prop: PropertyApiModel = {
      Name: this.newVariableName,
      Secure: checkboxSecure.checked,
      IsArray: checkboxArray.checked
    };

    const api = new PropertiesApi(dorcApiConfiguration);
    api.propertiesPost({ propertyApiModel: [prop] }).subscribe({
      next: (data: Response[]) => {
        if (data[0].Status === 'success') {
          this.allVariableValues = [];
          this.variableValues = [];
          this.newArrayItems = [];
          this.newVariableScope = '';
          this.variableValueScopeOptions = [];
          this.radioValue = 'existing';

          const newProp = data[0].Item as PropertyApiModel;
          this.variables?.push(newProp);
          this.variables = JSON.parse(
            JSON.stringify(this.variables?.sort(this.sortVariables))
          );

          this.creatingVariable = false;
        } else {
          this.creatingVariable = false;
          this.errorAlert(data);
        }
      },
      error: (err: any) => {
        this.creatingVariable = false;
        this.errorAlert(err);
      },
      complete: () => console.log('done creating variable')
    });
  }

  protected firstUpdated(
    _changedProperties: PropertyValueMap<any> | Map<PropertyKey, unknown>
  ): void {
    super.firstUpdated(_changedProperties);

    this.addEventListener(
      'variable-value-deleted',
      this.variableValueDeleted as EventListener
    );
    this.addEventListener('variable-value-updated', (() => {
      defaultVariableResolutionClientCache.clear();
      this._editingValueId = undefined;
      void this.refreshDraftValuePreview();
    }) as EventListener);
    this.addEventListener('editing-started', ((e: CustomEvent) => {
      this._editingValueId = e.detail.id;
    }) as EventListener);
    this.addEventListener('editing-cancelled', (() => {
      this._editingValueId = undefined;
    }) as EventListener);
    this.getAllVariableNames();
    this.getEnvironments();
    this.loadScopeOptions('');
  }

  private getEnvironments() {
    const api2 = new RefDataEnvironmentsApi(dorcApiConfiguration);
    api2.refDataEnvironmentsGet({}).subscribe({
      next: (data: EnvironmentApiModel[]) => {
        const editableNames = data
          .filter(
            env => Boolean(env.UserEditable) && Boolean(env.EnvironmentName)
          )
          .map(env => env.EnvironmentName as string)
          .sort();
        this.hasEditableEnvironment = editableNames.length > 0;
        this.environments = editableNames;
        this.removeExistingScopesFromSelectable();
        this.loadingScopes = false;
      },
      error: (err: any) => {
        this.loadingScopes = false;
        console.error(err);
      },
      complete: () => console.log('done loading environments')
    });
  }

  private getAllVariableNames() {
    const api = new PropertiesApi(dorcApiConfiguration);
    api.propertiesGet().subscribe({
      next: (data: PropertyApiModel[]) => {
        this.variables = data.sort(this.sortVariables);
        this.loadingVariables = false;
      },
      error: (err: any) => {
        this.loadingVariables = false;
        console.error(err);
      },
      complete: () => console.log('done loading variables')
    });
  }

  sortVariables(a: PropertyApiModel, b: PropertyApiModel): number {
    if (String(a.Name) > String(b.Name)) return 1;
    return -1;
  }

  _variableNameValueChanged(data: CustomEvent) {
    if (data) {
      const combo = data.target as ComboBox;
      this.variableName = combo.value;
      combo.title = this.variableName;

      // Column filter text fields are recreated for the new grid instance and
      // appear empty, but the stale filter values would otherwise still be
      // applied silently to the newly selected variable's values.
      this.scopeFilterValue = '';
      this.valueFilterValue = '';

      if (this.newVariableName !== '') {
        const targetVariableName = this.newVariableName;
        this.newVariableName = '';
        const newfoundVar = this.variables?.find(
          value => value.Name === targetVariableName
        );
        if (newfoundVar) {
          combo.selectedItem = newfoundVar;
          combo.title = combo.value;
          return;
        }
      }

      const existingVariable = this.variables?.find(
        value => value.Name === this.variableName
      );

      const checkboxSecure = this.shadowRoot?.querySelector(
        '#is-variable-secure'
      ) as unknown as Checkbox;
      const checkboxArray = this.shadowRoot?.querySelector(
        '#is-variable-array'
      ) as unknown as Checkbox;

      this.newArrayItems = [];
      this.allVariableValues = [];
      this.variableValues = [];
      this.clearNewVariableValueInput();

      if (existingVariable) {
        this.existingVariableSelected = true;
        this.selectedVariableScopes = [];
        this.addingVariableValue = false;
        this.addValueGeneration++;
        this.selectedVariableIsArray = existingVariable?.IsArray ?? false;
        if (checkboxSecure)
          checkboxSecure.checked = existingVariable?.Secure ?? false;
        if (checkboxArray) checkboxArray.checked = this.selectedVariableIsArray;
        this.loadVariableValues();
        this.loadScopeOptions(this.newVariableScope);
      } else {
        this.variableValuesGeneration++;
        this.loadingVariableValues = false;
        this.addingVariableValue = false;
        this.addValueGeneration++;
        this.existingVariableSelected = false;
        this.selectedVariableScopes = [];
        this.selectedVariableIsArray = false;
        if (checkboxSecure) checkboxSecure.checked = false;
        if (checkboxArray) checkboxArray.checked = false;
        this.variableValues = [];
        this.allVariableValues = [];
      }
    }
  }

  _newVariableValueScopeChanged(data: CustomEvent) {
    if (data) {
      const combo = data.target as ComboBox;
      this.newVariableScope = combo.value ?? '';
      this.loadScopeOptions(this.newVariableScope);
      void this.refreshDraftValuePreview();
    }
  }

  public isSelectedVariableSecure(): boolean {
    const existingVariable = this.variables?.find(
      value => value.Name === this.variableName
    );
    return Boolean(existingVariable?.Secure);
  }

  public async refreshDraftValuePreview() {
    const generation = ++this.draftPreviewGeneration;
    if (this.isSelectedVariableSecure() || !this.draftNewVariableValue) {
      this.draftPreviewTraces = new Map();
      return;
    }
    const referenced = parseVariableTokens(
      this.draftNewVariableValue,
      'standard'
    )
      .filter(
        (t): t is Extract<typeof t, { kind: 'variable' }> =>
          t.kind === 'variable'
      )
      .map(t => t.variableName);
    if (referenced.length === 0) {
      this.draftPreviewTraces = new Map();
      return;
    }
    const targetScope =
      this.newVariableScope ||
      this.selectedVariableScopes.find(s => Boolean(s)) ||
      undefined;
    try {
      const traces =
        await defaultVariableResolutionClientCache.resolveVariables(
          { environmentName: targetScope },
          referenced
        );
      if (generation === this.draftPreviewGeneration) {
        this.draftPreviewTraces = traces;
      }
    } catch {
      if (generation === this.draftPreviewGeneration) {
        this.draftPreviewTraces = new Map();
      }
    }
  }

  public loadScopeOptions(scope: string) {
    const generation = ++this.scopeOptionsGeneration;
    this.loadingScopeOptions = true;
    this.variableValueScopeOptions = [];

    const api = new PropertyValuesApi(dorcApiConfiguration);
    api
      .propertyValuesScopeOptionsGet({
        propertyValueScope: scope || undefined
      })
      .subscribe({
        next: (value: PropertyValueScopeOptionApiModel[]) => {
          if (generation !== this.scopeOptionsGeneration) return;
          this.variableValueScopeOptions = value.sort((a, b) => {
            if (String(a.ValueOption) > String(b.ValueOption)) return 1;
            return -1;
          });
          this.loadingScopeOptions = false;
        },
        error: (err: any) => {
          if (generation !== this.scopeOptionsGeneration) return;
          this.variableValueScopeOptions = [];
          this.loadingScopeOptions = false;
          this.errorAlert(err);
        },
        complete: () => console.log('done loading variable value scope options')
      });
  }

  private readCaretPosition(
    textField: (TextField & { inputElement?: HTMLInputElement }) | null
  ): { start: number; end: number } {
    const current = textField?.value ?? '';
    const innerInput =
      textField?.inputElement ??
      (textField?.querySelector('input') as HTMLInputElement | null) ??
      (textField?.shadowRoot?.querySelector(
        'input'
      ) as HTMLInputElement | null);
    if (
      innerInput &&
      innerInput.value === current &&
      typeof innerInput.selectionStart === 'number'
    ) {
      return {
        start: innerInput.selectionStart,
        end:
          typeof innerInput.selectionEnd === 'number'
            ? innerInput.selectionEnd
            : innerInput.selectionStart
      };
    }
    if (
      current === this.draftNewVariableValue &&
      typeof this.valueSelectionStart === 'number' &&
      this.valueSelectionStart <= current.length
    ) {
      return {
        start: this.valueSelectionStart,
        end:
          typeof this.valueSelectionEnd === 'number'
            ? Math.min(this.valueSelectionEnd, current.length)
            : this.valueSelectionStart
      };
    }
    return { start: current.length, end: current.length };
  }

  private handleNewVariableValueInput(
    target: (TextField & { inputElement?: HTMLInputElement }) | null
  ) {
    if (!target) return;
    const nextVal = target.value ?? '';
    const innerInput =
      target.inputElement ??
      (target.querySelector('input') as HTMLInputElement | null) ??
      (target.shadowRoot?.querySelector('input') as HTMLInputElement | null);
    const caret =
      innerInput &&
      innerInput.value === nextVal &&
      typeof innerInput.selectionStart === 'number'
        ? innerInput.selectionStart
        : nextVal.length;
    this.valueSelectionStart = caret;
    this.valueSelectionEnd =
      innerInput &&
      innerInput.value === nextVal &&
      typeof innerInput.selectionEnd === 'number'
        ? innerInput.selectionEnd
        : caret;
    this.draftNewVariableValue = nextVal;
    this.updateInlineDollarTriggerFromValue(nextVal, caret);
    void this.refreshDraftValuePreview();
  }

  private updateInlineDollarTriggerFromValue(rawValue: string, caret: number) {
    if (this.isSelectedVariableSecure()) {
      this.tokenPopoverOpen = false;
      this.inlineDollarQuery = '';
      return;
    }
    const trigger = detectActiveDollarCompletion(rawValue, caret);
    if (trigger) {
      this.tokenPopoverOpen = true;
      this.tokenExplorerMode = false;
      this.inlineDollarQuery = trigger.queryText;
      this.activeTokenCompletionIndex = -1;
    } else if (!this.tokenExplorerMode) {
      this.tokenPopoverOpen = false;
      this.inlineDollarQuery = '';
    }
  }

  public openInlineTokenIntelliSense() {
    if (this.isSelectedVariableSecure()) return;
    const textField = this.shadowRoot?.querySelector(
      '#newVariableValue'
    ) as unknown as (TextField & { inputElement?: HTMLInputElement }) | null;
    const { start } = this.readCaretPosition(textField);
    const current = textField?.value ?? this.draftNewVariableValue;
    const trigger = detectActiveDollarCompletion(current, start);
    this.tokenPopoverOpen = true;
    this.tokenExplorerMode = false;
    this.inlineDollarQuery = trigger?.queryText ?? '';
    this.activeTokenCompletionIndex = -1;
  }

  public toggleTokenExplorerPopover() {
    if (this.isSelectedVariableSecure()) return;
    if (this.tokenPopoverOpen && this.tokenExplorerMode) {
      this.closeTokenPopover();
      return;
    }
    this.tokenPopoverOpen = true;
    this.tokenExplorerMode = true;
    this.tokenExplorerSearchQuery = '';
    this.activeTokenCompletionIndex = -1;
  }

  public closeTokenPopover() {
    this.tokenPopoverOpen = false;
    this.tokenExplorerMode = false;
    this.inlineDollarQuery = '';
    this.tokenExplorerSearchQuery = '';
    this.activeTokenCompletionIndex = -1;
  }

  public getFilteredCompletionTokens(): InsertableDollarTokenOption[] {
    const allTokens = buildInsertableDollarTokens(
      this.variableValueScopeOptions,
      this.variables,
      this.variableName
    );
    const query = this.tokenExplorerMode
      ? this.tokenExplorerSearchQuery
      : this.inlineDollarQuery;
    return filterInsertableDollarTokens(allTokens, query);
  }

  private _onNewVariableValueKeyDown = (e: KeyboardEvent) => {
    if (e.ctrlKey && (e.key === ' ' || e.code === 'Space')) {
      e.preventDefault();
      this.openInlineTokenIntelliSense();
      return;
    }
    if (!this.tokenPopoverOpen) return;
    const items = this.getFilteredCompletionTokens();
    if (e.key === 'ArrowDown') {
      e.preventDefault();
      if (items.length > 0) {
        this.activeTokenCompletionIndex =
          (this.activeTokenCompletionIndex + 1) % items.length;
      }
      return;
    }
    if (e.key === 'ArrowUp') {
      e.preventDefault();
      if (items.length > 0) {
        this.activeTokenCompletionIndex =
          (this.activeTokenCompletionIndex - 1 + items.length) % items.length;
      }
      return;
    }
    if (e.key === 'Tab') {
      this.tokenPopoverOpen = false;
      this.activeTokenCompletionIndex = -1;
      return;
    }
    if (e.key === 'Enter') {
      const chosen =
        this.activeTokenCompletionIndex >= 0
          ? items[this.activeTokenCompletionIndex]
          : undefined;
      if (chosen) {
        e.preventDefault();
        this.insertTokenIntoValue(chosen.ValueOption);
      }
      return;
    }
    if (e.key === 'Escape') {
      e.preventDefault();
      this.closeTokenPopover();
    }
  };

  public insertTokenIntoValue(token: string) {
    if (!token) return;
    const textField = this.shadowRoot?.querySelector(
      '#newVariableValue'
    ) as unknown as (TextField & { inputElement?: HTMLInputElement }) | null;
    if (!textField) return;
    const current = textField.value ?? '';
    const innerInput =
      textField.inputElement ??
      (textField.querySelector('input') as HTMLInputElement | null) ??
      (textField.shadowRoot?.querySelector('input') as HTMLInputElement | null);
    const { start, end } = this.readCaretPosition(textField);
    const activeTrigger = detectActiveDollarCompletion(current, start);
    const { nextValue: nextVal, nextCaretIndex: nextPos } =
      applyDollarTokenCompletion(current, token, activeTrigger, start, end);
    textField.value = nextVal;
    this.valueSelectionStart = nextPos;
    this.valueSelectionEnd = nextPos;
    this.closeTokenPopover();
    if (innerInput) {
      innerInput.value = nextVal;
      innerInput.focus();
      if (typeof innerInput.setSelectionRange === 'function') {
        innerInput.setSelectionRange(nextPos, nextPos);
      }
    } else if (typeof textField.focus === 'function') {
      textField.focus();
    }
    this.draftNewVariableValue = textField.value;
    void this.refreshDraftValuePreview();
  }

  public escapeLiteralDollarsInValue() {
    if (this.isSelectedVariableSecure()) return;
    const textField = this.shadowRoot?.querySelector(
      '#newVariableValue'
    ) as unknown as TextField | null;
    if (!textField) return;
    const inspection = inspectUnescapedDollars(textField.value ?? '');
    textField.value = inspection.escapedSuggestion;
    this.draftNewVariableValue = inspection.escapedSuggestion;
    void this.refreshDraftValuePreview();
  }

  private renderTokenIntellisensePopover() {
    if (!this.tokenPopoverOpen || this.isSelectedVariableSecure()) {
      return html``;
    }
    const items = this.getFilteredCompletionTokens();
    const activeQuery = (
      this.tokenExplorerMode
        ? this.tokenExplorerSearchQuery
        : this.inlineDollarQuery
    )
      .trim()
      .toLowerCase();
    const showFnCapabilityBanner = activeQuery.startsWith('fn');
    return html`
      <div
        id="dollarTokenIntellisensePopover"
        class="token-intellisense-popover"
        role="listbox"
        aria-label="$ Token IntelliSense"
      >
        <div class="token-intellisense-header">
          ${
            this.tokenExplorerMode
              ? html`
                  <input
                    id="tokenExplorerSearchInput"
                    class="token-intellisense-search"
                    type="text"
                    placeholder="Explore $ tokens or fn: C# expressions by name, value, or category..."
                    .value="${this.tokenExplorerSearchQuery}"
                    @input="${(e: Event) => {
                      const input = e.currentTarget as HTMLInputElement;
                      this.tokenExplorerSearchQuery = input.value ?? '';
                      this.activeTokenCompletionIndex = 0;
                    }}"
                    @keydown="${this._onNewVariableValueKeyDown}"
                  />
                `
              : html`
                  <span
                    ><strong>$ Token IntelliSense</strong> ${
                      this.inlineDollarQuery
                        ? html`matching
                            <code
                              >${
                                this.inlineDollarQuery
                                  .toLowerCase()
                                  .startsWith('fn:')
                                  ? this.inlineDollarQuery
                                  : `$${this.inlineDollarQuery}`
                              }</code
                            >`
                        : html``
                    }</span
                  >
                  <span>↑↓ navigate · Tab/Enter insert · Esc close</span>
                `
          }
          <button
            type="button"
            class="scope-chip-remove"
            aria-label="Close token popover"
            @mousedown="${(e: MouseEvent) => e.preventDefault()}"
            @click="${() => this.closeTokenPopover()}"
          >
            ×
          </button>
        </div>
        ${
          showFnCapabilityBanner
            ? html`<div
                class="fn-capability-banner"
                role="note"
                aria-label="fn: C# expression capabilities"
              >
                <div class="fn-capability-banner__title">
                  <vaadin-icon
                    icon="dorc:code"
                    aria-hidden="true"
                  ></vaadin-icon>
                  <span>${FN_EXPRESSION_CAPABILITY_SUMMARY.title}</span>
                </div>
                <div class="fn-capability-grid">
                  ${FN_EXPRESSION_CAPABILITY_SUMMARY.capabilities.map(
                    cap =>
                      html`<div class="fn-capability-chip">
                        <strong>${cap.label}:</strong> ${cap.detail}
                      </div>`
                  )}
                </div>
                <div class="fn-capability-note">
                  ${FN_EXPRESSION_CAPABILITY_SUMMARY.previewNote}
                </div>
              </div>`
            : html``
        }
        <div class="token-intellisense-list">
          ${
            items.length === 0
              ? html`<div
                  style="padding: 8px 10px; font-size: var(--lumo-font-size-xs, 0.78rem); color: var(--lumo-secondary-text-color);"
                >
                  No matching $ tokens in scope
                </div>`
              : items.map((item, idx) => {
                  const sampleText = formatSampleResolvedPreview(
                    item.SampleResolvedValue
                  );
                  return html`
                    <div
                      class="token-intellisense-item ${
                        idx === this.activeTokenCompletionIndex ? 'active' : ''
                      }"
                      role="option"
                      tabindex="-1"
                      aria-selected="${idx === this.activeTokenCompletionIndex}"
                      data-token="${item.ValueOption}"
                      @mousedown="${(e: MouseEvent) => e.preventDefault()}"
                      @click="${() =>
                        this.insertTokenIntoValue(item.ValueOption)}"
                      @keydown="${(e: KeyboardEvent) => {
                        if (e.key === 'Enter' || e.key === ' ') {
                          e.preventDefault();
                          this.insertTokenIntoValue(item.ValueOption);
                        }
                      }}"
                    >
                      <div class="token-intellisense-item-top">
                        <code class="token-intellisense-name"
                          >${item.ValueOption}</code
                        >
                        <span class="token-intellisense-category"
                          >${item.CategoryLabel}</span
                        >
                      </div>
                      <div
                        class="token-intellisense-sample"
                        title="${sampleText}"
                      >
                        ${sampleText}
                      </div>
                    </div>
                  `;
                })
          }
        </div>
      </div>
    `;
  }

  public renderNewVariableValueHint() {
    if (this.isSelectedVariableSecure()) return html``;
    const inspection = inspectUnescapedDollars(this.draftNewVariableValue);
    const targetScope =
      this.newVariableScope ||
      this.selectedVariableScopes.find(s => Boolean(s)) ||
      'Default';
    const effectiveTraces = synthesizeScopePreviewTraces(
      this.draftPreviewTraces,
      this.variableValueScopeOptions,
      this.variables,
      targetScope
    );
    const preview = evaluateDollarValuePreview(
      this.draftNewVariableValue,
      effectiveTraces,
      targetScope
    );
    const segments = preview
      ? segmentizeDollarValueWithTraces(
          this.draftNewVariableValue,
          effectiveTraces
        )
      : [];

    return html`
      ${
        inspection.hasBraceSyntax
          ? html`<div class="dollar-lint-banner" role="status">
              <span
                >Variable values use <code>$VariableName$</code> rather than
                <code>\${VariableName}</code>.</span
              >
              <button
                type="button"
                id="convertBraceBtn"
                class="dollar-lint-btn"
                @click="${() => {
                  const textField = this.shadowRoot?.querySelector(
                    '#newVariableValue'
                  ) as unknown as TextField | null;
                  if (textField) {
                    textField.value = inspection.braceConvertedSuggestion;
                  }
                  this.draftNewVariableValue =
                    inspection.braceConvertedSuggestion;
                  void this.refreshDraftValuePreview();
                }}"
              >
                Convert to $Variable$
              </button>
            </div>`
          : inspection.hasUnclosedDollar
            ? html`<div class="dollar-lint-banner" role="status">
                <span
                  >${
                    inspection.hasOtherVariableTokens
                      ? 'Unescaped $ (such as E$) will prevent other $Variable$ tokens in this value from expanding.'
                      : 'Contains a single $ (such as E$). Escape as $$ if you combine this path with $Variable$ tokens.'
                  }</span
                >
                <button
                  type="button"
                  id="escapeDollarBtn"
                  class="dollar-lint-btn"
                  @click="${() => this.escapeLiteralDollarsInValue()}"
                >
                  Escape literal $ as $$
                </button>
              </div>`
            : html``
      }
      ${
        preview
          ? html`<div
              id="dollarTokenSegmentStrip"
              class="dollar-token-segment-strip"
              title="${preview.scopeSummary}"
            >
              ${segments.map(seg => {
                if (seg.kind === 'literal') {
                  return html`<span class="dollar-segment-literal"
                    >${seg.displayText}</span
                  >`;
                }
                if (seg.kind === 'expression-prefix') {
                  return html`<span
                    class="dollar-token-pill dollar-token-pill--runtime"
                    data-token-status="expression-prefix"
                    title="${seg.tooltip}"
                    >${seg.displayText}</span
                  >`;
                }
                if (seg.kind === 'escaped-dollar') {
                  return html`<span
                    class="dollar-token-pill dollar-token-pill--escaped"
                    data-token-status="escaped-dollar"
                    title="${seg.tooltip}"
                    >$$ → $</span
                  >`;
                }
                if (seg.kind === 'unclosed-dollar') {
                  return html`<span
                    class="dollar-token-pill dollar-token-pill--warning"
                    data-token-status="unclosed-dollar"
                    title="${seg.tooltip}"
                    >${seg.displayText}</span
                  >`;
                }
                return html`<span
                  class="dollar-token-pill dollar-token-pill--${seg.status}"
                  data-token="${seg.rawToken}"
                  data-token-status="${seg.status}"
                  title="${seg.tooltip}"
                >
                  <span class="dollar-token-pill-name">${seg.rawToken}</span>
                  <span class="dollar-token-pill-badge">${seg.badgeLabel}</span>
                </span>`;
              })}
              <span class="dollar-segment-arrow" aria-hidden="true">→</span>
              <span class="dollar-segment-resolved"
                >Resolves (${targetScope}):
                <strong>${preview.resolvedText}</strong></span
              >
            </div>`
          : html``
      }
    `;
  }

  _onScopeOptionPicked(event: CustomEvent<{ value?: string }>) {
    const picker = event.target as ComboBox | null;
    const token = event.detail?.value ?? picker?.value ?? '';
    if (!token) return;
    this.insertTokenIntoValue(token);
    if (picker) {
      picker.value = '';
    }
  }

  private hasDefaultScopedValue(): boolean {
    const sourceValues = this.allVariableValues?.length
      ? this.allVariableValues
      : this.variableValues;
    return Boolean(
      sourceValues?.some(
        pv =>
          pv.PropertyValueFilter === '' ||
          pv.PropertyValueFilter === undefined ||
          pv.PropertyValueFilter === null
      )
    );
  }

  public toggleDefaultScopeSelection() {
    if (this.selectedVariableScopes.includes('')) {
      this.selectedVariableScopes = this.selectedVariableScopes.filter(
        s => s !== ''
      );
    } else {
      this.selectedVariableScopes = ['', ...this.selectedVariableScopes];
    }
  }

  public queueCurrentEnvironmentScope() {
    const scope = this.newVariableScope.trim();
    if (!scope) return;
    if (!this.selectedVariableScopes.includes(scope)) {
      this.selectedVariableScopes = [...this.selectedVariableScopes, scope];
    }
    const combobox = this.shadowRoot?.querySelector(
      '#envScope'
    ) as unknown as ComboBox | null;
    this.newVariableScope = '';
    if (combobox) {
      combobox.value = '';
    }
    const fallbackScope =
      this.selectedVariableScopes.find(s => Boolean(s)) || '';
    this.loadScopeOptions(fallbackScope);
    this.draftPreviewTraces = new Map();
    void this.refreshDraftValuePreview();
  }

  public removeQueuedScope(scope: string) {
    this.selectedVariableScopes = this.selectedVariableScopes.filter(
      s => s !== scope
    );
    const activeScope =
      this.newVariableScope ||
      this.selectedVariableScopes.find(s => Boolean(s)) ||
      '';
    this.loadScopeOptions(activeScope);
    this.draftPreviewTraces = new Map();
    void this.refreshDraftValuePreview();
  }

  removeItem<T>(arr: Array<T>, value: T): Array<T> {
    const index = arr.indexOf(value);
    if (index > -1) {
      arr.splice(index, 1);
    }
    return arr;
  }

  private loadVariableValues() {
    if (this.variableName !== '') {
      const requestedVariable = this.variableName;
      const generation = ++this.variableValuesGeneration;
      this.loadingVariableValues = true;
      const api = new PropertyValuesApi(dorcApiConfiguration);
      api.propertyValuesGet({ propertyName: requestedVariable }).subscribe({
        next: (data: PropertyValueDto[]) => {
          if (
            generation !== this.variableValuesGeneration ||
            this.variableName !== requestedVariable
          ) {
            return;
          }
          this.setVariableValues(data);
        },
        error: (err: any) => {
          if (
            generation !== this.variableValuesGeneration ||
            this.variableName !== requestedVariable
          ) {
            return;
          }
          if (err.status !== 404) {
            this.errorAlert(err);
          }
          this.setVariableValues([]);
        },
        complete: () => console.log('done loading variable values')
      });
    }
  }

  async updateVariableSecure(event: Event) {
    // currentTarget, not target: the click originates on the light-DOM <input>
    // inside vaadin-checkbox, so `event.target` is that input and writing
    // `.checked` to it leaves the host — and the visible tick — unchanged.
    const checkbox = event.currentTarget as Checkbox;
    // Snapshot the variable name: it is reassigned by the selector combo, and
    // the PUT below runs after the confirmation. Reading it again would key the
    // request by whatever is selected then, not by the variable the user was
    // asked about.
    const variableName = this.variableName;
    const existingVariable = this.variables?.find(
      value => value.Name === variableName
    );

    if (existingVariable && variableName) {
      // Store the original state for proper reverting
      const originallySecured = existingVariable.Secure ?? false;

      let confirmMessage = '';

      if (!originallySecured) {
        confirmMessage = `Are you sure you want to mark variable "${variableName}" as secure?\n\nThis will automatically encrypt all existing variable values for this variable. This action cannot be undone.`;
      } else if (originallySecured) {
        confirmMessage = `Are you sure you want to mark variable "${variableName}" as non-secure?\n\nThis will not decrypt existing values, but new values will be stored in plaintext.`;
      }

      // preventDefault() is dropped: the dialog is awaited, so by the time this
      // runs the click has long since been dispatched and it does nothing.
      const revertCheckboxState = () => {
        checkbox.checked = originallySecured;
      };

      if (!(await confirmPrompt(confirmMessage))) {
        revertCheckboxState();
        return;
      }

      const updatedVariable: PropertyApiModel = {
        ...existingVariable,
        Secure: !originallySecured
      };

      const api = new PropertiesApi(dorcApiConfiguration);
      const requestBody = { [variableName]: updatedVariable };

      api.propertiesPut({ requestBody }).subscribe({
        next: (data: Response[]) => {
          if (data[0].Status === 'success') {
            defaultVariableResolutionClientCache.clear();
            // Update the local variable object
            existingVariable.Secure = !originallySecured;

            let message: string;
            if (!originallySecured) {
              message = `Variable "${variableName}" secured successfully. Existing variable values have been automatically encrypted.`;
            } else {
              message = `Variable "${variableName}" unsecured successfully.`;
            }

            Notification.show(message, {
              position: 'bottom-start',
              theme: 'success'
            });

            // Reload page data to reflect changes
            this.loadVariableValues();
          } else {
            revertCheckboxState();
            this.errorAlert([data[0]]);
          }
        },
        error: (err: any) => {
          revertCheckboxState();
          this.errorAlert(err);
        },
        complete: () => console.log('done updating variable security')
      });
    }
  }

  private setVariableValues(data: PropertyValueDto[]) {
    this.allVariableValues = data.sort((a, b) => {
      const aScope = a.PropertyValueFilter ?? '';
      const bScope = b.PropertyValueFilter ?? '';
      // Default (empty scope) values should appear first
      if (aScope === '' && bScope !== '') return -1;
      if (aScope !== '' && bScope === '') return 1;
      return aScope.localeCompare(bScope);
    });
    this.allVariableValues.forEach(pv => {
      pv.IsDuplicate =
        (this.allVariableValues?.filter(
          x => pv.PropertyValueFilter === x.PropertyValueFilter
        ).length ?? 0) > 1;
    });
    this.applyFilters();
    this.getEnvironments();
    this.loadingVariableValues = false;
  }

  private applyFilters() {
    if (!this.allVariableValues) {
      this.variableValues = undefined;
      return;
    }

    this.variableValues = this.allVariableValues.filter(pv => {
      const scopeMatch =
        !this.scopeFilterValue ||
        (pv.PropertyValueFilter?.toLowerCase().includes(
          this.scopeFilterValue.toLowerCase()
        ) ??
          false);
      const valueMatch =
        !this.valueFilterValue ||
        (pv.Value?.toLowerCase().includes(
          this.valueFilterValue.toLowerCase()
        ) ??
          false);
      return scopeMatch && valueMatch;
    });
  }

  private removeExistingScopesFromSelectable() {
    let envs: string[] = this.environments as string[];
    this.variableValues?.forEach(pv => {
      envs = this.removeItem(envs, pv.PropertyValueFilter ?? '');
    });
    this.filteredEnvironments = envs;
  }

  async updateVariableArray(event: Event) {
    const checkbox = event.currentTarget as Checkbox;
    const variableName = this.variableName;
    const existingVariable = this.variables?.find(
      value => value.Name === variableName
    );

    if (existingVariable && variableName) {
      const originallyArray = existingVariable.IsArray ?? false;
      const revertCheckboxState = () => {
        checkbox.checked = originallyArray;
        this.selectedVariableIsArray = originallyArray;
      };

      const confirmMessage = !originallyArray
        ? `Are you sure you want to mark variable "${variableName}" as an Array variable?\n\nValues for this variable will be stored as JSON arrays and passed to PowerShell scripts as string[].`
        : `Are you sure you want to mark variable "${variableName}" as a scalar (non-array) variable?`;

      if (!(await confirmPrompt(confirmMessage))) {
        revertCheckboxState();
        return;
      }

      const updatedVariable: PropertyApiModel = {
        ...existingVariable,
        IsArray: !originallyArray
      };

      const api = new PropertiesApi(dorcApiConfiguration);
      const requestBody = { [variableName]: updatedVariable };

      api.propertiesPut({ requestBody }).subscribe({
        next: (data: Response[]) => {
          if (data[0]?.Status === 'success') {
            defaultVariableResolutionClientCache.clear();
            existingVariable.IsArray = !originallyArray;
            this.selectedVariableIsArray = !originallyArray;
            checkbox.checked = !originallyArray;
            this.loadVariableValues();
            Notification.show(
              `Variable "${variableName}" updated to ${!originallyArray ? 'Array' : 'Scalar'} successfully.`,
              {
                position: 'bottom-start',
                theme: 'success'
              }
            );
          } else {
            revertCheckboxState();
            this.errorAlert([data[0]]);
          }
        },
        error: (err: any) => {
          revertCheckboxState();
          this.errorAlert(err);
        }
      });
    }
  }

  private getNewVariableValueInputText(): string {
    const input = this.shadowRoot?.querySelector('#newVariableValue') as
      (TextField & { _inputElementValue?: string }) | null;
    const value = input?.value || input?._inputElementValue || '';
    return value.trim();
  }

  private clearNewVariableValueInput(): void {
    const input = this.shadowRoot?.querySelector('#newVariableValue') as
      | (TextField & {
          _inputElementValue?: string;
          _lastCustomValue?: string;
        })
      | null;
    if (input) {
      input.value = '';
      input._inputElementValue = '';
      delete input._lastCustomValue;
    }
    this.draftNewVariableValue = '';
    this.draftPreviewTraces = new Map();
    this.valueSelectionStart = null;
    this.valueSelectionEnd = null;
  }

  _addArrayItemClick() {
    const raw = this.getNewVariableValueInputText();
    if (!raw) {
      return;
    }

    const parsed = PageVariables.tryParseJsonArray(raw);
    if (parsed) {
      this.newArrayItems = [...this.newArrayItems, ...parsed];
    } else {
      this.newArrayItems = [...this.newArrayItems, raw];
    }

    this.clearNewVariableValueInput();
  }

  _removeStagedArrayItem(index: number) {
    this.newArrayItems = this.newArrayItems.filter((_, idx) => idx !== index);
  }

  private static tryParseJsonArray(raw: string): string[] | null {
    if (!raw.startsWith('[')) {
      return null;
    }
    try {
      const parsed = JSON.parse(raw);
      if (Array.isArray(parsed)) {
        return parsed.map(item => String(item ?? ''));
      }
    } catch {
      // Not a JSON array
    }
    return null;
  }

  _addVariableValueClick() {
    if (this.addingVariableValue) return;
    const textField = this.shadowRoot?.querySelector('#newVariableValue') as
      (TextField & { _inputElementValue?: string }) | null;
    const api = new PropertyValuesApi(dorcApiConfiguration);
    const existingVariable = this.variables?.find(
      value => value.Name === this.variableName
    );
    if (existingVariable) {
      this.addingVariableValue = true;
      const targetScopes = Array.from(
        new Set(
          this.selectedVariableScopes.length > 0
            ? [
                ...this.selectedVariableScopes,
                ...(this.newVariableScope ? [this.newVariableScope] : [])
              ]
            : [this.newVariableScope]
        )
      );

      const submittedRawValue =
        textField?.value || textField?._inputElementValue || '';
      const rawInput = submittedRawValue.trim();
      let valueToSave = rawInput;
      const combinedItems = [...this.newArrayItems];

      if (existingVariable.IsArray) {
        if (rawInput !== '') {
          const parsedInput = PageVariables.tryParseJsonArray(rawInput);
          if (parsedInput) {
            combinedItems.push(...parsedInput);
          } else {
            combinedItems.push(rawInput);
          }
        }
        valueToSave = JSON.stringify(combinedItems);
      }

      if (targetScopes.includes('') && this.hasDefaultScopedValue()) {
        const existingDefaultValue = (
          this.allVariableValues?.length
            ? this.allVariableValues
            : this.variableValues
        )?.find(
          pv =>
            pv.PropertyValueFilter === '' ||
            pv.PropertyValueFilter === undefined ||
            pv.PropertyValueFilter === null
        );
        if (
          targetScopes.length === 1 &&
          existingDefaultValue &&
          existingVariable.IsArray &&
          !existingVariable.Secure &&
          combinedItems.length > 0
        ) {
          const existingItems = VariableValueControls.parseArrayItems(
            existingDefaultValue.Value
          );
          const updatedDefaultDto: PropertyValueDto = {
            ...existingDefaultValue,
            Property: existingVariable,
            Value: JSON.stringify([...existingItems, ...combinedItems]),
            PropertyValueFilter: undefined
          };
          api
            .propertyValuesPut({
              propertyValueDto: [updatedDefaultDto]
            })
            .subscribe({
              next: (value: Response[]) => {
                if (value[0].Status === 'success') {
                  defaultVariableResolutionClientCache.clear();
                  this.clearNewVariableValueInput();
                  this.newArrayItems = [];
                  this.loadVariableValues();
                } else {
                  this.errorAlert(value);
                }
                this.addingVariableValue = false;
              },
              error: (err: any) => {
                this.addingVariableValue = false;
                this.errorAlert(err);
              }
            });
          return;
        }
        const notification = new ErrorNotification();
        notification.setAttribute(
          'errorMessage',
          'This variable already contains a default scoped value!'
        );
        this.shadowRoot?.appendChild(notification);
        notification.open();
        this.addingVariableValue = false;
        return;
      }

      const submittedVariableName = this.variableName;
      const submittedGeneration = ++this.addValueGeneration;
      const dtos: PropertyValueDto[] = targetScopes.map(scope => ({
        Property: existingVariable,
        Value: valueToSave,
        PropertyValueFilter: scope === '' ? undefined : scope
      }));

      api
        .propertyValuesPost({
          propertyValueDto: dtos
        })
        .subscribe({
          next: (value: Response[]) => {
            const succeededScopes = new Set<string>();
            const failedResponses: Response[] = [];

            value.forEach((repValue: Response, idx: number) => {
              const scopeKey = targetScopes[idx] ?? '';
              if (repValue.Status === 'success') {
                console.log(repValue.Status);
                succeededScopes.add(scopeKey);
                if (
                  this.variableName === submittedVariableName &&
                  this.addValueGeneration === submittedGeneration
                ) {
                  const pv = repValue.Item as PropertyValueDto | undefined;
                  const envToRemove = pv?.PropertyValueFilter ?? scopeKey;
                  const findIndex = this.filteredEnvironments?.findIndex(
                    env => env === envToRemove
                  );
                  if (findIndex !== undefined && findIndex >= 0) {
                    this.filteredEnvironments?.splice(findIndex, 1);
                  }
                }
              } else {
                failedResponses.push(repValue);
              }
            });

            if (
              this.variableName === submittedVariableName &&
              this.addValueGeneration === submittedGeneration
            ) {
              if (succeededScopes.size > 0) {
                defaultVariableResolutionClientCache.clear();
                if (this.filteredEnvironments) {
                  this.filteredEnvironments.sort();
                  this.filteredEnvironments = JSON.parse(
                    JSON.stringify(this.filteredEnvironments)
                  );
                }
                this.selectedVariableScopes =
                  this.selectedVariableScopes.filter(
                    s => !succeededScopes.has(s)
                  );
                if (succeededScopes.has(this.newVariableScope.trim())) {
                  const combobox = this.shadowRoot?.querySelector(
                    '#envScope'
                  ) as unknown as ComboBox;
                  if (combobox) combobox.value = '';
                  this.newVariableScope = '';
                }
                this.loadVariableValues();
              }

              if (failedResponses.length === 0) {
                if (
                  textField &&
                  (textField.value || textField._inputElementValue || '') ===
                    submittedRawValue
                ) {
                  this.clearNewVariableValueInput();
                }
                this.newArrayItems = [];
                this.draftNewVariableValue = '';
                this.draftPreviewTraces = new Map();
                this.valueSelectionStart = null;
                this.valueSelectionEnd = null;
              }
              if (failedResponses.length > 0) {
                this.errorAlert(failedResponses);
              }
              this.addingVariableValue = false;
            }
          },
          error: (err: any) => {
            if (
              this.variableName === submittedVariableName &&
              this.addValueGeneration === submittedGeneration
            ) {
              this.addingVariableValue = false;
              this.errorAlert(err);
            }
          },
          complete: () => console.log('done adding variable value')
        });
    }
  }

  variableValueDeleted(e: CustomEvent) {
    if (e.detail.data) {
      const data = e.detail.data as Response[];
      if (data[0].Status === 'success') {
        defaultVariableResolutionClientCache.clear();
        const pv = data[0].Item as PropertyValueDto;
        if (pv.PropertyValueFilter !== undefined) {
          this.filteredEnvironments?.push(pv.PropertyValueFilter ?? '');
          this.filteredEnvironments?.sort();
          this.filteredEnvironments = JSON.parse(
            JSON.stringify(this.filteredEnvironments)
          );
        }
        this.loadVariableValues();
      } else {
        this.errorAlert(data);
      }
    }
  }

  variableValueControlsRenderer = (item: VariableValueDtoExtended) => {
    let dup = '';
    if (item.IsDuplicate) {
      dup = 'WARNING: duplicate value located!';
    }

    return html`<variable-value-controls
      .value="${item}"
      .editing="${item.Id === this._editingValueId}"
      .additionalInformation="${dup}"
    >
    </variable-value-controls>`;
  };

  errorAlert(errs: Response[] | any) {
    console.error(errs);

    if (Array.isArray(errs)) {
      errs.forEach(element => {
        const msg = this.processError(element);
        if (msg !== '') {
          const notification = new ErrorNotification();
          notification.setAttribute('errorMessage', msg);
          this.shadowRoot?.appendChild(notification);
          notification.open();
        }
      });
      return;
    }

    const msg = retrieveErrorMessage(errs, 'An unexpected error occurred.');
    if (msg !== '') {
      const notification = new ErrorNotification();
      notification.setAttribute('errorMessage', msg);
      this.shadowRoot?.appendChild(notification);
      notification.open();
    }
  }

  processError(element: Response): string {
    let msg = '';
    const scope = element.Item as PropertyValueDto;
    if (element.Status !== 'success') {
      if (scope.Id !== undefined) {
        let isDefault = false;
        if (
          scope.PropertyValueFilter === '' ||
          scope.PropertyValueFilter === undefined ||
          scope.PropertyValueFilter === null
        ) {
          isDefault = true;
        }
        const scopeStr = isDefault ? 'default' : scope.PropertyValueFilter;
        if (scope.Property != undefined) {
          msg = `${scope.Property?.Name} - Scope '${scopeStr}' - ${element.Status}`;
        } else {
          msg = `${element.Status}`;
        }
      } else {
        msg = `${element.Item} - ${element.Status}`;
      }
    }
    return msg;
  }
}
