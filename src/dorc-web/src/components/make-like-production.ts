import { columnBodyRenderer } from '@vaadin/grid/lit';
import { css, LitElement, PropertyValues } from 'lit';
import '@vaadin/checkbox';
import '@vaadin/button';
import '@vaadin/combo-box';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import {
  BundledRequestsApi,
  BundledRequestsApiModel,
  MakeLikeProdApi,
  PropertiesApi,
  PropertyApiModel,
  PropertyResolutionTraceApiModel,
  PropertyValueScopeOptionApiModel,
  PropertyValuesApi,
  RequestProperty
} from '../apis/dorc-api';
import { ComboBox } from '@vaadin/combo-box';
import { TextField } from '@vaadin/text-field';
import '@vaadin/icon';
import '../icons/dorc-icons.js';
import './deploy/variable-override-controls';
import type { MakeLikeProductionDialog } from './make-like-production-dialog.ts';
import '@vaadin/details';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/vertical-layout';
import '@vaadin/text-field';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import { defaultVariableResolutionClientCache } from '../variable-resolution/variable-resolution-client-cache';
import { parseVariableTokens } from '../variable-resolution/variable-token-parser';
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

@customElement('make-like-production')
export class MakeLikeProduction extends LitElement {
  get mappedProjects(): string[] | undefined {
    return this._mappedProjects;
  }

  @property({ type: Array })
  set mappedProjects(value: string[] | undefined) {
    this._mappedProjects = value;

    const api = new BundledRequestsApi(dorcApiConfiguration);
    api.bundledRequestsGet({ projectNames: this._mappedProjects }).subscribe({
      next: (data: BundledRequestsApiModel[]) => {
        this.bundleRequests = data;

        const unique = [...new Set(data.map(item => item.BundleName))];

        this.setBundleNames(unique);
      },
      error: (err: any) => console.error(err),
      complete: () => console.log('done loading bundles')
    });
  }

  private bundleRequests!: BundledRequestsApiModel[];
  @property({ type: Array }) dataBackups: string[] | undefined;

  @property({ type: Array }) bundledRequests:
    (string | null | undefined)[] | undefined;

  private _mappedProjects: string[] | undefined;

  @state() private selectedDataBackup = '';

  @state() private selectedBundleName = '';

  @property({ type: Array }) variableOverrides: RequestProperty[] = [];

  @property({ type: Array }) variables: PropertyApiModel[] | undefined;

  @property({ type: Object }) dialog: MakeLikeProductionDialog | undefined;

  @property({ type: String }) targetEnv: string | undefined;

  private _resetVersion = 0;

  @property({ type: Number })
  get resetVersion(): number {
    return this._resetVersion;
  }

  set resetVersion(value: number) {
    if (value === this._resetVersion) {
      return;
    }

    this._resetVersion = value;
    this.reset();
  }

  @state() private variableName = '';

  @state() private variableValue = '';

  @state()
  public variableValueScopeOptions: PropertyValueScopeOptionApiModel[] = [];

  @state() private tokenPopoverOpen = false;

  @state() private tokenExplorerMode = false;

  @state() private inlineDollarQuery = '';

  @state() private tokenExplorerSearchQuery = '';

  @state() private activeTokenCompletionIndex = -1;

  @state()
  private draftPreviewTraces: Map<string, PropertyResolutionTraceApiModel> =
    new Map();

  private valueSelectionStart: number | null = null;
  private valueSelectionEnd: number | null = null;
  private draftPreviewGeneration = 0;
  private scopeOptionsGeneration = 0;
  private lastLoadedScopeOptionsEnv = '__uninitialized__';
  private dataBackupsRequestVersion = 0;

