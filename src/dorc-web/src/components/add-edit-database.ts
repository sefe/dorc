import { comboBoxRenderer } from '@vaadin/combo-box/lit';
import { css, LitElement } from 'lit';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/grid/vaadin-grid';
import '@vaadin/combo-box';
import { ComboBox } from '@vaadin/combo-box';
import '@vaadin/text-field';
import { customElement, property } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import {
  RefDataDatabasesApi,
  RefDataEnvironmentsDetailsApi,
  RefDataGroupsApi
} from '../apis/dorc-api';
import {
  ApiBoolResult,
  DatabaseApiModel,
  DatabaseType,
  GroupApiModel
} from '../apis/dorc-api';
import { defaultVariableResolutionClientCache } from '../variable-resolution/variable-resolution-client-cache';
import { Notification } from '@vaadin/notification';
import './tags-input';
import { TagsInput } from './tags-input';
import { normaliseTags } from '../helpers/tag-parser';
import { MAX_TAG_LENGTH } from '../helpers/tag-limits';
import '@vaadin/button';
import '@vaadin/vertical-layout';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import { databaseTypes } from '../helpers/database-type';
import { resolveDatabaseTagTokens } from './database-tags';

@customElement('add-edit-database')
export class AddEditDatabase extends LitElement {
  private readonly maxFieldLength = 50;

  @property({ type: Object })
  get database(): DatabaseApiModel {
    return this._database;
  }

  set database(value: DatabaseApiModel) {
    if (value === undefined) return;

    const oldVal = this._database;

    this._database = JSON.parse(JSON.stringify(value));

    this.DatabaseName = this._database.Name ?? '';
    this.databaseType = this._database.DatabaseType ?? DatabaseType.SqlServer;
    this.DatabaseTags = normaliseTags(this._database.Tags);
    this.DbServerName = this._database.ServerName ?? '';
    this.AdGroup = this._database.AdGroup ?? '';
    this.ArrayName = this._database.ArrayName ?? '';

    // Clear any previous error messages when setting new database
    this.ErrorMessage = '';
    this.infoMessage = '';

    const adGroupCombo = this.shadowRoot?.getElementById(
      'active-dir-groups'
    ) as ComboBox;
    if (adGroupCombo) {
      const group = this.groups.find(
        t => t.GroupName === this._database.AdGroup
      );
      if (group !== undefined) adGroupCombo.selectedItem = group;
      else adGroupCombo.selectedItem = undefined;
    }

    console.log(
      `Database instance: ${this.DbServerName} name: ${this.DatabaseName}`
    );
    this.requestUpdate('srv', oldVal);
  }

  private _database: DatabaseApiModel = this.getEmptyDatabase();

  @property({ type: String })
  public DatabaseName = '';

  @property({ type: String })
  public databaseType = DatabaseType.SqlServer;

  @property({ type: Array })
  public DatabaseTags: string[] = [];

  @property({ type: String })
  public DbServerName = '';

  @property({ type: String })
  public ArrayName = '';

  @property({ type: String })
  public AdGroup = '';

  private isNameValid = false;

  @property({ type: Boolean }) canSubmit = false;

  @property() ErrorMessage = '';

  @property({ type: Array }) groups: GroupApiModel[] = [];

  private adGroupsMap: Map<number | undefined, GroupApiModel> | undefined;

  @property({ type: String }) infoMessage: any;

  @property({ type: Boolean }) attach = false;

  private dbId = 0;

  @property({ type: Number }) envId = 0;

  constructor() {
    super();

    const api = new RefDataGroupsApi(dorcApiConfiguration);
    api.refDataGroupsGet().subscribe(
      (data: GroupApiModel[]) => {
        this.setADGroups(data);
      },
      (err: any) => console.error(err),
      () => console.log('done loading AD Groups')
    );
  }

  connectedCallback() {
    super.connectedCallback();
    // Reset all validation state when component is connected/shown
    this._reset();
  }

