import { normaliseTags } from '../helpers/tag-parser';
import { columnBodyRenderer, columnHeaderRenderer } from '@vaadin/grid/lit';
import '@vaadin/button';
import '../components/dorc-spinner';
import '@vaadin/grid/vaadin-grid';
import '@vaadin/grid/vaadin-grid-column';
import '@vaadin/grid/vaadin-grid-sort-column';
import '../icons/dorc-icons.js';
import '@vaadin/grid/vaadin-grid-filter';
import '@vaadin/icon';
import '@vaadin/text-field';
import { css, PropertyValues } from 'lit';
import { customElement, property, query, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import '../components/add-edit-database';
import '@vaadin/dialog';
import { DialogOpenedChangedEvent } from '@vaadin/dialog';
import { dialogFooterRenderer, dialogRenderer } from '@vaadin/dialog/lit';
import { map } from 'lit/directives/map.js';
import { Notification } from '@vaadin/notification';
import { TextField } from '@vaadin/text-field';
import {
  Grid,
  GridDataProviderCallback,
  GridDataProviderParams,
  GridFilterDefinition,
  GridSorterDefinition
} from '@vaadin/grid';
import {
  EnvironmentApiModel,
  PagedDataFilter,
  PagedDataSorting,
  RefDataEnvironmentsApi,
  DatabaseApiModel,
  type GetDatabaseApiModelListResponseDto
} from '../apis/dorc-api';
import { RefDataDatabasesApi } from '../apis/dorc-api';
import { PageElement } from '../helpers/page-element';
import { ResponsiveMixin } from '../helpers/responsive-mixin';
import { AttachedDatabases } from '../components/attached-databases';
import '../components/grid-button-groups/database-controls';
import '../components/database-tags';
import '@vaadin/grid/vaadin-grid-sorter';
import { ErrorNotification } from '../components/notifications/error-notification';
import { ref } from 'lit/directives/ref.js';
import { UnsavedChangesGuard } from '../components/unsaved-changes-guard';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';
import { renderDatabaseType } from '../helpers/database-type';

const name = 'Name';
const tags = 'Tags';
const serverName = 'ServerName';
const environmentNames = 'EnvironmentNames';

@customElement('page-databases-list')
export class PageDatabasesList extends ResponsiveMixin(PageElement) {
  private readonly unsavedChanges = new UnsavedChangesGuard();

  @property({ type: Boolean }) loading = true;
  @property({ type: Boolean }) searching = false;
  @property({ type: Boolean }) noResults = false;

  @query('#grid') grid: Grid | undefined;

  @state()
  private addEditDatabaseDialogOpened = false;

  @state()
  private manageTagsDialogOpened = false;

  @property({ type: Object })
  selectedDatabase: DatabaseApiModel | undefined;

  environmentNamesFilter: string = '';
  nameFilter: string = '';
  tagsFilter: string = '';
  serverNameFilter: string = '';

  private databaseTypeRenderer = renderDatabaseType;

  static get styles() {
    return css`
      :host {
        display: flex;
        flex-direction: column;
        height: 100%;
        overflow: hidden;
        --divider-color: var(--dorc-border-color);
      }
      vaadin-grid#grid {
        flex: 1;
        min-height: 0;
      }
      vaadin-button {
        margin: 0px;
      }
      .tag {
        font-size: var(--lumo-font-size-s);
        font-family: monospace;
        background-color: var(--dorc-chip-bg);
        color: var(--dorc-chip-text);
        display: inline-block;
        padding: 3px;
        margin: 3px;
        text-decoration: none;
        border-radius: 3px;
      }

      .tag:hover {
        background-color: var(--dorc-badge-bg);
        color: var(--dorc-badge-text);
        cursor: pointer;
        text-decoration: none;
      }

      .env {
        font-size: var(--lumo-font-size-s);
        border: 0px;
        font-family: monospace;
        background-color: var(
          --_lumo-button-background-color,
          var(--lumo-contrast-5pct)
        );
        color: var(--_lumo-button-color, var(--lumo-primary-text-color));
        display: inline-block;
        padding: 3px;
        margin: 3px;
        text-decoration: none;
        border-radius: 3px;
      }

      .env:hover {
        background-color: var(
          --_lumo-button-background-color,
          var(--lumo-contrast-10pct)
        );
        color: var(--dorc-badge-text);
        cursor: pointer;
        text-decoration: none;
      }
      .cover {
        object-fit: cover;
        position: fixed;
        top: 50%;
        left: 50%;
        transform: translate(-50%, -50%);
      }
    `;
  }

  render() {
    return html`
      <vaadin-dialog
        ${ref(this.unsavedChanges.attach)}
        id='add-edit-database-dialog'
        header-title='Add/Edit Database'
        .opened='${this.addEditDatabaseDialogOpened}'
        draggable
        @opened-changed='${(event: DialogOpenedChangedEvent) => {
          this.addEditDatabaseDialogOpened = event.detail.value;
          if (!this.addEditDatabaseDialogOpened) {
            this.selectedDatabase = {};
          }
        }}'
        ${dialogRenderer(this.renderAddEditDatabaseDialog, [this.selectedDatabase])}
        ${dialogFooterRenderer(this.renderAddEditDatabaseFooter, [])}
      ></vaadin-dialog>
      <vaadin-dialog
        ${ref(this.unsavedChanges.attach)}
        id='database-tags-dialog'
        header-title='Edit Database Tags for ${this.selectedDatabase?.Name ?? ''}'
        .opened='${this.manageTagsDialogOpened}'
        draggable
        @opened-changed='${(event: DialogOpenedChangedEvent) => {
          this.manageTagsDialogOpened = event.detail.value;
          if (!this.manageTagsDialogOpened) {
            this.selectedDatabase = undefined;
          }
        }}'
        ${dialogRenderer(this.renderDatabaseTagsDialog, [this.selectedDatabase])}
        ${dialogFooterRenderer(this.renderDatabaseTagsFooter, [])}
      ></vaadin-dialog>
      <dorc-spinner ?hidden="${!(this.loading || this.searching)}"></dorc-spinner>
      <vaadin-grid
        id='grid'
        .dataProvider='${this.debouncedDataProvider}'
        column-reordering-allowed
        multi-sort
        style='z-index: 1'
        ?hidden='${this.loading}'
        theme='compact row-stripes no-row-borders no-border'
      >
        <vaadin-grid-column
          path='ServerName'
          resizable
          ${columnHeaderRenderer(this.instanceHeaderRenderer, [])}
          style='color:var(--dorc-text-secondary)'
          auto-width
          flex-grow='0'
        ></vaadin-grid-column>
        <vaadin-grid-column
          path='Name'
          resizable
          ${columnHeaderRenderer(this.dbNameHeaderRenderer, [])}
          auto-width
          flex-grow='0'
        ></vaadin-grid-column>
        <vaadin-grid-column
          ${columnBodyRenderer(this.databaseTypeRenderer, [])}
          header="Type"
          width="64px"
          flex-grow="0"
          text-align="center"
        ></vaadin-grid-column>
        <vaadin-grid-column
          ${columnBodyRenderer(this.tagsRenderer, [])}
          resizable
          ${columnHeaderRenderer(this.appTagsHeaderRenderer, [])}
          ?hidden='${this._narrowScreen}'
        ></vaadin-grid-column>
        <vaadin-grid-column
          width='300px'
          flex-grow='0'
          ${columnBodyRenderer(this.environmentNamesRenderer, [])}
          ${columnHeaderRenderer(this.environmentNamesHeaderRenderer, [])}
          resizable
          header='Mapped Environments'
          ?hidden='${this._narrowScreen}'
        ></vaadin-grid-column>
        <vaadin-grid-column
          width='120px'
          flex-grow='0'
          ${columnBodyRenderer(this.connectivityStatusRenderer, [])}
          resizable
          header='Status'
        ></vaadin-grid-column>
        <vaadin-grid-column
          width='200px'
          flex-grow='0'
          resizable
          ${columnBodyRenderer(this._boundDatabasesButtonsRenderer, [])}
          ${columnHeaderRenderer(this.buttonsHeaderRenderer, [])}
        >
      </vaadin-grid>
      <img
        class='cover'
        style='z-index: 2; height: 400px'
        ?hidden='${!this.noResults}'
        src='/modern-dorc-searching.webp'
        alt='No Results Found'
      />
    `;
  }

  private debounce(func: (...args: any[]) => void, wait: number) {
    let timeout: number | undefined;
    return function executedFunction(...args: any[]) {
      const later = () => {
        clearTimeout(timeout);
        func(...args);
      };
      clearTimeout(timeout);
      timeout = window.setTimeout(later, wait);
    };
  }

  debouncedDataProvider = this.debounce(
    (
      params: GridDataProviderParams<DatabaseApiModel>,
      callback: GridDataProviderCallback<DatabaseApiModel>
    ) => {
      if (this.nameFilter !== '' && this.nameFilter !== undefined) {
        params.filters.push({ path: 'Name', value: this.nameFilter });
      }

      if (this.tagsFilter !== '' && this.tagsFilter !== undefined) {
        params.filters.push({ path: 'Tags', value: this.tagsFilter });
      }

      if (this.serverNameFilter !== '' && this.serverNameFilter !== undefined) {
        params.filters.push({
          path: 'ServerName',
          value: this.serverNameFilter
        });
      }

      if (
        this.environmentNamesFilter !== '' &&
        this.environmentNamesFilter !== undefined
      ) {
        params.filters.push({
          path: 'EnvironmentNames',
          value: this.environmentNamesFilter
        });
      }

      const api = new RefDataDatabasesApi(dorcApiConfiguration);
      api
        .refDataDatabasesByPagePut({
          pagedDataOperators: {
            Filters: params.filters.map(
              (f: GridFilterDefinition): PagedDataFilter => ({
                Path: f.path,
                FilterValue: f.value
              })
            ),
            SortOrders: params.sortOrders.map(
              (s: GridSorterDefinition): PagedDataSorting => ({
                Path: s.path,
                Direction: s.direction?.toString()
              })
            )
          },
          limit: params.pageSize,
          page: params.page + 1
        })
        .subscribe({
          next: (data: GetDatabaseApiModelListResponseDto) => {
            this.dispatchEvent(
              new CustomEvent('searching-databases-finished', {
                detail: data,
                bubbles: true,
                composed: true
              })
            );
            callback(data.Items ?? [], data.TotalItems);
          },
          error: (err: any) => console.error(err),
          complete: () => {
            this.dispatchEvent(
              new CustomEvent('databases-loaded', {
                detail: {},
                bubbles: true,
                composed: true
              })
            );
          }
        });
    },
    300
  );

  private debouncedInputHandler = this.debounce(
    (field: string, value: string) => {
      switch (field) {
        case name:
          this.nameFilter = value;
          break;
        case tags:
          this.tagsFilter = value;
          break;
        case serverName:
          this.serverNameFilter = value;
          break;
        case environmentNames:
          this.environmentNamesFilter = value;
          break;
        default:
          break;
      }
      this.grid?.clearCache();
      this.searching = true;
    },
    400 // debounce wait time
  );

  private renderAddEditDatabaseDialog = () => html`
    <add-edit-database
      id="add-edit-database"
      .database="${this.selectedDatabase}"
      @database-updated="${this.databaseUpdated}"
      @database-created="${this.databaseCreated}"
    ></add-edit-database>
  `;

  private renderAddEditDatabaseFooter = () => html`
    <vaadin-button @click="${this.closeAddEditDatabaseDialog}"
      >Close</vaadin-button
    >
  `;

  private renderDatabaseTagsDialog = () => html`
    <database-tags
      .database="${this.selectedDatabase}"
      @database-tags-updated="${this.databaseTagsUpdated}"
    ></database-tags>
  `;

  private renderDatabaseTagsFooter = () => html`
    <vaadin-button @click="${() => (this.manageTagsDialogOpened = false)}"
      >Close</vaadin-button
    >
  `;

  private databaseTagsUpdated() {
    this.manageTagsDialogOpened = false;
    this.updateGrid();
  }

  private closeAddEditDatabaseDialog() {
    this.addEditDatabaseDialogOpened = false;
  }

  private databasesLoaded() {
    this.loading = false;
  }

  private searchingDatabasesStarted(event: CustomEvent) {
    if (event.detail.value !== undefined) {
      this.debouncedInputHandler(event.detail.field, event.detail.value);
    }
  }

  private searchingDatabasesFinished(e: CustomEvent) {
    const data: GetDatabaseApiModelListResponseDto = e.detail;
    this.noResults = data.TotalItems === 0;

    this.searching = false;
  }

  updateGrid() {
    if (this.grid) {
      this.grid.clearCache();
      this.loading = true;
    }
  }

  buttonsHeaderRenderer() {
    return html`
      <vaadin-button
        title="Add Database"
        theme="small"
        @click="${() => {
          const event = new CustomEvent('open-add-edit-database-dialog', {
            detail: {},
            bubbles: true,
            composed: true
          });
          this.dispatchEvent(event);
        }}"
      >
        <vaadin-icon
          slot="prefix"
          icon="dorc:plus"
          style="color: var(--dorc-link-color)"
        ></vaadin-icon>
        Add Database...
      </vaadin-button>
    `;
  }

  environmentNamesHeaderRenderer() {
    return html`
      <vaadin-text-field
        placeholder="Environments"
        clear-button-visible
        focus-target
        style="width: 120px"
        theme="small"
        @input="${(e: InputEvent) => {
          const textField = e.target as TextField;
          this.dispatchEvent(
            new CustomEvent('searching-databases-started', {
              detail: {
                field: environmentNames,
                value: textField?.value
              },
              bubbles: true,
              composed: true
            })
          );
        }}"
      ></vaadin-text-field>
    `;
  }

  instanceHeaderRenderer() {
    return html`<vaadin-grid-sorter
        direction="asc"
        path="ServerName"
        style="align-items: normal"
      ></vaadin-grid-sorter>
      <vaadin-text-field
        placeholder="Instance"
        clear-button-visible
        focus-target
        style="width: 120px"
        theme="small"
        @input="${(e: InputEvent) => {
          const textField = e.target as TextField;
          this.dispatchEvent(
            new CustomEvent('searching-databases-started', {
              detail: {
                field: serverName,
                value: textField?.value
              },
              bubbles: true,
              composed: true
            })
          );
        }}"
      ></vaadin-text-field> `;
  }

  dbNameHeaderRenderer() {
    return html`<vaadin-grid-sorter
        path="Name"
        style="align-items: normal"
      ></vaadin-grid-sorter>
      <vaadin-text-field
        placeholder="Database"
        clear-button-visible
        focus-target
        style="width: 120px"
        theme="small"
        @input="${(e: InputEvent) => {
          const textField = e.target as TextField;
          this.dispatchEvent(
            new CustomEvent('searching-databases-started', {
              detail: {
                field: name,
                value: textField?.value
              },
              bubbles: true,
              composed: true
            })
          );
        }}"
      ></vaadin-text-field> `;
  }

  appTagsHeaderRenderer() {
    return html`<vaadin-grid-sorter
        path="Tags"
        style="align-items: normal"
      ></vaadin-grid-sorter>
      <vaadin-text-field
        id="tags-search"
        placeholder="Tags"
        clear-button-visible
        focus-target
        style="width: 120px"
        theme="small"
        @value-changed="${(e: CustomEvent) => {
          const textField = e.target as TextField;
          this.dispatchEvent(
            new CustomEvent('searching-databases-started', {
              detail: {
                field: tags,
                value: textField?.value
              },
              bubbles: true,
              composed: true
            })
          );
        }}"
      ></vaadin-text-field> `;
  }

  private environmentNamesRenderer = (item: DatabaseApiModel) => {
    const database = item;
    const envNames = database.EnvironmentNames?.sort();

    return html`
      <vaadin-horizontal-layout style="align-items: center;" theme="spacing">
        <vaadin-vertical-layout style="line-height: var(--lumo-line-height-s);">
          ${map(
            envNames,
            (i: string) =>
              html` <button
                class="env"
                @click="${() =>
                  this.dispatchEvent(
                    new CustomEvent('open-environment-details', {
                      detail: {
                        envName: i
                      },
                      bubbles: true,
                      composed: true
                    })
                  )}"
                style="font-size: var(--lumo-font-size-s); color: var(--lumo-secondary-text-color);"
              >
                ${i}
              </button>`
          )}
        </vaadin-vertical-layout>
      </vaadin-horizontal-layout>
    `;
  };

  openEnvironmentDetails(event: CustomEvent) {
    const api2 = new RefDataEnvironmentsApi(dorcApiConfiguration);
    api2.refDataEnvironmentsGet({ env: event.detail.envName }).subscribe({
      next: (data: EnvironmentApiModel[]) => {
        if (data[0] !== null) {
          const event = new CustomEvent('open-env-detail', {
            detail: {
              Environment: data[0]
            },
            bubbles: true,
            composed: true
          });
          this.dispatchEvent(event);
        } else {
          const notification = new ErrorNotification();
          notification.setAttribute(
            'errorMessage',
            'No Environment Information located'
          );
          this.shadowRoot?.appendChild(notification);
          notification.open();
        }
      },
      error: (err: any) => {
        if (err.status === 403) {
          const notification = new ErrorNotification();
          notification.setAttribute('errorMessage', err.response);
          this.shadowRoot?.appendChild(notification);
          notification.open();
        }
        console.error(err);
      },
      complete: () => console.log('done loading environment')
    });
  }

  _boundDatabasesButtonsRenderer(item: AttachedDatabases) {
    const database = item as DatabaseApiModel;
    return html` <database-controls
      .envId="${0}"
      .readonly="${!database.UserEditable}"
      .databaseDetails="${database}"
    >
    </database-controls>`;
  }

  private tagsRenderer = (database: DatabaseApiModel) => {
    const appTags = normaliseTags(database.Tags);

    return html`
      ${map(
        appTags,
        value =>
          html` <button
            style="border: 0px"
            class="tag"
            @click="${() =>
              this.dispatchEvent(
                new CustomEvent('filter-tags-database-list', {
                  detail: {
                    value
                  },
                  bubbles: true,
                  composed: true
                })
              )}"
          >
            ${value}
          </button>`
      )}
    `;
  };

  private connectivityStatusRenderer = (database: DatabaseApiModel) => {
    const isReachable = database.IsReachable;
    const lastChecked = database.LastChecked
      ? new Date(database.LastChecked)
      : null;
    const unreachableSince = database.UnreachableSince
      ? new Date(database.UnreachableSince)
      : null;
    const oneWeekAgo = new Date(Date.now() - 7 * 24 * 60 * 60 * 1000);

    let statusHtml;
    let title: string;

    if (lastChecked === null) {
      statusHtml = html`<span style="color: var(--lumo-secondary-text-color);">Not checked</span>`;
      title = 'Connectivity has not been checked yet';
    } else if (isReachable === true) {
      statusHtml = html`<vaadin-icon
          icon="dorc:check"
          style="color: var(--lumo-success-color);"
        ></vaadin-icon>
        <span>Online</span>`;
      title = `Last checked: ${lastChecked.toLocaleString()}`;
    } else if (unreachableSince !== null && unreachableSince < oneWeekAgo) {
      statusHtml = html`<vaadin-icon
          icon="dorc:warning"
          style="color: var(--lumo-error-color);"
        ></vaadin-icon>
        <span>Unreachable (7+ days)</span>`;
      title = `Unreachable since: ${unreachableSince.toLocaleString()}`;
    } else {
      statusHtml = html`<vaadin-icon
          icon="dorc:alert-circle"
          style="color: var(--lumo-warning-text-color, var(--lumo-warning-color));"
        ></vaadin-icon>
        <span>Unreachable</span>`;
      title = `Unreachable since: ${unreachableSince ? unreachableSince.toLocaleString() : lastChecked.toLocaleString()}`;
    }

    return html`<div
      title="${title}"
      style="display: flex; align-items: center; gap: 4px;"
    >
      ${statusHtml}
    </div>`;
  };

  protected firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);

    this.addEventListener(
      'edit-database',
      this.openEditDatabaseDialog as EventListener
    );
    this.addEventListener(
      'manage-database-tags',
      this.openManageDatabaseTagsDialog as EventListener
    );
    this.addEventListener(
      'database-deleted',
      this.databaseDeleted as EventListener
    );
    this.addEventListener(
      'filter-tags-database-list',
      this.filterTagsDatabaseList as EventListener
    );

    this.addEventListener(
      'refresh-databases',
      this.updateGrid as EventListener
    );

    this.addEventListener(
      'databases-loaded',
      this.databasesLoaded as EventListener
    );

    this.addEventListener(
      'searching-databases-started',
      this.searchingDatabasesStarted as EventListener
    );

    this.addEventListener(
      'searching-databases-finished',
      this.searchingDatabasesFinished as EventListener
    );

    this.addEventListener(
      'open-add-edit-database-dialog',
      this.openAddEditDatabaseDialog as EventListener
    );
    this.addEventListener(
      'open-environment-details',
      this.openEnvironmentDetails as EventListener
    );
  }

  filterTagsDatabaseList(e: CustomEvent) {
    const search = this.shadowRoot?.getElementById('tags-search') as TextField;
    search.value = e.detail.value;
  }

  databaseDeleted(e: CustomEvent) {
    Notification.show(`Database ${e.detail.database.Name} deleted`, {
      theme: 'success',
      position: 'bottom-start',
      duration: 5000
    });
    this.updateGrid();
  }

  databaseCreated(e: CustomEvent) {
    this.updateGrid();
    Notification.show(`Database ${e.detail.data.Name} created`, {
      theme: 'success',
      position: 'bottom-start',
      duration: 5000
    });
    this.addEditDatabaseDialogOpened = false;
  }

  openEditDatabaseDialog(e: CustomEvent) {
    this.selectedDatabase = e.detail.database;
    this.addEditDatabaseDialogOpened = true;
  }

  openManageDatabaseTagsDialog(e: CustomEvent) {
    this.selectedDatabase = e.detail.database;
    this.manageTagsDialogOpened = true;
  }

  databaseUpdated(e: CustomEvent) {
    this.updateGrid();
    Notification.show(`Database details updated for ${e.detail.data.Name}`, {
      theme: 'success',
      position: 'bottom-start',
      duration: 5000
    });
    this.addEditDatabaseDialogOpened = false;
  }

  private openAddEditDatabaseDialog() {
    this.selectedDatabase = this.getEmptyDatabase();
    this.addEditDatabaseDialogOpened = true;
  }

  private getEmptyDatabase(): DatabaseApiModel {
    return {
      AdGroup: '',
      ArrayName: '',
      ServerName: '',
      Tags: [],
      Name: '',
      EnvironmentNames: [],
      Id: 0,
      UserEditable: true
    };
  }
}