  static get styles() {
    return css`
      :host {
        display: block;
        width: 100%;
      }

      .mlp-layout {
        display: flex;
        align-items: stretch;
        gap: var(--lumo-space-l);
        width: 100%;
      }

      .mlp-form-column {
        flex: 1 1 600px;
        max-width: 640px;
        min-width: 0;
        display: flex;
        flex-direction: column;
        gap: var(--lumo-space-s);
      }

      .mlp-mascot-pane {
        flex: 1 1 260px;
        display: flex;
        align-items: center;
        justify-content: center;
        min-height: 230px;
        padding: var(--lumo-space-s);
      }

      .mlp-mascot {
        height: 220px;
        max-width: 100%;
        width: auto;
        object-fit: contain;
        flex-shrink: 0;
      }

      @media (max-width: 768px) {
        .mlp-layout {
          flex-direction: column;
        }

        .mlp-mascot-pane {
          display: none;
        }
      }

      .block {
        display: flex;
        align-items: center;
        justify-content: center;
        width: 100%;
      }

      .loader {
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
      .override-input-row {
        display: flex;
        flex-wrap: wrap;
        align-items: flex-start;
        gap: 12px;
        width: 100%;
      }
      .override-variable-combo {
        flex: 1 1 220px;
        max-width: 280px;
        min-width: 200px;
      }
      .override-value-col {
        flex: 1 1 260px;
        min-width: 240px;
        display: flex;
        flex-direction: column;
      }
      .override-value-stack {
        position: relative;
        display: flex;
        flex-direction: column;
        width: 100%;
      }
      .override-value-stack vaadin-text-field {
        width: 100%;
        padding: 0;
        margin: 0;
      }
      .override-variable-combo {
        padding: 0;
        margin: 0;
      }
      .override-action-col {
        display: flex;
        align-items: center;
        margin-top: 1.125rem;
        min-height: var(--lumo-size-m, 2.25rem);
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
        max-height: 300px;
        display: flex;
        flex-direction: column;
        background: var(--lumo-base-color, #ffffff);
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.35));
        border-radius: 8px;
        box-shadow: 0 8px 24px rgba(0, 0, 0, 0.18);
        overflow: hidden;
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
      .token-popover-close-btn {
        border: none;
        background: transparent;
        color: inherit;
        cursor: pointer;
        padding: 0 2px;
        font-size: 0.85rem;
        line-height: 1;
      }
      .token-intellisense-list {
        overflow-y: auto;
        max-height: 240px;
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
      <div class="mlp-layout">
        <div class="mlp-form-column">
          <div>
            <vaadin-combo-box
              label="Bundle Request"
              class="block"
              .items="${this.bundledRequests}"
              .itemValuePath=""
              .value="${this.selectedBundleName}"
              style="width: 100%; max-width: 600px"
              @value-changed="${this._dataSourceBundleNameChanged}"
            ></vaadin-combo-box>
            <vaadin-combo-box
              label="Data Source"
              class="block"
              .items="${this.dataBackups}"
              .value="${this.selectedDataBackup}"
              style="width: 100%; max-width: 600px"
              @value-changed="${this._dataSourceDataBackupChanged}"
            ></vaadin-combo-box>
          </div>
          <vaadin-details
            closed
            summary="Variable Overrides (Optional)"
            style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); width: 100%"
          >
            <vaadin-vertical-layout style="align-items: stretch">
              <div class="override-input-row">
                <vaadin-combo-box
                  id="override-variable-combo"
                  class="override-variable-combo"
                  label="Variable"
                  @value-changed="${this._varNameValueChanged}"
                  .items="${this.variables}"
                  placeholder="Select Variable"
                  clear-button-visible
                  item-label-path="Name"
                  item-value-path="Name"
                  .value="${this.variableName}"
                ></vaadin-combo-box>
                <div class="override-value-col">
                  <div class="override-value-stack">
                    <vaadin-text-field
                      id="override-variable-value"
                      required
                      clear-button-visible
                      label="Override Value"
                      placeholder="Variable Value (type $ or Ctrl+Space for tokens)"
                      helper-text="Use $VariableName$ for references; $$ escapes a literal $"
                      .value="${this.variableValue}"
                      @keydown="${this._onOverrideValueKeyDown}"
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
                        this.handleOverrideValueInput(target);
                      }}"
                      @value-changed="${this._varValueChanged}"
                    >
                      <button
                        type="button"
                        id="exploreDollarTokensBtn"
                        slot="suffix"
                        class="token-explorer-suffix-btn"
                        title="Explore $ tokens (or type $ / Ctrl+Space)"
                        aria-label="Explore $ tokens (or type $ / Ctrl+Space)"
                        ?disabled="${this.isSelectedVariableSecure()}"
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
                  ${this.renderOverrideValueHint()}
                </div>
                <div class="override-action-col">
                  <vaadin-button
                    @click="${this.AddOverrideVariable}"
                    style="width: 96px"
                    theme="primary"
                    >Add
                  </vaadin-button>
                </div>
              </div>
              <vaadin-grid
                id="grid"
                .items="${this.variableOverrides}"
                column-reordering-allowed
                multi-sort
                style="height: 200px"
                theme="compact row-stripes no-row-borders no-border"
              >
                <vaadin-grid-sort-column
                  header="Variable Name"
                  path="PropertyName"
                  width="300px"
                  flex-grow="0"
                  resizable
                ></vaadin-grid-sort-column>
                <vaadin-grid-sort-column
                  header="Variable Value"
                  path="PropertyValue"
                  flex-grow="0"
                  width="300px"
                  resizable
                ></vaadin-grid-sort-column>
                <vaadin-grid-column
                  ${columnBodyRenderer(this._boundVarOverridesButtonsRenderer, [])}
                  resizable
                ></vaadin-grid-column>
              </vaadin-grid>
            </vaadin-vertical-layout>
          </vaadin-details>
        </div>
        <div class="mlp-mascot-pane">
          <img
            class="mlp-mascot"
            src="/modern-dorc-clone.webp"
            alt="Make Like Production"
          />
        </div>
      </div>
    `;
  }

