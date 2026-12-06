import { confirmPrompt } from '../confirm-prompt';
import '@vaadin/button';
import '@vaadin/icon';
import '@vaadin/password-field';
import { TextField } from '@vaadin/text-field';
import { css, LitElement } from 'lit';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { live } from 'lit/directives/live.js';
import { styleMap } from 'lit/directives/style-map.js';
import { PropertyValuesApi } from '../../apis/dorc-api';
import type {
  PropertyUsageReferenceApiModel,
  PropertyUsageResponseApiModel,
  PropertyValueDto
} from '../../apis/dorc-api';
import { Response } from '../../apis/dorc-api';
import '../../icons/dorc-icons.js';
import { Notification } from '@vaadin/notification';
import '@vaadin/text-field';
import '@vaadin/tooltip';
import { appConfig } from '../../app-config';
import { dorcApiConfiguration } from '../../services/dorc-api-configuration';
import { defaultVariableResolutionClientCache } from '../../variable-resolution/variable-resolution-client-cache';
import { inspectUnescapedDollars } from '../../variable-resolution/resolution-presentation';

export type VariableUsageReference = PropertyUsageReferenceApiModel;

@customElement('variable-value-controls')
export class VariableValueControls extends LitElement {
  @property({ type: Object })
  value!: PropertyValueDto;

  @property({ type: Boolean }) editing = false;

  @property({ type: String }) additionalInformation = '';

  private _originalValueBeforeEdit: string | null | undefined;

  private _originalValueId: number | undefined;

  private _hasEditedValue = false;

  private _whereUsedReferences: VariableUsageReference[] | null = null;

  private _whereUsedIsComplete = true;

  private _whereUsedLoading = false;

  private _whereUsedForVariableName: string | undefined;

  private _whereUsedForValueId: number | undefined;

  private _whereUsedGeneration = 0;

  static get styles() {
    return css`
      :host {
        display: flex;
        align-items: center;
        flex-wrap: nowrap;
        gap: 6px;
        width: 100%;
        padding-block: 2px;
      }
      vaadin-text-field,
      vaadin-password-field {
        flex: 1;
        min-width: 0;
        --lumo-text-field-size: var(--lumo-size-s, 30px);
      }
      vaadin-text-field::part(value) {
        font-family: var(--lumo-font-family-monospace, monospace);
        font-size: var(--lumo-font-size-xs);
      }
      vaadin-text-field[readonly]::part(input-field),
      vaadin-password-field[readonly]::part(input-field) {
        background-color: transparent;
        border: 1px solid transparent;
      }
      vaadin-text-field:not([readonly])::part(input-field),
      vaadin-password-field:not([readonly])::part(input-field) {
        border: 1px solid var(--dorc-icon-interactive, var(--dorc-link-color));
      }
      vaadin-button {
        padding: 0px;
        margin: 0px;
        flex: 0 0 auto;
      }
      vaadin-button:disabled,
      vaadin-button[disabled] {
        opacity: 0.38;
        background-color: transparent;
      }
      .where-used-badge {
        display: inline-flex;
        align-items: center;
        gap: 4px;
        max-width: 260px;
        padding: 2px 8px;
        border-radius: 999px;
        font-size: var(--lumo-font-size-xxs, 11px);
        line-height: 1.3;
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
        background: var(--lumo-contrast-10pct, rgba(0, 0, 0, 0.06));
        color: var(--dorc-text-primary, inherit);
        border: 1px solid var(--dorc-border-color, rgba(0, 0, 0, 0.15));
        flex: 0 0 auto;
      }
      .where-used-badge.has-dependents {
        background: var(--lumo-primary-color-10pct, rgba(25, 118, 210, 0.12));
        color: var(--dorc-link-color, #1565c0);
        border-color: var(--dorc-link-color, #1565c0);
      }
      .array-type-badge {
        display: inline-block;
        padding: 1px 6px;
        border-radius: 4px;
        font-size: var(--lumo-font-size-xxs);
        font-weight: 600;
        background-color: var(--lumo-primary-color-10pct);
        color: var(--dorc-link-color);
        flex: 0 0 auto;
      }
      .array-chips-preview,
      .array-items-editor {
        display: inline-flex;
        flex-wrap: wrap;
        align-items: center;
        gap: 4px;
        max-width: 60%;
      }
      .array-item-chip {
        display: inline-flex;
        align-items: center;
        gap: 3px;
        padding: 1px 7px;
        border-radius: 10px;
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
    `;
  }

