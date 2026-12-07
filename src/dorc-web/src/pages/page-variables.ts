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
  PropertyValueDto,
  PropertyValuesApi,
  PropertyValueScopeOptionApiModel,
  Response
} from '../apis/dorc-api';
import { RefDataEnvironmentsApi } from '../apis/dorc-api';
import { PageElement } from '../helpers/page-element';
import { PropertyValueDtoExtended } from '../components/model-extensions/PropertyValueDtoExtended';
import GlobalCache from '../global-cache';
import '../icons/dorc-icons.js';
import { navigate } from '../router/router';
import '@vaadin/tooltip';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';

@customElement('page-variables')
export class PageVariables extends PageElement {
  newVariableName = '';

  @property({ type: Boolean }) creatingVariable = false;

  @property({ type: Boolean }) deletingVariable = false;

  @property({ type: Array })
  propertyValueScopeOptions: PropertyValueScopeOptionApiModel[] = [];

  @property({ type: Boolean }) loadingScopes = true;

  @property({ type: Boolean }) loadingScopeOptions = false;

  @property({ type: Boolean }) addingVariableValue = false;

  @property({ type: Boolean }) loadingProperties = true;

  @property({ type: Boolean }) loadingPropertyValues = false;

  @property({ type: Array }) properties: PropertyApiModel[] | undefined;

  @property({ type: Array }) environments: string[] | undefined;

  @property({ type: Array }) filteredEnvironments: string[] | undefined;

  @property({ type: Array }) propertyValues:
    PropertyValueDtoExtended[] | undefined;

  private allPropertyValues: PropertyValueDtoExtended[] | undefined;

  @state() private _editingValueId: number | undefined;

  @state() newArrayItems: string[] = [];

  @state() selectedPropertyIsArray = false;

  private scopeFilterValue = '';

  private valueFilterValue = '';

  @property({ type: Number })
  searchId = 0;

  private propertyName = '';

  private newVariableScope = '';

  @property({ type: Boolean }) existingPropertySelected = false;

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

      .variable-selector-table {
        width: fit-content;
        max-width: 100%;
      }

      .variable-selector-cell {
        width: auto;
      }

      .variable-selector-combo {
        width: clamp(30rem, 46vw, 52rem);
        min-width: 30rem;
        max-width: none;
        margin-left: var(--lumo-space-xs);
      }