  static get styles() {
    return css`
      .block {
        display: flex;
        align-items: center;
        justify-content: center;
        width: 100%;
        max-width: 500px;
      }
      .block + tags-input {
        margin-top: var(--lumo-space-s);
      }
      .token-hints {
        width: 100%;
        max-width: 500px;
        box-sizing: border-box;
        margin: var(--lumo-space-xs, 4px) 0;
        padding: 6px 10px;
        border-radius: var(--lumo-border-radius-m, 6px);
        background: var(--dorc-bg-secondary, rgba(128, 128, 128, 0.08));
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.2));
        font-size: var(--lumo-font-size-xs, 0.78rem);
        color: var(--lumo-secondary-text-color);
      }
      .token-hints-label {
        display: block;
        font-weight: 600;
        margin-bottom: 4px;
        color: var(--lumo-body-text-color);
      }
      .token-chip-list {
        display: flex;
        flex-wrap: wrap;
        gap: 6px;
        align-items: center;
      }
      .token-chip {
        display: inline-flex;
        align-items: center;
        padding: 2px 8px;
        border-radius: 999px;
        border: 1px solid var(--dorc-border-color, rgba(128, 128, 128, 0.28));
        background: var(--dorc-chip-bg, rgba(59, 130, 246, 0.12));
        color: var(--dorc-chip-text, inherit);
        font-family: var(--lumo-font-family-monospace, monospace);
        font-size: var(--lumo-font-size-xs, 0.78rem);
        cursor: pointer;
      }
      .token-chip:hover {
        filter: brightness(0.95);
      }
    `;
  }