  protected override willUpdate(changedProperties: Map<string, unknown>) {
    if (changedProperties.has('value')) {
      const currentName = this.value?.Property?.Name ?? undefined;
      const currentId = this.value?.Id;
      if (
        this._whereUsedForVariableName !== currentName ||
        this._whereUsedForValueId !== currentId
      ) {
        this._whereUsedReferences = null;
        this._whereUsedIsComplete = true;
        this._whereUsedLoading = false;
        this._whereUsedForVariableName = currentName;
        this._whereUsedForValueId = currentId;
        this._hasEditedValue = false;
      }
    }
    if (changedProperties.has('editing') && !this.editing) {
      this._hasEditedValue = false;
    }
  }

  protected override updated(changedProperties: Map<string, unknown>) {
    if (
      (changedProperties.has('editing') && !this.editing) ||
      (changedProperties.has('value') && !this.editing)
    ) {
      if (this.value?.Property?.Secure) {
        const textField = this.shadowRoot?.querySelector(
          `#propValue${this.value?.Id}`
        ) as unknown as TextField | null;
        if (textField && textField.value !== 'Ex@mplePassw0rd') {
          textField.value = 'Ex@mplePassw0rd';
        }
      }
    }
  }

  static parseArrayItems(raw: string | null | undefined): string[] {
    if (!raw) return [];
    const trimmed = raw.trim();
    if (!trimmed) return [];
    if (trimmed.startsWith('[')) {
      try {
        const parsed = JSON.parse(trimmed);
        if (Array.isArray(parsed)) {
          return parsed.map(item => String(item ?? ''));
        }
      } catch {
        // Fallback to single item below
      }
    }
    return [trimmed];
  }