  constructor() {
    super();

    const api = new PropertiesApi(dorcApiConfiguration);
    api.propertiesGet().subscribe({
      next: (data: PropertyApiModel[]) => {
        this.variables = data;
      },
      error: (err: any) => console.error(err),
      complete: () => console.log('done loading variables')
    });
  }

  protected firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);
    this.loadScopeOptions(this.effectiveTargetEnv);
  }

  protected updated(changedProperties: PropertyValues) {
    super.updated(changedProperties);
    if (changedProperties.has('targetEnv') || changedProperties.has('dialog')) {
      this.loadScopeOptions(this.effectiveTargetEnv);
      void this.refreshDraftValuePreview();
    }
  }

  private get effectiveTargetEnv(): string {
    return (this.targetEnv ?? this.dialog?.targetEnv ?? '').trim();
  }

  public reset() {
    this.dataBackupsRequestVersion++;
    this.selectedDataBackup = '';
    this.selectedBundleName = '';
    this.dataBackups = undefined;
    this.variableOverrides = [];
    this.variableName = '';
    this.variableValue = '';
    this.closeTokenPopover();
    this.draftPreviewTraces = new Map();
  }

  _varNameValueChanged(data: any) {
    if (data) {
      const combo = data.target as ComboBox;
      this.variableName = combo.value;
      if (this.isSelectedVariableSecure()) {
        this.closeTokenPopover();
        this.draftPreviewTraces = new Map();
      } else {
        void this.refreshDraftValuePreview();
      }
    }
  }

  private _varValueChanged(data: any) {
    if (data) {
      const field = data.target as TextField | undefined;
      const nextVal =
        (data as CustomEvent<{ value?: string }>).detail?.value ??
        (field?.value as string) ??
        '';
      if (nextVal !== this.variableValue) {
        this.variableValue = nextVal;
        this.updateInlineDollarTriggerFromValue(nextVal, nextVal.length);
        void this.refreshDraftValuePreview();
      }
    }
  }

  public isSelectedVariableSecure(): boolean {
    const existingVariable = this.variables?.find(
      value => value.Name === this.variableName
    );
    return Boolean(existingVariable?.Secure);
  }

  public loadScopeOptions(scope: string) {
    const normalizedScope = (scope ?? '').trim();
    if (this.lastLoadedScopeOptionsEnv === normalizedScope) {
      return;
    }
    this.lastLoadedScopeOptionsEnv = normalizedScope;
    const generation = ++this.scopeOptionsGeneration;
    this.variableValueScopeOptions = [];

    const api = new PropertyValuesApi(dorcApiConfiguration);
    api
      .propertyValuesScopeOptionsGet({
        propertyValueScope: normalizedScope || undefined
      })
      .subscribe({
        next: (value: PropertyValueScopeOptionApiModel[]) => {
          if (generation !== this.scopeOptionsGeneration) return;
          this.variableValueScopeOptions = [...(value ?? [])].sort((a, b) =>
            String(a.ValueOption).localeCompare(String(b.ValueOption))
          );
        },
        error: () => {
          if (generation !== this.scopeOptionsGeneration) return;
          this.variableValueScopeOptions = [];
        }
      });
  }

  public async refreshDraftValuePreview() {
    const generation = ++this.draftPreviewGeneration;
    if (this.isSelectedVariableSecure() || !this.variableValue) {
      this.draftPreviewTraces = new Map();
      return;
    }
    const referenced = parseVariableTokens(this.variableValue, 'standard')
      .filter(
        (t): t is Extract<typeof t, { kind: 'variable' }> =>
          t.kind === 'variable'
      )
      .map(t => t.variableName);
    if (referenced.length === 0) {
      this.draftPreviewTraces = new Map();
      return;
    }
    const targetScope = this.effectiveTargetEnv || undefined;
    try {
      const traces =
        await defaultVariableResolutionClientCache.resolveVariables(
          {
            environmentName: targetScope,
            requestOverrides: this.variableOverrides,
            locationKind: 'deploy-request'
          },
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
      current === this.variableValue &&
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

  private handleOverrideValueInput(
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
    this.variableValue = nextVal;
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
      '#override-variable-value'
    ) as unknown as (TextField & { inputElement?: HTMLInputElement }) | null;
    const { start } = this.readCaretPosition(textField);
    const current = textField?.value ?? this.variableValue;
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

  private _onOverrideValueKeyDown = (e: KeyboardEvent) => {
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
      '#override-variable-value'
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
    this.variableValue = textField.value;
    void this.refreshDraftValuePreview();
  }

  public escapeLiteralDollarsInValue() {
    if (this.isSelectedVariableSecure()) return;
    const textField = this.shadowRoot?.querySelector(
      '#override-variable-value'
    ) as unknown as TextField | null;
    const inspection = inspectUnescapedDollars(
      textField?.value ?? this.variableValue
    );
    if (textField) {
      textField.value = inspection.escapedSuggestion;
    }
    this.variableValue = inspection.escapedSuggestion;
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
                    @keydown="${this._onOverrideValueKeyDown}"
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
            class="token-popover-close-btn"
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

  public renderOverrideValueHint() {
    if (this.isSelectedVariableSecure()) return html``;
    const inspection = inspectUnescapedDollars(this.variableValue);
    const targetScope = this.effectiveTargetEnv || 'Default';
    const effectiveTraces = synthesizeScopePreviewTraces(
      this.draftPreviewTraces,
      this.variableValueScopeOptions,
      this.variables,
      targetScope
    );
    const preview = evaluateDollarValuePreview(
      this.variableValue,
      effectiveTraces,
      targetScope
    );
    const segments = preview
      ? segmentizeDollarValueWithTraces(this.variableValue, effectiveTraces)
      : [];

    return html`
      ${
        inspection.hasBraceSyntax
          ? html`<div class="dollar-lint-banner" role="status">
              <span
                >Variable overrides use <code>$VariableName$</code> rather than
                <code>\${VariableName}</code>.</span
              >
              <button
                type="button"
                id="convertBraceBtn"
                class="dollar-lint-btn"
                @click="${() => {
                  const textField = this.shadowRoot?.querySelector(
                    '#override-variable-value'
                  ) as unknown as TextField | null;
                  if (textField) {
                    textField.value = inspection.braceConvertedSuggestion;
                  }
                  this.variableValue = inspection.braceConvertedSuggestion;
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

  private AddOverrideVariable() {
    const find = this.variables?.find(
      value => value.Name === this.variableName
    );

    if (find === undefined) {
      alert('Please select a variable from the list!');
      return;
    }

    if (this.variableValue === '') {
      alert('The variable must contain a value!');
      return;
    }

    const variable: RequestProperty = {
      PropertyName: find.Name,
      PropertyValue: this.variableValue,
      IsSensitive: Boolean(find.Secure)
    };
    this.variableOverrides.push(variable);
    this.variableOverrides = JSON.parse(JSON.stringify(this.variableOverrides));

    this.dialog?.variableAdded(variable);
  }

  _boundVarOverridesButtonsRenderer(item: RequestProperty) {
    const variableOverride = item as RequestProperty;

    return html` <variable-override-controls
      .variableOverride="${variableOverride}"
      @variable-override-removed="${(e: CustomEvent) => {
        this.RemoveOverrideVariable(e.detail.variableOverride);
      }}"
    ></variable-override-controls>`;
  }

  private RemoveOverrideVariable(variableOverride: RequestProperty) {
    this.variableOverrides = this.variableOverrides.filter(
      val => val.PropertyName != variableOverride.PropertyName
    );
    this.variableOverrides = JSON.parse(JSON.stringify(this.variableOverrides));
    this.dialog?.variableRemoved(variableOverride);
  }

  _dataSourceDataBackupChanged(data: CustomEvent) {
    this.selectedDataBackup = data.detail.value;

    this.dialog?.backupChanged(this.selectedDataBackup);
  }

  _dataSourceBundleNameChanged(data: CustomEvent) {
    this.isLoading();
    this.selectedBundleName = data.detail.value;
    this.selectedDataBackup = '';
    this.dataBackups = undefined;
    this.dialog?.backupChanged(undefined);
    const selectedBundleName = this.selectedBundleName;
    const requestVersion = ++this.dataBackupsRequestVersion;

    const selectedBundleReqs =
      this.bundleRequests?.filter(b => b.BundleName === selectedBundleName) ??
      [];

    if (selectedBundleReqs.length === 0) {
      this.dialog?.bundleChanged(undefined);
      this.isntLoading();
      return;
    }

    const projectId: number = selectedBundleReqs[0].ProjectId ?? 0;

    const api = new MakeLikeProdApi(dorcApiConfiguration);
    api.makeLikeProdDataBackupsGet({ projectId: projectId }).subscribe({
      next: (data: string[]) => {
        if (
          requestVersion !== this.dataBackupsRequestVersion ||
          selectedBundleName !== this.selectedBundleName
        ) {
          return;
        }
        this.setDataBackups(data);
      },
      error: (err: any) => {
        if (requestVersion === this.dataBackupsRequestVersion) {
          this.isntLoading();
        }
        console.error(err);
      },
      complete: () => {
        if (requestVersion === this.dataBackupsRequestVersion) {
          this.isntLoading();
        }
        console.log('done loading data backups');
      }
    });

    this.dialog?.bundleChanged(selectedBundleName);
  }

  isLoading() {
    this.dialog?.mlpIsLoading();
  }

  isntLoading() {
    this.dialog?.mlpIsntLoading();
  }

  private setBundleNames(data: (string | null | undefined)[]) {
    this.bundledRequests = data;
  }

  private setDataBackups(data: string[]) {
    this.dataBackups = data;

    this.isntLoading();
  }
}