      .variable-selector-actions {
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
        .variable-selector-table {
          width: 100%;
        }

        .variable-selector-cell {
          width: 100%;
        }

        .variable-selector-combo {
          width: 100%;
          min-width: 0;
          margin-left: 0;
        }
      }
    `;
  }

  render() {
    return html`
      <vaadin-radio-group
        style="padding-left: 40px; padding-top: 10px"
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
        theme="icon"
        aria-label="Value Lookup"
        style="position: fixed; right: 10px"
        @click="${() => {
          void navigate('/variables/value-lookup');
        }}"
      >
        <vaadin-tooltip slot="tooltip" text="Value Lookup"></vaadin-tooltip
        ><vaadin-icon
          icon="dorc:search"
          style="color: var(--dorc-link-color)"
        ></vaadin-icon
      ></vaadin-button>
      ${
        this.radioValue === 'existing'
          ? html`
              <vaadin-details
                opened
                summary="Select Variable Name"
                style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-left: 10px"
              >
                <table class="variable-selector-table">
                  <tr>
                    <td style="vertical-align: center; min-width: 20px">
                      ${
                        this.loadingProperties
                          ? html`<div
                              style="vertical-align: center"
                              class="small-loader"
                            ></div> `
                          : html``
                      }
                    </td>
                    <td
                      class="variable-selector-cell"
                      style="vertical-align: center;"
                    >
                      <vaadin-combo-box
                        class="variable-selector-combo"
                        id="properties"
                        @value-changed="${this._propNameValueChanged}"
                        .items="${this.properties}"
                        ${comboBoxRenderer(this.propertyNameRenderer, [])}
                        label="Existing Variable Name"
                        placeholder="Select Variable Name"
                        clear-button-visible
                        item-label-path="Name"
                        item-value-path="Name"
                        helper-text="${
                          this.propertyValues
                            ? `Property contains ${this.propertyValues?.length} value(s)`
                            : 'Select Variable for info'
                        }"
                        ?disabled="${this.deletingVariable}"
                      ></vaadin-combo-box>
                    </td>
                    <td
                      class="variable-selector-actions"
                      style="vertical-align: center;"
                    >
                      <vaadin-button
                        style="--lumo-primary-text-color: var(--dorc-error-color);"
                        ?disabled="${
                          !this.canDeleteSelectedVariable() ||
                          this.deletingVariable ||
                          !this.existingPropertySelected
                        }"
                        @click="${this.deleteVariable}"
                        >Delete Variable</vaadin-button
                      >
                    </td>
                    <td style="vertical-align: center; min-width: 20px">
                      ${
                        this.deletingVariable
                          ? html`<div
                              style="vertical-align: center"
                              class="small-loader"
                            ></div> `
                          : html``
                      }
                    </td>
                    <td
                      class="variable-selector-actions"
                      style="vertical-align: center;"
                    >
                      <vaadin-checkbox
                        id="is-variable-secure"
                        label="Secure"
                        ?disabled="${!((this.isPowerUser || this.isAdmin) && this.existingPropertySelected)}"
                        @click="${this.updatePropertySecure}"
                      ></vaadin-checkbox>
                      <vaadin-checkbox
                        id="is-variable-array"
                        label="is Array"
                        .checked="${this.selectedPropertyIsArray}"
                        ?disabled="${!(
                          (this.isPowerUser || this.isAdmin) &&
                          this.existingPropertySelected &&
                          (this.allPropertyValues?.length ?? 0) === 0
                        )}"
                        @click="${this.updatePropertyArray}"
                      ></vaadin-checkbox>
                    </td>
                  </tr>
                </table>
              </vaadin-details>
              <vaadin-details
                opened
                summary="Add Variable Value"
                style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-left: 10px"
              >
                <table style="width: 100%">
                  <tr>
                    <td style="vertical-align: center; min-width: 20px">
                      ${
                        this.loadingScopes
                          ? html`<div
                              style="vertical-align: center"
                              class="small-loader"
                            ></div> `
                          : html``
                      }
                    </td>
                    <td style="vertical-align: center;">
                      <vaadin-combo-box
                        id="envScope"
                        @value-changed="${this._newVariableValueScopeChanged}"
                        .items="${this.filteredEnvironments}"
                        ?disabled="${!this.existingPropertySelected}"
                        label="Scope"
                        placeholder="Select Variable Scope"
                        style="min-width: 400px; margin-left: 5px"
                        helper-text="Select the environment scope or leave blank for default"
                      ></vaadin-combo-box>
                    </td>
                    <td style="vertical-align: center; min-width: 20px">
                      ${
                        this.loadingScopeOptions
                          ? html`<div
                              style="vertical-align: center"
                              class="small-loader"
                            ></div> `
                          : html``
                      }
                    </td>
                    <td style="vertical-align: center; width: 100%;">
                      <vaadin-combo-box
                        allow-custom-value
                        .items="${this.propertyValueScopeOptions}"
                        item-label-path="ValueOption"
                        item-value-path="ValueOption"
                        ${comboBoxRenderer(this.comboboxRenderer, [])}
                        id="newVariableValue"
                        ?disabled="${!this.existingPropertySelected}"
                        label="${this.selectedPropertyIsArray ? 'Array Item / Value' : 'Value'}"
                        style="min-width: 400px; width: 100%"
                        @keydown="${(e: KeyboardEvent) => {
                          if (e.key === 'Enter' && this.selectedPropertyIsArray) {
                            e.preventDefault();
                            this._addArrayItemClick();
                          }
                        }}"
                        helper-text="${
                          this.selectedPropertyIsArray
                            ? "Add items one by one with '+ Add Item' or enter a JSON array [\"a\",\"b\"]"
                            : 'Include a resolver eg. $AnotherVariable$ or specify value directly'
                        }"
                      ></vaadin-combo-box>
                    </td>
                    ${
                      this.selectedPropertyIsArray
                        ? html`<td style="vertical-align: center;">
                            <vaadin-button
                              id="add-array-item-btn"
                              ?disabled="${!this.existingPropertySelected}"
                              @click="${this._addArrayItemClick}"
                              >+ Add Item</vaadin-button
                            >
                          </td>`
                        : html``
                    }
                    <td style="vertical-align: center;">
                      <vaadin-button
                        id="add-variable-value-btn"
                        ?disabled="${!this.existingPropertySelected}"
                        @click="${this._addVariableValueClick}"
                        >Add Variable Value</vaadin-button
                      >
                    </td>
                    <td style="vertical-align: center; min-width: 20px">
                      ${
                        this.addingVariableValue
                          ? html`<div
                              style="vertical-align: center"
                              class="small-loader"
                            ></div> `
                          : html``
                      }
                    </td>
                  </tr>
                </table>
                ${
                  this.selectedPropertyIsArray
                    ? html`<div
                        id="new-array-items-list"
                        class="array-builder-bar"
                      >
                        <strong style="font-size: var(--lumo-font-size-xs);">
                          Array Items (${this.newArrayItems.length}):
                        </strong>
                        ${this.newArrayItems.length === 0
                          ? html`<span
                              style="font-size: var(--lumo-font-size-xs); color: var(--lumo-secondary-text-color);"
                              >No items staged yet — type an item and click "+ Add Item", or click "Add Variable Value" to save directly.</span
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
                            )}
                        ${this.newArrayItems.length > 0
                          ? html`<vaadin-button
                              id="clear-array-items-btn"
                              theme="small tertiary error"
                              @click="${() => {
                                this.newArrayItems = [];
                              }}"
                              >Clear</vaadin-button
                            >`
                          : html``}
                      </div>`
                    : html``
                }
              </vaadin-details>
              ${
                this.loadingPropertyValues
                  ? html`<div
                      style="vertical-align: center"
                      class="small-loader"
                    ></div>`
                  : html`<vaadin-grid
                      id="grid"
                      .items="${this.propertyValues}"
                      column-reordering-allowed
                      multi-sort
                      theme="compact row-stripes no-row-borders no-border"
                      all-rows-visible
                      ?disabled="${
                        this.deletingVariable || !this.existingPropertySelected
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
                summary="Add Variable"
                style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); padding-left: 4px; padding-left: 10px"
              >
                <table>
                  <tr>
                    <td style="vertical-align: bottom;">
                      <vaadin-text-field
                        id="newVariable"
                        label="New Variable Name"
                        style="min-width: 400px"
                        ?disabled="${!(this.isPowerUser || this.isAdmin || this.hasEditableEnvironment)}"
                        @value-changed="${this.newVariableChanged}"
                      ></vaadin-text-field>
                    </td>
                    <td style="vertical-align: bottom;">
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
                    </td>
                    <td style="vertical-align: bottom;">
                      <vaadin-button
                        style="margin: 0px"
                        ?disabled="${this.newVariableButtonDisabled}"
                        @click="${this.createVariable}"
                        >Add Variable</vaadin-button
                      >
                    </td>
                    <td style="vertical-align: center;">
                      ${
                        this.creatingVariable
                          ? html`<div
                              style="vertical-align: bottom"
                              class="small-loader"
                            ></div>`
                          : html``
                      }
                    </td>
                  </tr>
                </table>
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

  cellPartNameGenerator: GridCellPartNameGenerator<PropertyValueDtoExtended> = (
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

  scopeValueRenderer(item: PropertyValueDtoExtended) {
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

  private comboboxRenderer = (
    scopeOption: PropertyValueScopeOptionApiModel
  ) => html`
    <div style="display: flex;">
      <div>
        ${scopeOption.ValueOption}
        <div
          style="font-size: var(--lumo-font-size-s); color: var(--lumo-secondary-text-color);"
        >
          ${JSON.stringify(scopeOption.SampleResolvedValue)}
        </div>
      </div>
    </div>
  `;

  private propertyNameRenderer = (property: PropertyApiModel) =>
    html`<div title="${property.Name}">
      ${property.Name}
      ${property.IsArray
        ? html`<span class="array-badge">[Array]</span>`
        : html``}
    </div>`;

  validateNewVariable() {
    const textField = this.shadowRoot?.querySelector(
      '#newVariable'
    ) as unknown as TextField;
    const found = this.properties?.find(
      value => value.Name === textField.value
    );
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
      !this.loadingPropertyValues &&
      this.allPropertyValues !== undefined &&
      this.allPropertyValues.length === 0
    );
  }

  async deleteVariable() {
    const existingProps = this.shadowRoot?.querySelector(
      '#properties'
    ) as unknown as ComboBox;
    const selected = existingProps.selectedItem as PropertyApiModel;

    const answer = await confirmPrompt(
      `Are you sure you want to delete the variable ${selected.Name} and all of its ${this.propertyValues?.length} value(s)?`
    );

    if (existingProps && answer) {
      this.deletingVariable = true;
      const api = new PropertiesApi(dorcApiConfiguration);
      api
        .propertiesDelete({
          requestBody: [selected.Name ?? '']
        })
        .subscribe({
          next: (data: Response[]) => {
            if (data.every(r => r.Status === 'success')) {
              this.getAllVariableNames();
              existingProps.selectedItem = undefined;

              const msg = `Variable with name: ${selected.Name} deleted`;
              Notification.show(msg, {
                theme: 'success',
                position: 'bottom-start'
              });
            } else if (data.some(r => r.Status === 'success')) {
              this.errorAlert(data);
              this.getAllVariableNames();
              existingProps.selectedItem = undefined;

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
          this.allPropertyValues = [];
          this.propertyValues = [];
          this.newArrayItems = [];
          this.newVariableScope = '';
          this.propertyValueScopeOptions = [];
          this.radioValue = 'existing';

          const newProp = data[0].Item as PropertyApiModel;
          this.properties?.push(newProp);
          this.properties = JSON.parse(
            JSON.stringify(this.properties?.sort(this.sortProperties))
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
      this.loadVariableValues();
    }) as EventListener);
    this.addEventListener('editing-started', ((e: CustomEvent) => {
      this._editingValueId = e.detail.id;
    }) as EventListener);
    this.addEventListener('editing-cancelled', (() => {
      this._editingValueId = undefined;
    }) as EventListener);
    this.getAllVariableNames();
    this.getEnvironments();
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
        this.properties = data.sort(this.sortProperties);
        this.loadingProperties = false;
      },
      error: (err: any) => {
        this.loadingProperties = false;
        console.error(err);
      },
      complete: () => console.log('done loading properties')
    });
  }

  sortProperties(a: PropertyApiModel, b: PropertyApiModel): number {
    if (String(a.Name) > String(b.Name)) return 1;
    return -1;
  }

  _propNameValueChanged(data: CustomEvent) {
    if (data) {
      const combo = data.target as ComboBox;
      this.propertyName = combo.value;
      combo.title = this.propertyName;

      // Column filter text fields are recreated for the new grid instance and
      // appear empty, but the stale filter values would otherwise still be
      // applied silently to the newly selected variable's values.
      this.scopeFilterValue = '';
      this.valueFilterValue = '';

      if (this.newVariableName !== '') {
        const targetVariableName = this.newVariableName;
        this.newVariableName = '';
        const newfoundProp = this.properties?.find(
          value => value.Name === targetVariableName
        );
        if (newfoundProp) {
          combo.selectedItem = newfoundProp;
          combo.title = combo.value;
          return;
        }
      }

      const existingProperty = this.properties?.find(
        value => value.Name === this.propertyName
      );

      const checkboxSecure = this.shadowRoot?.querySelector(
        '#is-variable-secure'
      ) as unknown as Checkbox;
      const checkboxArray = this.shadowRoot?.querySelector(
        '#is-variable-array'
      ) as unknown as Checkbox;

      this.newArrayItems = [];
      this.allPropertyValues = [];
      this.propertyValues = [];
      this.clearNewVariableValueInput();

      if (existingProperty) {
        this.existingPropertySelected = true;
        this.selectedPropertyIsArray = existingProperty?.IsArray ?? false;
        if (checkboxSecure) checkboxSecure.checked = existingProperty?.Secure ?? false;
        if (checkboxArray) checkboxArray.checked = this.selectedPropertyIsArray;
        this.loadVariableValues();
      } else {
        this.existingPropertySelected = false;
        this.selectedPropertyIsArray = false;
        if (checkboxSecure) checkboxSecure.checked = false;
        if (checkboxArray) checkboxArray.checked = false;
      }
    }
  }

  _newVariableValueScopeChanged(data: CustomEvent) {
    if (data) {
      const combo = data.target as ComboBox;
      this.newVariableScope = combo.value;
      if (!this.newVariableScope) {
        this.propertyValueScopeOptions = [];
        return;
      }
      this.loadingScopeOptions = true;

      const api = new PropertyValuesApi(dorcApiConfiguration);
      api
        .propertyValuesScopeOptionsGet({
          propertyValueScope: this.newVariableScope
        })
        .subscribe({
          next: (value: PropertyValueScopeOptionApiModel[]) => {
            this.propertyValueScopeOptions = value.sort((a, b) => {
              if (String(a.ValueOption) > String(b.ValueOption)) return 1;
              return -1;
            });
            this.loadingScopeOptions = false;
          },
          error: (err: any) => {
            this.loadingScopeOptions = false;
            this.errorAlert(err);
          },
          complete: () =>
            console.log('done loading variable value scope options')
        });
    }
  }

  removeItem<T>(arr: Array<T>, value: T): Array<T> {
    const index = arr.indexOf(value);
    if (index > -1) {
      arr.splice(index, 1);
    }
    return arr;
  }

  private loadVariableValues() {
    if (this.propertyName !== '') {
      const requestedPropertyName = this.propertyName;
      this.loadingPropertyValues = true;
      const api = new PropertyValuesApi(dorcApiConfiguration);
      api.propertyValuesGet({ propertyName: requestedPropertyName }).subscribe({
        next: (data: PropertyValueDto[]) => {
          if (this.propertyName === requestedPropertyName) {
            this.setVariableValues(data);
          }
        },
        error: (err: any) => {
          if (this.propertyName === requestedPropertyName) {
            if (err.status !== 404) {
              this.errorAlert(err);
            }
            this.setVariableValues([]);
          }
        },
        complete: () => console.log('done loading variable values')
      });
    }
  }

  async updatePropertySecure(event: Event) {
    // currentTarget, not target: the click originates on the light-DOM <input>
    // inside vaadin-checkbox, so `event.target` is that input and writing
    // `.checked` to it leaves the host — and the visible tick — unchanged.
    const checkbox = event.currentTarget as Checkbox;
    // Snapshot the property name: it is reassigned by the selector combo, and
    // the PUT below runs after the confirmation. Reading it again would key the
    // request by whatever is selected then, not by the property the user was
    // asked about.
    const propertyName = this.propertyName;
    const existingProperty = this.properties?.find(
      value => value.Name === propertyName
    );

    if (existingProperty && propertyName) {
      // Store the original state for proper reverting
      const originallySecured = existingProperty.Secure ?? false;

      let confirmMessage = '';

      if (!originallySecured) {
        confirmMessage = `Are you sure you want to mark property "${propertyName}" as secure?\n\nThis will automatically encrypt all existing property values for this property. This action cannot be undone.`;
      } else if (originallySecured) {
        confirmMessage = `Are you sure you want to mark property "${propertyName}" as non-secure?\n\nThis will not decrypt existing values, but new values will be stored in plaintext.`;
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

      const updatedProperty: PropertyApiModel = {
        ...existingProperty,
        Secure: !originallySecured
      };

      const api = new PropertiesApi(dorcApiConfiguration);
      const requestBody = { [propertyName]: updatedProperty };

      api.propertiesPut({ requestBody }).subscribe({
        next: (data: Response[]) => {
          if (data[0].Status === 'success') {
            // Update the local property object
            existingProperty.Secure = !originallySecured;

            let message: string;
            if (!originallySecured) {
              message = `Property "${propertyName}" secured successfully. Existing property values have been automatically encrypted.`;
            } else {
              message = `Property "${propertyName}" unsecured successfully.`;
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
        complete: () => console.log('done updating property security')
      });
    }
  }

  private setVariableValues(data: PropertyValueDto[]) {
    this.allPropertyValues = data.sort((a, b) => {
      const aScope = a.PropertyValueFilter ?? '';
      const bScope = b.PropertyValueFilter ?? '';
      // Default (empty scope) values should appear first
      if (aScope === '' && bScope !== '') return -1;
      if (aScope !== '' && bScope === '') return 1;
      return aScope.localeCompare(bScope);
    });
    this.allPropertyValues.forEach(pv => {
      pv.IsDuplicate =
        (this.allPropertyValues?.filter(
          x => pv.PropertyValueFilter === x.PropertyValueFilter
        ).length ?? 0) > 1;
    });
    this.applyFilters();
    this.getEnvironments();
    this.loadingPropertyValues = false;
  }

  private applyFilters() {
    if (!this.allPropertyValues) {
      this.propertyValues = undefined;
      return;
    }

    this.propertyValues = this.allPropertyValues.filter(pv => {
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
    this.propertyValues?.forEach(pv => {
      envs = this.removeItem(envs, pv.PropertyValueFilter ?? '');
    });
    this.filteredEnvironments = envs;
  }

  async updatePropertyArray(event: Event) {
    const checkbox = event.currentTarget as Checkbox;
    const propertyName = this.propertyName;
    const existingProperty = this.properties?.find(
      value => value.Name === propertyName
    );

    if (existingProperty && propertyName) {
      const originallyArray = existingProperty.IsArray ?? false;
      const revertCheckboxState = () => {
        checkbox.checked = originallyArray;
        this.selectedPropertyIsArray = originallyArray;
      };

      const confirmMessage = !originallyArray
        ? `Are you sure you want to mark property "${propertyName}" as an Array variable?\n\nValues for this variable will be stored as JSON arrays and passed to PowerShell scripts as string[].`
        : `Are you sure you want to mark property "${propertyName}" as a scalar (non-array) variable?`;

      if (!(await confirmPrompt(confirmMessage))) {
        revertCheckboxState();
        return;
      }

      const updatedProperty: PropertyApiModel = {
        ...existingProperty,
        IsArray: !originallyArray
      };

      const api = new PropertiesApi(dorcApiConfiguration);
      const requestBody = { [propertyName]: updatedProperty };

      api.propertiesPut({ requestBody }).subscribe({
        next: (data: Response[]) => {
          if (data[0]?.Status === 'success') {
            existingProperty.IsArray = !originallyArray;
            this.selectedPropertyIsArray = !originallyArray;
            checkbox.checked = !originallyArray;
            this.loadVariableValues();
            Notification.show(
              `Property "${propertyName}" updated to ${!originallyArray ? 'Array' : 'Scalar'} successfully.`,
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
    const combo = this.shadowRoot?.querySelector(
      '#newVariableValue'
    ) as (ComboBox & { _inputElementValue?: string }) | null;
    const value = combo?.value || combo?._inputElementValue || '';
    return value.trim();
  }

  private clearNewVariableValueInput(): void {
    const combo = this.shadowRoot?.querySelector(
      '#newVariableValue'
    ) as (ComboBox & {
      _inputElementValue?: string;
      _lastCustomValue?: string;
    }) | null;
    if (combo) {
      combo.selectedItem = null;
      combo.value = '';
      combo._inputElementValue = '';
      delete combo._lastCustomValue;
    }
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
    const api = new PropertyValuesApi(dorcApiConfiguration);
    const existingProperty = this.properties?.find(
      value => value.Name === this.propertyName
    );
    if (existingProperty) {
      this.addingVariableValue = true;
      const rawInput = this.getNewVariableValueInputText();
      let valueToSave = rawInput;
      const combinedItems = [...this.newArrayItems];

      if (existingProperty.IsArray) {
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

      const propertyValueDto: PropertyValueDto = {
        Property: existingProperty,
        Value: valueToSave,
        PropertyValueFilter: this.newVariableScope
      };
      if (propertyValueDto.PropertyValueFilter === '') {
        propertyValueDto.PropertyValueFilter = undefined;
        const existingDefaultValue = this.propertyValues?.find(
          pv =>
            pv.PropertyValueFilter === '' ||
            pv.PropertyValueFilter === undefined ||
            pv.PropertyValueFilter === null
        );
        if (existingDefaultValue) {
          if (
            existingProperty.IsArray &&
            !existingProperty.Secure &&
            combinedItems.length > 0
          ) {
            const existingItems = VariableValueControls.parseArrayItems(
              existingDefaultValue.Value
            );
            const updatedDefaultDto: PropertyValueDto = {
              ...existingDefaultValue,
              Property: existingProperty,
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
      }
      api
        .propertyValuesPost({
          propertyValueDto: [propertyValueDto]
        })
        .subscribe({
          next: (value: Response[]) => {
            if (value[0].Status === 'success') {
              value.forEach((repValue: Response) => {
                console.log(repValue.Status);
              });
              const pv = value[0].Item as PropertyValueDto;

              const findIndex = this.filteredEnvironments?.findIndex(
                env => env === pv.PropertyValueFilter
              );
              if (findIndex !== undefined && findIndex > -1) {
                this.filteredEnvironments?.splice(findIndex, 1);
                this.filteredEnvironments?.sort();
                this.filteredEnvironments = JSON.parse(
                  JSON.stringify(this.filteredEnvironments)
                );
                const combobox = this.shadowRoot?.querySelector(
                  '#envScope'
                ) as unknown as ComboBox;
                if (combobox) combobox.value = '';
              }
              this.clearNewVariableValueInput();
              this.newArrayItems = [];

              this.loadVariableValues();
              this.addingVariableValue = false;
            } else {
              this.errorAlert(value);
              this.addingVariableValue = false;
            }
          },
          error: (err: any) => {
            this.addingVariableValue = false;
            this.errorAlert(err);
          },
          complete: () => console.log('done adding variable value')
        });
    }
  }

  variableValueDeleted(e: CustomEvent) {
    if (e.detail.data) {
      const data = e.detail.data as Response[];
      if (data[0].Status === 'success') {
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

  variableValueControlsRenderer = (item: PropertyValueDtoExtended) => {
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
