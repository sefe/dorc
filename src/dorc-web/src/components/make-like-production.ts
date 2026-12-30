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
  RequestProperty
} from '../apis/dorc-api';
import { ComboBox } from '@vaadin/combo-box';
import { TextField } from '@vaadin/text-field';
import './deploy/property-override-controls';
import type { MakeLikeProductionDialog } from './make-like-production-dialog.ts';
import '@vaadin/details';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/vertical-layout';
import '@vaadin/text-field';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';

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

  @property({ type: Array }) propertyOverrides: RequestProperty[] = [];

  @property({ type: Array }) properties: PropertyApiModel[] | undefined;

  @property({ type: Object }) dialog: MakeLikeProductionDialog | undefined;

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

  @state() private propertyName = '';

  @state() private propertyValue = '';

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
              id="data-source-combo-box"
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
            summary="Property Overrides (Optional)"
            style="border-top: 6px solid var(--dorc-link-color); background-color: var(--dorc-bg-secondary); width: 100%"
          >
            <vaadin-vertical-layout style="align-items: stretch">
              <vaadin-combo-box
                @value-changed="${this._propNameValueChanged}"
                .items="${this.properties}"
                placeholder="Select Property"
                clear-button-visible
                item-label-path="Name"
                item-value-path="Name"
                .value="${this.propertyName}"
                style="width: 100%; max-width: 600px"
              ></vaadin-combo-box>
              <vaadin-text-field
                required
                placeholder="Property Value"
                .value="${this.propertyValue}"
                @value-changed="${this._propValueChanged}"
                style="width: 100%; max-width: 500px"
              ></vaadin-text-field>
              <vaadin-button
                @click="${this.AddOverrideProperty}"
                style="width: 96px"
                theme="primary"
                >Add
              </vaadin-button>
              <vaadin-grid
                id="grid"
                .items="${this.propertyOverrides}"
                column-reordering-allowed
                multi-sort
                style="height: 200px"
                theme="compact row-stripes no-row-borders no-border"
              >
                <vaadin-grid-sort-column
                  header="Property Name"
                  path="PropertyName"
                  width="300px"
                  flex-grow="0"
                  resizable
                ></vaadin-grid-sort-column>
                <vaadin-grid-sort-column
                  header="Property Value"
                  path="PropertyValue"
                  flex-grow="0"
                  width="300px"
                  resizable
                ></vaadin-grid-sort-column>
                <vaadin-grid-column
                  ${columnBodyRenderer(this._boundPropOverridesButtonsRenderer, [])}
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
        this.properties = data;
      },
      error: (err: any) => console.error(err),
      complete: () => console.log('done loading properties')
    });
  }

  protected firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);
  }

  public reset() {
    this.dataBackupsRequestVersion++;
    this.selectedDataBackup = '';
    const dataSourceComboBox = this.renderRoot?.querySelector<ComboBox>(
      '#data-source-combo-box'
    );
    if (dataSourceComboBox) {
      dataSourceComboBox.value = '';
    }
    this.selectedBundleName = '';
    this.dataBackups = undefined;
    this.propertyOverrides = [];
    this.propertyName = '';
    this.propertyValue = '';
  }

  _propNameValueChanged(data: any) {
    if (data) {
      const combo = data.target as ComboBox;
      this.propertyName = combo.value;
    }
  }

  private _propValueChanged(data: any) {
    if (data) {
      const field = data.target as TextField;
      this.propertyValue = field.value as string;
    }
  }

  private AddOverrideProperty() {
    const find = this.properties?.find(
      value => value.Name === this.propertyName
    );

    if (find === undefined) {
      alert('Please select a property from the list!');
      return;
    }

    if (this.propertyValue === '') {
      alert('The property must contain a value!');
      return;
    }

    const property: RequestProperty = {
      PropertyName: find.Name,
      PropertyValue: this.propertyValue
    };
    this.propertyOverrides.push(property);
    this.propertyOverrides = JSON.parse(JSON.stringify(this.propertyOverrides));

    this.dialog?.propertyAdded(property);
  }

  _boundPropOverridesButtonsRenderer(item: RequestProperty) {
    const propertyOverride = item as RequestProperty;

    return html` <property-override-controls
      .propertyOverride="${propertyOverride}"
      @property-override-removed="${(e: CustomEvent) => {
        this.RemoveOverrideProperty(e.detail.propertyOverride);
      }}"
    ></property-override-controls>`;
  }

  private RemoveOverrideProperty(propertyOverride: RequestProperty) {
    this.propertyOverrides = this.propertyOverrides.filter(
      val => val.PropertyName != propertyOverride.PropertyName
    );
    this.propertyOverrides = JSON.parse(JSON.stringify(this.propertyOverrides));
    this.dialog?.propertyRemoved(propertyOverride);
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