  private async copyToken(token: string) {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(token);
      Notification.show(`Copied ${token} to clipboard`, {
        theme: 'contrast',
        position: 'bottom-start',
        duration: 2500
      });
    }
  }

  private renderTokenHints() {
    const { tokens, conflicts } = resolveDatabaseTagTokens(
      normaliseTags(this.DatabaseTags)
    );
    return html`
      <div
        class="token-hints"
        role="region"
        aria-label="Exposed database tag tokens"
      >
        <span class="token-hints-label">
          Built-in variable token${tokens.length === 1 ? '' : 's'} exposed by
          database tags (for use in Variable Values):
        </span>
        ${
          tokens.length > 0
            ? html`
                <div class="token-chip-list">
                  ${tokens.map(
                    token => html`
                      <button
                        type="button"
                        class="token-chip"
                        title="Click to copy ${token}"
                        @click="${() => this.copyToken(token)}"
                      >
                        <code>${token}</code>
                      </button>
                    `
                  )}
                </div>
              `
            : html`<span class="token-empty-hint"
                >Add a tag (e.g. <code>Audit</code>) to expose
                <code>$DbServer_Audit$</code> and
                <code>$DbName_Audit$</code> in environment variables.</span
              >`
        }
        ${
          conflicts.length > 0
            ? html`<div class="token-conflict-hint" role="alert">
                Conflicting tags normalize to the same variable token:
                ${conflicts.join('; ')}. Rename one so the token can resolve.
              </div>`
            : ''
        }
      </div>
    `;
  }

  render() {
    return html`
      <div
        style="padding: var(--lumo-space-s); width: 100%; max-width: 500px; box-sizing: border-box;"
      >
        <vaadin-vertical-layout>
          <vaadin-text-field
            class="block"
            label="Database"
            maxlength="${this.maxFieldLength}"
            title="Maximum length: ${this.maxFieldLength} symbols"
            pattern="^[a-zA-Z0-9_]{1,128}?$"
            required
            @input="${this._dbNameValueChanged}"
            .value="${this.DatabaseName}"
          ></vaadin-text-field>
          <vaadin-combo-box
            id="database-type"
            class="block"
            label="Database Engine"
            item-value-path="value"
            item-label-path="label"
            .items="${databaseTypes}"
            .value="${this.databaseType}"
            @value-changed="${this._databaseTypeChanged}"
            required
          ></vaadin-combo-box>
          <tags-input
            id="db-tags"
            class="block"
            label="Tags"
            pattern="^[a-zA-Z0-9&amp;.\\- ]+$"
            .tags="${this.DatabaseTags}"
            @tags-changed="${this._dbTagsChanged}"
          ></tags-input>
          ${this.renderTokenHints()}
          <vaadin-text-field
            class="block"
            pattern="^[a-zA-Z0-9_\\-]{1,128}([\\/\\\\][a-zA-Z0-9_\\-]{1,128})?$"
            label="Instance"
            helper-text="For Aiven, use project/service. For Cosmos DB, use the account name."
            maxlength="${this.maxFieldLength}"
            title="Maximum length: ${this.maxFieldLength} symbols"
            required
            @input="${this._sqlServerValueChanged}"
            .value="${this.DbServerName}"
          ></vaadin-text-field>
          <vaadin-text-field
            class="block"
            label="Array Name (leave blank if unknown)"
            maxlength="${this.maxFieldLength}"
            title="Maximum length: ${this.maxFieldLength} symbols"
            @input="${this._dbaArrayNameValueChanged}"
            .value="${this.ArrayName}"
          ></vaadin-text-field>
          <vaadin-combo-box
            class="block"
            id="active-dir-groups"
            label="Citrix Active Directory Group"
            item-value-path="GroupId"
            item-label-path="GroupName"
            @value-changed="${this.setSelectedADGroup}"
            .items="${this.groups}"
            ${comboBoxRenderer(this._boundADGroupsRenderer, [])}
            placeholder="Select Permission"
            style="width: 300px"
            helper-text="(Advanced: Use 'OTHER' if not applicable/unknown)"
            clear-button-visible
          ></vaadin-combo-box>
        </vaadin-vertical-layout>
        <vaadin-button
          .disabled="${!this.canSubmit}"
          @click="${this.saveDatabase}"
          >Save</vaadin-button
        >
        <vaadin-button @click="${this._reset}">Clear</vaadin-button>
        <div class="info-message" style="color: var(--lumo-error-text-color)">
          ${this.infoMessage}
        </div>
        <div style="color: var(--lumo-error-text-color)">
          ${this.ErrorMessage}
        </div>
      </div>
    `;
  }

  setSelectedADGroup(data: any) {
    if (data.currentTarget.value > 0) {
      this.AdGroup =
        this.adGroupsMap?.get(data.currentTarget.value)?.GroupName || '';
      this.checkDBExists();
    }
  }

  // Was a <paper-item>, which no longer resolves to anything since Polymer
  // was removed; the combo-box styles its own items.
  _boundADGroupsRenderer(group: GroupApiModel) {
    return html`<div>${group.GroupName}</div>`;
  }

  _reset() {
    const activeDirectoryGroups = this.shadowRoot?.getElementById(
      'active-dir-groups'
    ) as ComboBox;

    if (activeDirectoryGroups) activeDirectoryGroups.clear();

    this.DatabaseName = '';
    this.databaseType = DatabaseType.SqlServer;
    this.DatabaseTags = [];
    this.DbServerName = '';
    this.ArrayName = '';
    this.AdGroup = '';
    this.ErrorMessage = '';
    this.infoMessage = '';
    this.isNameValid = false;
    this.canSubmit = false;
  }

  saveDatabase() {
    // Read the chips at save time and enforce the per-tag limit the API and the
    // Tag column both apply, so the UI never submits what would 400.
    const tagsInput = this.shadowRoot?.getElementById(
      'db-tags'
    ) as TagsInput | null;
    if (tagsInput?.tagify !== undefined) {
      this.DatabaseTags = normaliseTags(tagsInput.tags);
    }
    const overLong = this.DatabaseTags.filter(t => t.length > MAX_TAG_LENGTH);
    if (overLong.length > 0) {
      Notification.show(
        `Each tag must be at most ${MAX_TAG_LENGTH} characters (too long: '${overLong[0]}')`,
        { theme: 'error', position: 'bottom-start', duration: 5000 }
      );
      return;
    }

    if (this._database.Id !== undefined && this._database.Id > 0) {
      const api = new RefDataDatabasesApi(dorcApiConfiguration);
      api
        .refDataDatabasesPut({
          id: this._database.Id ?? 0,
          databaseApiModel: {
            Id: this._database.Id,
            ServerName: this.DbServerName,
            DatabaseType: this.databaseType,
            Name: this.DatabaseName,
            Tags: this.DatabaseTags,
            AdGroup: this.AdGroup,
            ArrayName: this.ArrayName
          }
        })
        .subscribe({
          next: (data: DatabaseApiModel) => {
            defaultVariableResolutionClientCache.clear();
            this.fireDatabaseChangedEvent(data);
            this._reset();
          },
          error: (err: any) => {
            console.error(err.response);
            this.ErrorMessage = err.response;
          },
          complete: () => console.log('done adding DB')
        });
    } else {
      const api = new RefDataDatabasesApi(dorcApiConfiguration);
      api
        .refDataDatabasesPost({
          databaseApiModel: {
            ServerName: this.DbServerName,
            DatabaseType: this.databaseType,
            Name: this.DatabaseName,
            Tags: this.DatabaseTags,
            AdGroup: this.AdGroup,
            ArrayName: this.ArrayName
          }
        })
        .subscribe({
          next: (data: DatabaseApiModel) => {
            defaultVariableResolutionClientCache.clear();
            this.attachDb(data);
            const id = data.Id || 0;
            if (id > 0) {
              this.databaseAddComplete(data);
              this._reset();
            }
          },
          error: (err: any) => {
            console.error(err.response);
            this.ErrorMessage = err.response;
          },
          complete: () => console.log('done adding DB')
        });
    }
  }

  private fireDatabaseChangedEvent(data: DatabaseApiModel) {
    const event = new CustomEvent('database-updated', {
      bubbles: true,
      composed: true,
      detail: {
        data
      }
    });
    this.dispatchEvent(event);
  }

  _dbaArrayNameValueChanged(data: any) {
    this.ArrayName = data.currentTarget.value;
    this.checkDBExists();
  }

  private _databaseTypeChanged(event: CustomEvent<{ value: string }>) {
    const selected = databaseTypes.find(
      type => type.value === event.detail.value
    );
    if (selected) {
      this.databaseType = selected.value;
      this.checkDBExists();
    } else {
      (event.currentTarget as ComboBox).value = this.databaseType;
    }
  }

  _dbTagsChanged(e: CustomEvent) {
    this.DatabaseTags = normaliseTags(e.detail.tags);
    this.checkDBExists();
  }

  _sqlServerValueChanged(data: any) {
    this.DbServerName = data.currentTarget.value.trim();
    this.checkDBExists();
  }

  _dbNameValueChanged(data: any) {
    this.DatabaseName = data.currentTarget.value.trim();
    this.checkDBExists();
  }

  _setGroups(data: any) {
    this.groups = data.detail.response;
  }

  attachDb(data: DatabaseApiModel) {
    const id = data.Id || 0;
    if (id > 0) {
      if (this.attach) {
        this.dbId = id;
        const api = new RefDataEnvironmentsDetailsApi(dorcApiConfiguration);
        api
          .refDataEnvironmentsDetailsPut({
            action: 'attach',
            envId: this.envId,
            component: 'database',
            componentId: this.dbId
          })
          .subscribe({
            next: (apiBoolResult: ApiBoolResult) => {
              this._attachedDb(apiBoolResult);
            },
            error: (err: any) => {
              this.errorAlert(data);
              console.error(err);
            },
            complete: () => {
              this.databaseAttachComplete();
              this._reset();
              console.log('done attaching DB');
            }
          });
      }
    }
  }

  databaseAddComplete(data: DatabaseApiModel) {
    const event = new CustomEvent('database-created', {
      detail: {
        message: 'Database created successfully!',
        data: data
      },
      bubbles: true,
      composed: true
    });
    this.dispatchEvent(event);
  }

  databaseAttachComplete() {
    const event = new CustomEvent('database-attached', {
      detail: {
        message: 'Database attached successfully!'
      },
      bubbles: true,
      composed: true
    });
    this.dispatchEvent(event);
  }

  _attachedDb(data: ApiBoolResult) {
    if (data.Result) {
      this.databaseAttachComplete();
      this._reset();
      this.canSubmit = false;
    } else {
      this.errorAlert(data);
    }
  }

  private checkDBExists() {
    const api = new RefDataDatabasesApi(dorcApiConfiguration);
    api
      .refDataDatabasesGet({
        name: this.DatabaseName,
        server: this.DbServerName
      })
      .subscribe(
        (data: DatabaseApiModel[]) => {
          this.checkDbValid(data);
        },
        (err: any) => console.error(err),
        () => console.log("done loading existing DB's")
      );
  }

  errorAlert(result: any) {
    const event = new CustomEvent('error-alert', {
      detail: {
        description: 'Unable to attach database: ',
        result
      },
      bubbles: true,
      composed: true
    });
    this.dispatchEvent(event);
    console.log(result);
  }

  private setADGroups(data: GroupApiModel[]) {
    this.adGroupsMap = new Map(data.map(obj => [obj.GroupId, obj]));
    this.groups = data;
  }

  hasWhiteSpace(s: string) {
    return /\s/g.test(s);
  }

  private checkDbValid(dbs: DatabaseApiModel[]) {
    const foundDatabase = dbs?.[0];

    if (
      foundDatabase &&
      foundDatabase.Id === this._database.Id &&
      this.checkDatabaseComplete({
        ServerName: this.DbServerName,
        Name: this.DatabaseName,
        Tags: this.DatabaseTags,
        AdGroup: this.AdGroup
      })
    ) {
      this.isNameValid = true;
      this.infoMessage = '';
    } else if (foundDatabase && foundDatabase.Id !== this._database.Id) {
      this.isNameValid = false;
      this.infoMessage = 'Database already exists';
    } else if (
      !foundDatabase &&
      this.checkDatabaseComplete({
        ServerName: this.DbServerName,
        Name: this.DatabaseName,
        Tags: this.DatabaseTags,
        AdGroup: this.AdGroup
      })
    ) {
      this.isNameValid = true;
      this.infoMessage = '';
    } else {
      this.isNameValid = false;
      // Clear the "Database already exists" message if the database doesn't exist
      if (!foundDatabase) {
        this.infoMessage = '';
      }
    }
    this.canSubmit = this.isNameValid;

    console.log(`isNameValid: ${this.isNameValid}`);
  }

  checkDatabaseComplete(db: DatabaseApiModel) {
    let nameValid = false;
    let instanceValid = false;
    let tagsValid = false;

    if (db.Name && db.Name?.length > 0 && !this.hasWhiteSpace(db.Name ?? '')) {
      nameValid = true;
    }
    if (
      db.ServerName &&
      db.ServerName?.length > 0 &&
      !this.hasWhiteSpace(db.ServerName ?? '')
    ) {
      instanceValid = true;
    }
    if (db.Tags && db.Tags?.length > 0) {
      tagsValid = true;
    }

    return nameValid && instanceValid && tagsValid;
  }

  getEmptyDatabase(): DatabaseApiModel {
    return {
      ArrayName: '',
      Name: '',
      AdGroup: '',
      Tags: [],
      EnvironmentNames: [],
      Id: 0,
      UserEditable: false
    };
  }
}