  render() {
    const editStyles = {
      color: this.value.UserEditable
        ? 'var(--dorc-link-color)'
        : 'var(--dorc-text-secondary)'
    };
    const deleteStyles = {
      color: this.value.UserEditable
        ? 'var(--dorc-error-color)'
        : 'var(--dorc-text-secondary)'
    };
    const isArray = Boolean(this.value?.Property?.IsArray);
    const arrayItems = isArray
      ? VariableValueControls.parseArrayItems(this.value?.Value)
      : [];
    return html`
      ${
        isArray
          ? html`<span class="array-type-badge" title="Array variable"
              >[Array]</span
            >`
          : html``
      }
      ${
        isArray && !this.value?.Property?.Secure && !this.editing && arrayItems.length > 0
          ? html`<div class="array-chips-preview">
              ${arrayItems.map(
                item => html`<span class="array-item-chip">${item}</span>`
              )}
            </div>`
          : html``
      }
      ${
        isArray && this.editing
          ? html`<div class="array-items-editor">
              ${arrayItems.map(
                (item, idx) => html`
                  <span class="array-item-chip">
                    <span class="array-item-text"
                      >${this.value?.Property?.Secure ? '••••••' : item}</span
                    >
                    <button
                      type="button"
                      class="remove-array-item-btn"
                      aria-label="Remove item ${this.value?.Property?.Secure ? idx + 1 : item}"
                      @click="${() => this._removeArrayItem(idx)}"
                    >
                      ×
                    </button>
                  </span>
                `
              )}
              ${this.value?.Property?.Secure
                ? html`<vaadin-password-field
                    id="${`addArrayItemInput${this.value?.Id}`}"
                    placeholder="New item..."
                    reveal-button-hidden
                    theme="small"
                    style="max-width: 140px; padding: 0px;"
                    @value-changed="${(e: CustomEvent) => {
                      if (e.detail?.value) {
                        this._hasEditedValue = true;
                        this.requestUpdate();
                      }
                    }}"
                    @keydown="${(e: KeyboardEvent) => {
                      if (e.key === 'Enter') {
                        e.preventDefault();
                        this._appendArrayItem();
                      }
                    }}"
                  ></vaadin-password-field>`
                : html`<vaadin-text-field
                    id="${`addArrayItemInput${this.value?.Id}`}"
                    placeholder="New item..."
                    theme="small"
                    style="max-width: 140px; padding: 0px;"
                    @value-changed="${(e: CustomEvent) => {
                      if (e.detail?.value) {
                        this._hasEditedValue = true;
                        this.requestUpdate();
                      }
                    }}"
                    @keydown="${(e: KeyboardEvent) => {
                      if (e.key === 'Enter') {
                        e.preventDefault();
                        this._appendArrayItem();
                      }
                    }}"
                  ></vaadin-text-field>`}
              <vaadin-button
                id="${`addArrayItemBtn${this.value?.Id}`}"
                theme="small"
                @click="${this._appendArrayItem}"
                >+ Item</vaadin-button
              >
            </div>`
          : html``
      }
      ${
        this.value?.Property?.Secure
          ? html`<vaadin-password-field
              id="${`propValue${this.value?.Id}`}"
              value="Ex@mplePassw0rd"
              reveal-button-hidden
              ?readonly="${!this.editing}"
              focus-target
              @keydown="${(e: KeyboardEvent) => {
                if (!this.editing) return;
                if (e.key === 'Enter') {
                  e.preventDefault();
                  this._saveClick();
                } else if (e.key === 'Escape') {
                  e.preventDefault();
                  this._cancelClick();
                }
              }}"
              @value-changed="${(e: CustomEvent) => {
                if (!this.editing) return;
                const textField = e.detail as TextField;
                if (this.value) {
                  if (this.value.Value !== textField.value) {
                    this.value.Value = textField.value;
                    this._hasEditedValue = true;
                    this.requestUpdate();
                  }
                }
              }}"
              style="padding: 0px"
            ></vaadin-password-field>`
          : html` <vaadin-text-field
              id="${`propValue${this.value?.Id}`}"
              ?readonly="${!this.editing}"
              focus-target
              .value="${live(this.value?.Value ?? '')}"
              @keydown="${(e: KeyboardEvent) => {
                if (!this.editing) return;
                if (e.key === 'Enter') {
                  e.preventDefault();
                  this._saveClick();
                } else if (e.key === 'Escape') {
                  e.preventDefault();
                  this._cancelClick();
                }
              }}"
              @value-changed="${(e: CustomEvent) => {
                if (!this.editing) return;
                const textField = e.detail as TextField;
                if (this.value && this.value.Value !== textField.value) {
                  this.value.Value = textField.value;
                  this._hasEditedValue = true;
                  this.requestUpdate();
                }
              }}"
              style="padding: 0px"
            ></vaadin-text-field>`
      }
      ${
        this.editing && !this.value?.Property?.Secure
          ? this.renderInlineDollarEscapeButton()
          : html``
      }

      <vaadin-button
        id="edit"
        aria-label="Edit"
        theme="icon small"
        @click="${this._editClick}"
        ?disabled="${!this.value.UserEditable}"
        ?hidden="${this.editing}"
      >
        <vaadin-tooltip slot="tooltip" text="Edit"></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:edit"
          style=${styleMap(editStyles)}
        ></vaadin-icon>
      </vaadin-button>
      <vaadin-button
        aria-label="Save"
        theme="primary"
        focus-target
        ?hidden="${!this.editing}"
        ?disabled="${Boolean(this.value?.Property?.Secure) && !this._hasEditedValue}"
        @click="${this._saveClick}"
        >Save</vaadin-button
      >
      <vaadin-button
        aria-label="Cancel"
        ?hidden="${!this.editing}"
        @click="${this._cancelClick}"
        >Cancel</vaadin-button
      >
      <vaadin-button
        aria-label="Delete Value"
        theme="icon small"
        @click="${this.removeVariableValue}"
        ?disabled="${!this.value.UserEditable}"
      >
        <vaadin-tooltip slot="tooltip" text="Delete Value"></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:trash"
          style=${styleMap(deleteStyles)}
        ></vaadin-icon>
      </vaadin-button>
      ${this.renderWhereUsedControl()}
      ${
        this.additionalInformation !== ''
          ? html`<div style="display: inline-block">
              ${this.additionalInformation}
            </div>`
          : html``
      }
    `;
  }

  private renderWhereUsedControl() {
    if (!appConfig.whereUsedEnabled) {
      return html``;
    }
    const variableName = this.value?.Property?.Name?.trim();
    if (!variableName) {
      return html``;
    }

    const references = this._whereUsedReferences;
    const validReferences = references
      ? references.filter(ref => Boolean(ref.PropertyName?.trim()))
      : [];
    const isIncomplete = !this._whereUsedIsComplete;
    const hasDependents = validReferences.length > 0;
    const incompleteSuffix = isIncomplete
      ? ' (partial: scan limit or unreadable rows)'
      : '';
    const badgeSummary =
      references === null
        ? ''
        : validReferences.length === 0
          ? `No other variables reference $${variableName}$ (deployment definitions not scanned)${incompleteSuffix}`
          : `Referenced by ${validReferences.length} variable(s) (deployment definitions not scanned): ${validReferences
              .map(
                ref =>
                  `$${ref.PropertyName}$ (${ref.Scope || ref.PropertyValueFilter || 'Default'})`
              )
              .join(', ')}${incompleteSuffix}`;

    return html`
      <vaadin-button
        id="where-used"
        aria-label="Where Used"
        theme="icon small"
        ?disabled="${this._whereUsedLoading}"
        @click="${this._inspectWhereUsed}"
      >
        <vaadin-tooltip
          slot="tooltip"
          text="Where Used (Referenced by variables; deployment definitions not scanned)"
        ></vaadin-tooltip>
        <vaadin-icon
          icon="dorc:link"
          style="color: var(--dorc-link-color)"
          aria-hidden="true"
        ></vaadin-icon>
      </vaadin-button>
      ${
        references !== null
          ? html`<span
              class="where-used-badge ${hasDependents ? 'has-dependents' : ''}"
              role="status"
              >${badgeSummary}</span
            >`
          : html``
      }
    `;
  }

  private _inspectWhereUsed() {
    if (!appConfig.whereUsedEnabled) {
      return;
    }
    const variableName = this.value?.Property?.Name?.trim();
    if (!variableName || this._whereUsedLoading) {
      return;
    }

    if (
      this._whereUsedReferences !== null &&
      this._whereUsedForVariableName === variableName
    ) {
      this._whereUsedReferences = null;
      this.requestUpdate();
      return;
    }

    const valueId = this.value?.Id;
    const generation = ++this._whereUsedGeneration;
    this._whereUsedLoading = true;
    this._whereUsedForVariableName = variableName;
    this._whereUsedForValueId = valueId;
    this.requestUpdate();

    const api = new PropertyValuesApi(dorcApiConfiguration);
    api.propertyValuesWhereUsedGet({ propertyName: variableName }).subscribe({
      next: (payload: PropertyUsageResponseApiModel | VariableUsageReference[]) => {
        if (
          generation !== this._whereUsedGeneration ||
          this.value?.Id !== valueId ||
          this.value?.Property?.Name?.trim() !== variableName
        ) {
          return;
        }
        const references: VariableUsageReference[] = Array.isArray(payload)
          ? payload
          : Array.isArray(payload?.Items)
            ? payload.Items
            : [];
        const isComplete = Array.isArray(payload)
          ? true
          : payload?.IsComplete !== false;
        this._whereUsedReferences = references;
        this._whereUsedIsComplete = isComplete;
        this._whereUsedLoading = false;
        this.requestUpdate();

        const validReferences = references.filter(ref =>
          Boolean(ref.PropertyName?.trim())
        );
        const isIncomplete = !isComplete;
        const incompleteSuffix = isIncomplete
          ? ' (partial: scan limit or unreadable rows)'
          : '';
        const message =
          validReferences.length === 0
            ? `No other variables reference $${variableName}$ (deployment definitions not scanned)${incompleteSuffix}`
            : `Referenced by ${validReferences.length} variable(s) (deployment definitions not scanned): ${validReferences
                .map(
                  ref =>
                    `$${ref.PropertyName ?? ''}$ (${ref.Scope || ref.PropertyValueFilter || 'Default'})`
                )
                .join(', ')}${incompleteSuffix}`;
        Notification.show(message, {
          theme: isIncomplete
            ? 'error'
            : validReferences.length > 0
              ? 'primary'
              : 'contrast',
          position: 'bottom-start',
          duration: 5000
        });
      },
      error: (err: any) => {
        if (
          generation !== this._whereUsedGeneration ||
          this.value?.Id !== valueId ||
          this.value?.Property?.Name?.trim() !== variableName
        ) {
          return;
        }
        this._whereUsedLoading = false;
        this.requestUpdate();
        Notification.show(
          err?.message ?? `Unable to inspect references for $${variableName}$.`,
          {
            theme: 'error',
            position: 'bottom-start',
            duration: 5000
          }
        );
      }
    });
  }

  async removeVariableValue() {
    // Snapshot before awaiting: this control sits in a recycled grid cell, so
    // `this.value` can belong to a different row by the time the user answers.
    const variableValue = this.value;
    const answer = await confirmPrompt(
      `Confirm removing value: ${variableValue?.Value}?\nfor variable: ${
        variableValue?.Property?.Name
      }\nwith scope: ${variableValue?.PropertyValueFilter}`
    );
    if (answer && variableValue?.Id) {
      if (variableValue.PropertyValueFilter === '') {
        variableValue.PropertyValueFilter = undefined;
        variableValue.DefaultValue = true;
      }
      const api = new PropertyValuesApi(dorcApiConfiguration);
      api
        .propertyValuesDelete({
          propertyValueDto: [variableValue]
        })
        .subscribe({
          next: (value: Response[]) => {
            defaultVariableResolutionClientCache.clear();
            this.fireVariableValueDeletedEvent(value);
          },
          error: (err: any) => this.fireVariableValueDeletedEvent(err),
          complete: () => {
            console.log('done deleting variable value');
            this.showSuccessMessage('Variable value deleted successfully!');
          }
        });
    }
  }

  private fireVariableValueDeletedEvent(data: any) {
    const event = new CustomEvent('variable-value-deleted', {
      detail: {
        data
      },
      bubbles: true,
      composed: true
    });
    this.dispatchEvent(event);
  }

  private renderInlineDollarEscapeButton() {
    const inspection = inspectUnescapedDollars(this.value?.Value ?? '');
    if (inspection.hasBraceSyntax) {
      return html`<vaadin-button
        theme="small tertiary"
        aria-label="Convert to $Variable$"
        title="Convert \${VariableName} to $VariableName$"
        @click="${() => {
          if (!this.value) return;
          this.value.Value = inspection.braceConvertedSuggestion;
          this._hasEditedValue = true;
          const textField = this.shadowRoot?.querySelector(
            `#propValue${this.value?.Id}`
          ) as unknown as TextField | null;
          if (textField) {
            textField.value = inspection.braceConvertedSuggestion;
          }
          this.requestUpdate();
        }}"
        >Use $Variable$</vaadin-button
      >`;
    }
    if (!inspection.hasUnclosedDollar) return html``;
    return html`<vaadin-button
      theme="small tertiary"
      aria-label="Escape literal $ as $$"
      title="${
        inspection.hasOtherVariableTokens
          ? 'Unescaped $ prevents $Variable$ expansion — click to escape as $$'
          : 'Escape literal $ (e.g. E$) as $$'
      }"
      @click="${() => {
        if (!this.value) return;
        this.value.Value = inspection.escapedSuggestion;
        this._hasEditedValue = true;
        const textField = this.shadowRoot?.querySelector(
          `#propValue${this.value?.Id}`
        ) as unknown as TextField | null;
        if (textField) {
          textField.value = inspection.escapedSuggestion;
        }
        this.requestUpdate();
      }}"
      >Escape $ → $$</vaadin-button
    >`;
  }

  _editClick() {
    this._originalValueBeforeEdit = this.value?.Value;
    this._originalValueId = this.value?.Id;
    this._hasEditedValue = false;
    if (this.value) {
      this.value.ClearSecureValue = false;
    }
    const textField = this.shadowRoot?.querySelector(
      `#propValue${this.value?.Id}`
    ) as unknown as TextField;
    if (this.value.Property?.Secure) {
      this.value.Value = '';
      textField.value = '';
    }
    textField.focus();
    this.requestUpdate();
    this.dispatchEvent(
      new CustomEvent('editing-started', {
        detail: { id: this.value?.Id },
        bubbles: true,
        composed: true
      })
    );
  }

  updateButtonsVisibility(editing: boolean) {
    this.editing = editing;
  }

  private resetSecureFieldIfNeeded() {
    if (!this.value?.Property?.Secure) return;
    this.value.Value = '';
    const textField = this.shadowRoot?.querySelector(
      `#propValue${this.value?.Id}`
    ) as unknown as TextField | null;
    if (textField) {
      textField.value = 'Ex@mplePassw0rd';
    }
  }

  _cancelClick() {
    this._hasEditedValue = false;
    if (this.value) {
      this.value.ClearSecureValue = false;
    }
    const itemInput = this.shadowRoot?.querySelector(
      `#addArrayItemInput${this.value?.Id}`
    ) as unknown as TextField | null;
    if (itemInput) {
      itemInput.value = '';
    }
    if (this.value?.Property?.Secure) {
      this.resetSecureFieldIfNeeded();
    } else if (
      this.value &&
      this._originalValueBeforeEdit !== undefined &&
      this._originalValueId === this.value.Id
    ) {
      this.value.Value = this._originalValueBeforeEdit;
      const textField = this.shadowRoot?.querySelector(
        `#propValue${this.value?.Id}`
      ) as unknown as TextField | null;
      if (textField) {
        textField.value = this._originalValueBeforeEdit ?? '';
      }
    }
    this.requestUpdate();
    this.dispatchEvent(
      new CustomEvent('editing-cancelled', {
        detail: { id: this.value?.Id },
        bubbles: true,
        composed: true
      })
    );
  }

  _appendArrayItem() {
    const itemInput = this.shadowRoot?.querySelector(
      `#addArrayItemInput${this.value?.Id}`
    ) as unknown as TextField | null;
    const rawItem = itemInput?.value?.trim() ?? '';
    if (!rawItem || !this.value) return;

    const currentItems = VariableValueControls.parseArrayItems(this.value.Value);
    const updatedItems = [...currentItems, rawItem];
    this._syncArrayValue(updatedItems);
    if (itemInput) {
      itemInput.value = '';
    }
  }

  _removeArrayItem(index: number) {
    if (!this.value) return;
    const currentItems = VariableValueControls.parseArrayItems(this.value.Value);
    const updatedItems = currentItems.filter((_, idx) => idx !== index);
    this._syncArrayValue(updatedItems);
  }

  private _syncArrayValue(items: string[]) {
    if (!this.value) return;
    const serialized = JSON.stringify(items);
    this.value.Value = serialized;
    this._hasEditedValue = true;
    const textField = this.shadowRoot?.querySelector(
      `#propValue${this.value?.Id}`
    ) as unknown as TextField | null;
    if (textField) {
      textField.value = serialized;
    }
    this.requestUpdate();
  }

  async _saveClick() {
    if (this.value?.Property?.IsArray) {
      this._appendArrayItem();
      if (this.value.Value) {
        const normalizedItems = VariableValueControls.parseArrayItems(
          this.value.Value
        );
        this.value.Value = JSON.stringify(normalizedItems);
      }
    }
    if (!this._hasEditedValue) {
      return;
    }
    const dtoToSave: PropertyValueDto = { ...this.value };
    const isClearingSecure = dtoToSave.Property?.Secure
      ? dtoToSave.Property.IsArray
        ? (() => {
            if (!dtoToSave.Value || dtoToSave.Value.trim().length === 0) {
              return true;
            }
            const items = VariableValueControls.parseArrayItems(dtoToSave.Value);
            return items.length === 0 || items.every(item => item.length === 0);
          })()
        : !dtoToSave.Value || dtoToSave.Value.length === 0
      : false;

    if (isClearingSecure) {
      const confirmed = await confirmPrompt(
        `Clear the secret value for variable "${dtoToSave.Property?.Name ?? ''}"? This will overwrite the stored secret with an empty value.`
      );
      if (!confirmed) {
        return;
      }
      dtoToSave.ClearSecureValue = true;
    } else {
      dtoToSave.ClearSecureValue = false;
    }
    const api = new PropertyValuesApi(dorcApiConfiguration);
    api
      .propertyValuesPut({
        propertyValueDto: [dtoToSave]
      })
      .subscribe({
        next: (responses: Response[]) => {
          if (responses[0]?.Status !== 'success') {
            Notification.show(
              responses[0]?.Status ?? 'Unable to update variable value.',
              {
                theme: 'error',
                position: 'bottom-start',
                duration: 5000
              }
            );
            return;
          }

          this._hasEditedValue = false;
          defaultVariableResolutionClientCache.clear();
          this.resetSecureFieldIfNeeded();
          this.dispatchEvent(
            new CustomEvent('variable-value-updated', {
              detail: { data: responses },
              bubbles: true,
              composed: true
            })
          );
          this.dispatchEvent(
            new CustomEvent('editing-cancelled', {
              detail: { id: dtoToSave.Id },
              bubbles: true,
              composed: true
            })
          );
          this.showSuccessMessage('Variable value saved successfully!');
        },
        error: (err: any) => {
          Notification.show(
            err?.message ?? 'Unable to update variable value.',
            {
              theme: 'error',
              position: 'bottom-start',
              duration: 5000
            }
          );
        }
      });
  }

  private showSuccessMessage(text: string) {
    Notification.show(text, {
      theme: 'success',
      position: 'bottom-start',
      duration: 5000
    });
  }
}
