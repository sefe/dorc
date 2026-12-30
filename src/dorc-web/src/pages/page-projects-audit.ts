import {
  columnBodyRenderer,
  columnHeaderRenderer,
  gridRowDetailsRenderer
} from '@vaadin/grid/lit';
import '@vaadin/button';
import '../components/dorc-spinner';
import {
  GridCellPartNameGenerator,
  GridDataProviderCallback,
  GridDataProviderParams,
  GridSorterDefinition
} from '@vaadin/grid';
import '@vaadin/grid';
import '@vaadin/grid/vaadin-grid-sort-column';
import '@vaadin/grid/vaadin-grid-sorter';
import '@vaadin/horizontal-layout';
import '../icons/dorc-icons.js';
import '@vaadin/icon';
import '@vaadin/text-field';
import { PropertyValues, css } from 'lit';
import { customElement, property, state } from 'lit/decorators.js';
import { html } from 'lit/html.js';
import { ref } from 'lit/directives/ref.js';
import { PagedDataSorting, RefDataProjectAuditApi } from '../apis/dorc-api';
import { PagedDataFilter, RefDataAuditApiModel } from '../apis/dorc-api/models';
import { GetRefDataAuditListResponseDto } from '../apis/dorc-api/models/GetRefDataAuditListResponseDto';
import { PageElement } from '../helpers/page-element';
import { ResponsiveMixin } from '../helpers/responsive-mixin';
import {
  buildSideBySide,
  computeCharDiff,
  computeLineDiff,
  prettyJson
} from '../helpers/text-diff';
import { getShortLogonName } from '../helpers/user-extensions';
import { dorcApiConfiguration } from '../services/dorc-api-configuration';

@customElement('page-projects-audit')
export class PageProjectsAudit extends ResponsiveMixin(PageElement) {
  @property({ type: Boolean }) loading = true;

  @property({ type: Boolean }) searching = false;

  // Restricts the feed to a single project when set via the ?projectId= query
  // parameter (the row-level Audit button on project-controls navigates here
  // with this set). Server-side: passed straight through as the projectId
  // parameter on PUT /RefDataProjectAudit.
  private restrictToProjectId: number | null = null;

  private userFilter = '';

  private actionFilter = '';

  // Audit rows whose row-details slot is currently expanded. Bound directly to
  // the grid's .detailsOpenedItems; mutations replace the array (rather than
  // pushing) so lit picks up the change and re-applies the binding.
  @state() private openedItems: RefDataAuditApiModel[] = [];

  static get styles() {
    return css`
      :host {
        display: flex;
        flex-direction: column;
        height: 100%;
        min-height: 0;
        --audit-row-add-bg: color-mix(
          in srgb,
          var(--dorc-success-bg) 35%,
          var(--dorc-bg-primary)
        );
        --audit-row-remove-bg: color-mix(
          in srgb,
          var(--dorc-failure-bg) 35%,
          var(--dorc-bg-primary)
        );
        --audit-char-add-bg: var(--dorc-success-bg);
        --audit-char-remove-bg: var(--dorc-failure-bg);
      }
      vaadin-grid#grid {
        flex: 1 1 auto;
        min-height: 0;
        overflow: auto;
        --divider-color: var(--dorc-border-color);
      }
      vaadin-grid#grid::part(create-type) {
        background-color: var(--audit-row-add-bg);
      }
      vaadin-grid#grid::part(delete-type) {
        background-color: var(--audit-row-remove-bg);
      }
      .muted {
        color: var(--dorc-text-secondary);
        font-style: italic;
      }
      pre.value {
        white-space: pre-wrap;
        margin: 0;
        font-size: 11px;
        font-family: monaco, Consolas, 'Lucida Console', monospace;
      }
      .diff-line {
        white-space: pre-wrap;
        font-family: monaco, Consolas, 'Lucida Console', monospace;
        font-size: 11px;
      }
      .line-add {
        background-color: var(--audit-row-add-bg);
      }
      .line-remove {
        background-color: var(--audit-row-remove-bg);
      }
      .highlight {
        background-color: var(--audit-char-add-bg);
      }
      .highlight-removed {
        background-color: var(--audit-char-remove-bg);
      }
      /* Side-by-side diff: two columns, paired rows. Old (left) / new (right).
         Each row is a pair of cells in a CSS grid; cells get highlight classes
         based on the op kind. Long lines wrap within the cell. */
      .diff-grid {
        display: grid;
        grid-template-columns: 1fr 1fr;
        column-gap: 0;
        font-family: monaco, Consolas, 'Lucida Console', monospace;
        font-size: 11px;
        line-height: 1.4;
      }
      .diff-cell {
        padding: 1px 8px;
        white-space: pre-wrap;
        word-break: break-word;
        border-right: 1px solid var(--dorc-border-color);
        min-height: 1.4em;
      }
      .diff-cell.right {
        border-right: none;
      }
      .summary-counts {
        font-size: 12px;
      }
      .summary-counts .added {
        color: var(--dorc-success-color, #4caf50);
        font-weight: 600;
      }
      .summary-counts .removed {
        color: var(--dorc-error-color);
        font-weight: 600;
      }
      .summary-sections {
        font-size: 11px;
        color: var(--dorc-text-secondary);
        margin-top: 2px;
        white-space: nowrap;
        overflow: hidden;
        text-overflow: ellipsis;
      }
      .details-pane {
        padding: 8px 12px 12px 36px;
        background: var(--dorc-bg-secondary);
      }
      /* The header sits outside the scrollable area so it always stays
         pinned at the top regardless of how vaadin-grid renders the
         row-details slot — a stickier sticky than position: sticky. */
      .diff-header {
        display: grid;
        grid-template-columns: 1fr 1fr;
        font-size: 11px;
        font-weight: 600;
        color: var(--dorc-text-secondary);
        background: var(--dorc-bg-secondary);
        padding: 4px 0;
        margin-bottom: 4px;
      }
      .diff-header > div {
        padding: 0 8px;
        border-right: 1px solid var(--dorc-border-color);
      }
      .diff-header > div.right {
        border-right: none;
      }
      /* Wrapper around the scrollable diff and the overview ruler. The
         max-height moves here so both children share the same vertical box
         and the ruler can position markers as a percentage of total content. */
      .diff-viewport {
        display: flex;
        position: relative;
        max-height: 60vh;
      }
      .diff-pane-scroll {
        flex: 1 1 auto;
        min-width: 0;
        overflow: auto;
      }
      /* Scroll overview ruler: a thin column to the right of the scroll pane
         showing every changed row as a coloured tick at its proportional
         vertical position, with a translucent box marking the visible
         viewport. Clicking jumps the diff to that point. */
      .diff-overview {
        position: relative;
        flex: 0 0 12px;
        width: 12px;
        background: var(--dorc-bg-secondary);
        border-left: 1px solid var(--dorc-border-color);
        cursor: pointer;
        overflow: hidden;
      }
      .diff-overview:focus-visible {
        outline: 2px solid var(--dorc-link-color);
        outline-offset: -2px;
      }
      .diff-overview-marker {
        position: absolute;
        left: 1px;
        right: 1px;
        min-height: 2px;
        border-radius: 1px;
        pointer-events: none;
      }
      .diff-overview-marker.marker-add {
        background-color: var(--dorc-success-color, #4caf50);
      }
      .diff-overview-marker.marker-remove {
        background-color: var(--dorc-error-color);
      }
      .diff-overview-marker.marker-change {
        background-color: var(--dorc-link-color);
      }
      .diff-overview-viewport {
        position: absolute;
        left: 0;
        right: 0;
        background: color-mix(
          in srgb,
          var(--dorc-text-secondary) 18%,
          transparent
        );
        border-top: 1px solid
          color-mix(in srgb, var(--dorc-text-secondary) 45%, transparent);
        border-bottom: 1px solid
          color-mix(in srgb, var(--dorc-text-secondary) 45%, transparent);
        pointer-events: none;
      }
      vaadin-icon.chevron {
        cursor: pointer;
        color: var(--dorc-text-secondary);
        --vaadin-icon-size: 12px;
        width: 12px;
        height: 12px;
        opacity: 0.45;
        transition: opacity 120ms ease;
      }
      vaadin-icon.chevron:hover {
        opacity: 1;
      }
      @media (max-width: 768px) {
        vaadin-grid-cell-content {
          white-space: normal;
          word-wrap: break-word;
          overflow-wrap: break-word;
        }
      }
    `;
  }

  render() {
    return html`
      <dorc-spinner
        ?hidden="${!(this.loading || this.searching)}"
      ></dorc-spinner>
      <vaadin-grid
        id="grid"
        column-reordering-allowed
        multi-sort
        theme="compact row-stripes no-row-borders no-border"
        .dataProvider="${this.getProjectAudit}"
        .cellPartNameGenerator="${this.cellPartNameGenerator}"
        .detailsOpenedItems="${this.openedItems}"
        ${gridRowDetailsRenderer(this.detailsRenderer, [])}
        @active-item-changed="${this.onActiveItemChanged}"
        style="width: 100%; z-index: 1"
        ?hidden="${this.loading}"
      >
        <vaadin-grid-column
          header=""
          ${columnBodyRenderer(this.chevronRenderer, [this.openedItems])}
          width="40px"
          flex-grow="0"
          frozen
          ?hidden="${this._narrowScreen}"
        ></vaadin-grid-column>
        <vaadin-grid-column
          path="Project.ProjectName"
          header="Project"
          ${columnBodyRenderer(this.projectNameRenderer, [])}
          resizable
          auto-width
          flex-grow="0"
        ></vaadin-grid-column>
        <vaadin-grid-column
          path="Username"
          header="User"
          ${columnHeaderRenderer(this.userHeaderRenderer, [])}
          resizable
          auto-width
          flex-grow="0"
        ></vaadin-grid-column>
        <vaadin-grid-column
          path="Action"
          header="Action"
          ${columnHeaderRenderer(this.actionHeaderRenderer, [])}
          resizable
          auto-width
          flex-grow="0"
        ></vaadin-grid-column>
        <vaadin-grid-sort-column
          path="Date"
          header="Date"
          direction="desc"
          ${columnBodyRenderer(this.dateRenderer, [])}
          resizable
          auto-width
          flex-grow="0"
        ></vaadin-grid-sort-column>
        <vaadin-grid-column
          header="Value"
          ${columnBodyRenderer(this.valueRenderer, [])}
          resizable
          flex-grow="1"
          ?hidden="${this._narrowScreen}"
        ></vaadin-grid-column>
      </vaadin-grid>
    `;
  }

  connectedCallback() {
    super.connectedCallback();
    const params = new URLSearchParams(window.location.search);
    const idParam = params.get('projectId');
    const parsedId = idParam ? Number(idParam) : NaN;
    if (!Number.isNaN(parsedId) && parsedId > 0) {
      this.restrictToProjectId = parsedId;
    }
  }

  protected firstUpdated(_changedProperties: PropertyValues) {
    super.firstUpdated(_changedProperties);

    this.addEventListener(
      'project-audit-loaded',
      this.auditLoaded as EventListener
    );
    this.addEventListener(
      'searching-project-audit-started',
      this.searchingStarted as EventListener
    );
    this.addEventListener(
      'searching-project-audit-finished',
      this.searchingFinished as EventListener
    );
  }

  private searchingStarted() {
    this.searching = true;
  }

  private searchingFinished() {
    this.searching = false;
  }

  private auditLoaded() {
    this.loading = false;
  }

  private cellPartNameGenerator: GridCellPartNameGenerator<RefDataAuditApiModel> =
    (_column, model) => {
      const action = model.item?.Action;
      if (action === 'Create') return 'create-type';
      if (action === 'Delete') return 'delete-type';
      return '';
    };

  private projectNameRenderer = (item: RefDataAuditApiModel) => {
    const name = item.Project?.ProjectName;
    if (!name) {
      return html`<span class="muted">(deleted)</span>`;
    }
    return html`<span>${name}</span>`;
  };

  private dateRenderer = (item: RefDataAuditApiModel) => {
    const raw = item?.Date;
    if (!raw) {
      return html``;
    }
    const dt = new Date(raw);
    const formatted = `${dt.toLocaleDateString('en-GB')} ${dt.toLocaleTimeString('en-GB')}`;
    return html`<span>${formatted}</span>`;
  };

  // Value-cell shows a compact summary only — line counts and a few changed
  // section names. The full unified diff lives in the row-details slot
  // (detailsRenderer below) and is opened by clicking the row's chevron.
  private valueRenderer = (item: RefDataAuditApiModel) => {
    const raw = item?.Json;
    if (!raw) {
      return html`<span class="muted">—</span>`;
    }

    const priorRaw = item.PriorJson;
    if (!priorRaw) {
      return html`<span class="muted">first audit · no prior version</span>`;
    }

    const curr = prettyJson(raw);
    const prev = prettyJson(priorRaw);

    if (prev === curr) {
      return html`<span class="muted">no changes</span>`;
    }

    const ops = computeLineDiff(prev, curr);
    const insertCount = ops.filter(o => o.type === 'insert').length;
    const deleteCount = ops.filter(o => o.type === 'delete').length;

    // Try to extract semantic section names from the pretty-printed diff. If
    // the JSON didn't parse, fall back to line counts only.
    const sections = this.extractChangedSections(ops);
    const sectionCount = sections.length;
    const visibleSections = sections.slice(0, 3);
    const overflow = sectionCount - visibleSections.length;

    return html`
      <div class="summary-counts">
        <span class="added">+${insertCount}</span>
        <span class="removed">-${deleteCount}</span>
        lines${
          sectionCount > 0
            ? html` · ${sectionCount} section${sectionCount === 1 ? '' : 's'}`
            : ''
        }
      </div>
      ${
        sectionCount > 0
          ? html`<div class="summary-sections">
              ${visibleSections.join(', ')}${overflow > 0 ? ` +${overflow} more` : ''}
            </div>`
          : ''
      }
    `;
  };

  // Walk the line-LCS ops and infer a section name for each insert/delete.
  // The pretty-printed JSON has a predictable shape: top-level keys at indent
  // 2 (Project, Components), nested object keys at indent 4+, array elements
  // open `{` lines indented further. For each change op, scan backward through
  // the preceding lines (across all op types) to find the nearest enclosing
  // key/index header, building a dotted/bracketed path like
  // `Project.ArtefactsBuildRegex` or `Components[3]`.
  private extractChangedSections(
    ops: { type: 'keep' | 'insert' | 'delete'; line: string }[]
  ): string[] {
    const result: string[] = [];
    const seen = new Set<string>();
    const indentOf = (s: string): number => s.length - s.trimStart().length;
    const keyMatch = (s: string): string | null => {
      const m = s.trimStart().match(/^"([^"\\]+)"\s*:/);
      return m ? m[1] : null;
    };

    // Track a running path as we walk forward: a stack of segments at each
    // open scope. We walk linearly and maintain (segment, indent) pairs.
    type Frame = { segment: string; indent: number; arrayIndex: number | null };
    const stack: Frame[] = [];
    // Counters for array elements per stack-depth scope.
    const arrayCounters = new Map<number, number>();

    const pathString = (): string => {
      const parts: string[] = [];
      for (const f of stack) {
        if (f.arrayIndex !== null) {
          parts.push(`${f.segment}[${f.arrayIndex}]`);
        } else if (f.segment) {
          parts.push(f.segment);
        }
      }
      return parts.join('.');
    };

    for (const op of ops) {
      const line = op.line;
      const trimmed = line.trimEnd();
      const indent = indentOf(trimmed);

      // Pop frames whose indent is >= current line's indent before processing
      // a closer. (Closers `}` `]` are dedented one step from their opener.)
      const isCloser = /^\s*[}\]]/.test(trimmed);
      if (isCloser) {
        while (stack.length && stack[stack.length - 1].indent >= indent) {
          stack.pop();
        }
        continue;
      }

      // Record path for change ops at the current scope.
      if (op.type !== 'keep') {
        const k = keyMatch(line);
        // Build the path; if the changed line itself is `"Key": value,` and the
        // value is primitive, include the key in the section path.
        const base = pathString();
        let label: string;
        if (k && !/[{[]\s*$/.test(trimmed)) {
          label = base ? `${base}.${k}` : k;
        } else {
          label = base || k || '(root)';
        }
        if (label && !seen.has(label)) {
          seen.add(label);
          result.push(label);
        }
      }

      // Push a frame when this line opens an object/array.
      // Forms: `"Key": {` / `"Key": [` open a named scope.
      // `{` alone (often at indent N inside an array) opens an anonymous
      // object; counts as an array element of the enclosing array.
      const opensObject = /[{[]\s*$/.test(trimmed);
      if (opensObject) {
        const k = keyMatch(line);
        if (k) {
          stack.push({ segment: k, indent, arrayIndex: null });
          // Reset the counter scoped at this opener so its inner elements
          // start fresh.
          arrayCounters.set(indent, 0);
        } else if (/^\s*\{\s*$/.test(trimmed)) {
          // Anonymous object: array element. The enclosing scope is an array
          // (the most recent named frame whose line ended in `[`). Increment
          // its counter and reflect in the top frame's arrayIndex.
          const top = stack[stack.length - 1];
          if (top) {
            const prev = top.arrayIndex ?? -1;
            top.arrayIndex = prev + 1;
          }
        }
      }
    }

    return result;
  }

  // Row-details slot: full side-by-side diff. Old version on the left, new on
  // the right, with corresponding lines paired. No context collapsing — every
  // line is rendered (the user wanted full context for navigation). The
  // surrounding details-pane has its own internal scroll (CSS), so the grid
  // row metadata above stays visible while the user scrolls the diff content.
  private detailsRenderer = (item: RefDataAuditApiModel) => {
    const raw = item?.Json;
    if (!raw) {
      return html`<div class="details-pane muted">—</div>`;
    }
    const priorRaw = item.PriorJson;
    const curr = prettyJson(raw);
    if (!priorRaw) {
      return html`<div class="details-pane">
        <pre class="value">${curr}</pre>
      </div>`;
    }
    const prev = prettyJson(priorRaw);
    if (prev === curr) {
      return html`<div class="details-pane">
        <pre class="value">${curr}</pre>
      </div>`;
    }
    const ops = computeLineDiff(prev, curr);
    const rows = buildSideBySide(ops);
    const cells: unknown[] = [];
    // Markers are emitted in row order so the overview ruler can render each
    // change at its proportional vertical position (idx / totalRows). Keep
    // rows produce no marker.
    const markers: { idx: number; cls: string }[] = [];
    rows.forEach((r, idx) => {
      if (r.kind === 'change') markers.push({ idx, cls: 'marker-change' });
      else if (r.kind === 'insert') markers.push({ idx, cls: 'marker-add' });
      else if (r.kind === 'delete') markers.push({ idx, cls: 'marker-remove' });

      // Pure insert/delete lines: tint the whole cell — there's no paired
      // counterpart to diff against, so the entire line is what changed.
      // 'change' rows (a delete paired with an insert) get character-level
      // highlighting instead, so only the characters that actually differ are
      // tinted. Matches the per-record audit pages (scripts/variables/daemons).
      if (r.kind === 'change' && r.left !== null && r.right !== null) {
        const charOps = computeCharDiff(r.left, r.right);
        const leftFrags = charOps.map(op => {
          if (op.type === 'keep') return html`${op.value}`;
          if (op.type === 'delete')
            return html`<span class="highlight-removed">${op.value}</span>`;
          return html``;
        });
        const rightFrags = charOps.map(op => {
          if (op.type === 'keep') return html`${op.value}`;
          if (op.type === 'insert')
            return html`<span class="highlight">${op.value}</span>`;
          return html``;
        });
        cells.push(html`<div class="diff-cell">${leftFrags}</div>`);
        cells.push(html`<div class="diff-cell right">${rightFrags}</div>`);
      } else {
        const leftCls =
          r.kind === 'delete' ? 'diff-cell line-remove' : 'diff-cell';
        const rightCls =
          r.kind === 'insert' ? 'diff-cell right line-add' : 'diff-cell right';
        cells.push(html`<div class="${leftCls}">${r.left ?? ''}</div>`);
        cells.push(html`<div class="${rightCls}">${r.right ?? ''}</div>`);
      }
    });

    const totalRows = rows.length;
    const markerEls = markers.map(m => {
      const top = (m.idx / totalRows) * 100;
      const height = (1 / totalRows) * 100;
      return html`<div
        class="diff-overview-marker ${m.cls}"
        data-row-idx="${m.idx}"
        style="top: ${top}%; height: ${height}%;"
      ></div>`;
    });

    return html`
      <div class="details-pane">
        <div class="diff-header">
          <div>Before</div>
          <div class="right">After</div>
        </div>
        <div class="diff-viewport">
          <div
            class="diff-pane-scroll"
            ${ref(this.onDiffPaneReady)}
            @scroll="${this.onDiffScroll}"
          >
            <div class="diff-grid">${cells}</div>
          </div>
          <div
            class="diff-overview"
            role="button"
            tabindex="0"
            aria-label="Diff overview, ${markers.length} changed row${markers.length === 1 ? '' : 's'}. Press Enter or Down Arrow to jump to the next change, Up Arrow for previous."
            title="${markers.length} changed row${markers.length === 1 ? '' : 's'} · click or press Enter to jump"
            @click="${this.onOverviewClick}"
            @keydown="${this.onOverviewKeydown}"
          >
            ${markerEls}
            <div class="diff-overview-viewport"></div>
          </div>
        </div>
      </div>
    `;
  };

  private lastOverviewKeyNav = new WeakMap<
    HTMLElement,
    { index: number; scrollTop: number }
  >();

  // Layout isn't measured until the pane is in the document, so size the
  // viewport indicator and refine marker offsets for wrapped rows on first
  // attach (equivalent of the old renderer requestAnimationFrame).
  private onDiffPaneReady = (el?: Element) => {
    if (!(el instanceof HTMLElement)) return;
    const overview = el.parentElement?.querySelector(
      '.diff-overview'
    ) as HTMLElement | null;
    const viewport = el.parentElement?.querySelector(
      '.diff-overview-viewport'
    ) as HTMLElement | null;
    requestAnimationFrame(() => {
      if (overview) this.updateOverviewMarkers(el, overview);
      if (viewport) this.updateOverviewViewport(el, viewport);
    });
  };

  // Refine marker top/height percentages using rendered .diff-cell geometry so
  // wrapped multi-line rows don't cause markers below them to drift.
  private updateOverviewMarkers(pane: HTMLElement, overview: HTMLElement) {
    if (pane.scrollHeight <= 0) return;
    const cells = pane.querySelectorAll<HTMLElement>('.diff-grid > .diff-cell');
    if (cells.length === 0) return;
    const markers = overview.querySelectorAll<HTMLElement>(
      '.diff-overview-marker[data-row-idx]'
    );
    markers.forEach(marker => {
      const rowIdx = Number(marker.dataset.rowIdx);
      if (!Number.isInteger(rowIdx) || rowIdx < 0) return;
      const leftCell = cells[rowIdx * 2];
      const rightCell = cells[rowIdx * 2 + 1];
      if (!leftCell) return;
      const rowHeight = Math.max(
        leftCell.offsetHeight,
        rightCell?.offsetHeight ?? 0
      );
      if (rowHeight <= 0) return;
      marker.style.top = `${(leftCell.offsetTop / pane.scrollHeight) * 100}%`;
      marker.style.height = `${(rowHeight / pane.scrollHeight) * 100}%`;
    });
  }

  // Sync the translucent viewport box on the overview ruler with the diff
  // pane's current scroll position. Hidden when content fits without
  // scrolling so the ruler doesn't suggest a scroll that isn't possible.
  private updateOverviewViewport(pane: HTMLElement, viewport: HTMLElement) {
    if (pane.scrollHeight <= pane.clientHeight) {
      viewport.style.display = 'none';
      return;
    }
    viewport.style.display = '';
    const top = (pane.scrollTop / pane.scrollHeight) * 100;
    const height = (pane.clientHeight / pane.scrollHeight) * 100;
    viewport.style.top = `${top}%`;
    viewport.style.height = `${height}%`;
  }

  private onDiffScroll = (e: Event) => {
    const pane = e.currentTarget as HTMLElement;
    const viewport = pane.parentElement?.querySelector(
      '.diff-overview-viewport'
    ) as HTMLElement | null;
    if (viewport) this.updateOverviewViewport(pane, viewport);
  };

  // Click anywhere on the overview ruler to centre the diff scroll on that
  // proportional point — the same interaction model as VS Code's overview
  // ruler / GitHub's diff minimap.
  private onOverviewClick = (e: MouseEvent) => {
    const overview = e.currentTarget as HTMLElement;
    const pane = overview.parentElement?.querySelector(
      '.diff-pane-scroll'
    ) as HTMLElement | null;
    if (!pane) return;
    const rect = overview.getBoundingClientRect();
    // Bail on a degenerate (collapsed) ruler — dividing by 0 would taint the
    // scrollTo target with NaN/Infinity.
    if (rect.height <= 0) return;
    this.lastOverviewKeyNav.delete(overview);
    // Clamp into [0, 1] so a clientY outside the ruler (synthetic events,
    // racy resize) still produces a sensible target.
    const ratio = Math.min(
      1,
      Math.max(0, (e.clientY - rect.top) / rect.height)
    );
    const target = ratio * pane.scrollHeight - pane.clientHeight / 2;
    pane.scrollTo({
      top: Math.max(0, Math.min(target, pane.scrollHeight - pane.clientHeight)),
      behavior: 'smooth'
    });
  };

  // Keyboard equivalent of clicking the ruler: cycles through the change
  // markers so the ruler remains usable without a mouse. Enter/Space/Down
  // jump to the next change, Up jumps to the previous, Home/End to the
  // first/last. Marker pixel positions are derived from the rendered
  // marker DOM (style.top is set as a percentage of pane.scrollHeight).
  private onOverviewKeydown = (e: KeyboardEvent) => {
    const key = e.key;
    if (
      key !== 'Enter' &&
      key !== ' ' &&
      key !== 'ArrowDown' &&
      key !== 'ArrowUp' &&
      key !== 'Home' &&
      key !== 'End'
    ) {
      return;
    }
    e.preventDefault();
    const overview = e.currentTarget as HTMLElement;
    const pane = overview.parentElement?.querySelector(
      '.diff-pane-scroll'
    ) as HTMLElement | null;
    if (!pane) return;
    const markers = Array.from(
      overview.querySelectorAll<HTMLElement>('.diff-overview-marker')
    );
    if (markers.length === 0) return;

    const positions = markers
      .map(m => (parseFloat(m.style.top) / 100) * pane.scrollHeight)
      .sort((a, b) => a - b);

    const viewCenter = pane.scrollTop + pane.clientHeight / 2;
    const last = this.lastOverviewKeyNav.get(overview);
    const useTrackedIndex =
      last !== undefined &&
      last.index >= 0 &&
      last.index < positions.length &&
      Math.abs(pane.scrollTop - last.scrollTop) <= 1;

    let targetIndex: number;
    if (key === 'Home') {
      targetIndex = 0;
    } else if (key === 'End') {
      targetIndex = positions.length - 1;
    } else if (key === 'ArrowUp') {
      if (useTrackedIndex) {
        targetIndex = (last.index - 1 + positions.length) % positions.length;
      } else {
        let prevIdx = -1;
        for (let i = positions.length - 1; i >= 0; i--) {
          if (positions[i] < viewCenter - 1) {
            prevIdx = i;
            break;
          }
        }
        targetIndex = prevIdx === -1 ? positions.length - 1 : prevIdx;
      }
    } else {
      // Enter, Space, ArrowDown — next change, cycling at the end.
      if (useTrackedIndex) {
        targetIndex = (last.index + 1) % positions.length;
      } else {
        const nextIdx = positions.findIndex(p => p > viewCenter + 1);
        targetIndex = nextIdx === -1 ? 0 : nextIdx;
      }
    }

    const maxScrollTop = Math.max(0, pane.scrollHeight - pane.clientHeight);
    const clampedTop = Math.max(
      0,
      Math.min(positions[targetIndex] - pane.clientHeight / 2, maxScrollTop)
    );
    this.lastOverviewKeyNav.set(overview, {
      index: targetIndex,
      scrollTop: clampedTop
    });
    pane.scrollTo({
      top: clampedTop,
      behavior: 'smooth'
    });
  };
  private chevronRenderer = (item: RefDataAuditApiModel) => {
    const isOpen = this.openedItems.indexOf(item) !== -1;
    const icon = isOpen ? 'dorc:chevron-down' : 'dorc:chevron-right';
    return html`<vaadin-icon class="chevron" icon="${icon}"></vaadin-icon>`;
  };

  // Vaadin grid fires active-item-changed when a row body is clicked. Toggle
  // the row's expanded state and reset activeItem so a second click on the
  // same row collapses it (otherwise vaadin treats the row as "still active"
  // and doesn't fire).
  private onActiveItemChanged = (e: CustomEvent) => {
    const item = e.detail.value as RefDataAuditApiModel | null;
    if (!item) return;
    const idx = this.openedItems.indexOf(item);
    if (idx === -1) {
      this.openedItems = [...this.openedItems, item];
    } else {
      this.openedItems = [
        ...this.openedItems.slice(0, idx),
        ...this.openedItems.slice(idx + 1)
      ];
    }
    const grid = e.currentTarget as { activeItem?: unknown } | null;
    // The chevron column depends on openedItems, so it flips on its own.
    if (grid) grid.activeItem = null;
  };

  userHeaderRenderer = () => {
    return html`
      <vaadin-horizontal-layout style="align-items: center;" theme="spacing-xs">
        <vaadin-grid-sorter path="Username">User</vaadin-grid-sorter>
        <vaadin-text-field
          placeholder="User"
          clear-button-visible
          focus-target
          style="width: 100px"
          theme="small"
          @input="${(e: InputEvent) => {
            const tf = e.target as HTMLInputElement;
            this.userFilter = tf?.value ?? '';
            this.refreshGrid();
          }}"
        ></vaadin-text-field>
      </vaadin-horizontal-layout>
    `;
  };

  actionHeaderRenderer = () => {
    return html`
      <vaadin-horizontal-layout style="align-items: center;" theme="spacing-xs">
        <vaadin-grid-sorter path="Action">Action</vaadin-grid-sorter>
        <vaadin-text-field
          placeholder="Action"
          clear-button-visible
          focus-target
          style="width: 80px"
          theme="small"
          @input="${(e: InputEvent) => {
            const tf = e.target as HTMLInputElement;
            this.actionFilter = tf?.value ?? '';
            this.refreshGrid();
          }}"
        ></vaadin-text-field>
      </vaadin-horizontal-layout>
    `;
  };

  private refreshGrid() {
    this.dispatchEvent(
      new CustomEvent('searching-project-audit-started', {
        detail: {},
        bubbles: true,
        composed: true
      })
    );
    // Drop any expanded rows — their item references won't survive a refetch.
    this.openedItems = [];
    this.shadowRoot?.querySelector('vaadin-grid')?.clearCache();
  }

  getProjectAudit = (
    params: GridDataProviderParams<RefDataAuditApiModel>,
    callback: GridDataProviderCallback<RefDataAuditApiModel>
  ) => {
    const filters: PagedDataFilter[] = [];
    if (this.userFilter) {
      filters.push({ Path: 'Username', FilterValue: this.userFilter });
    }
    if (this.actionFilter) {
      filters.push({ Path: 'Action', FilterValue: this.actionFilter });
    }

    const api = new RefDataProjectAuditApi(dorcApiConfiguration);
    api
      .refDataProjectAuditPut({
        projectId: this.restrictToProjectId ?? undefined,
        pagedDataOperators: {
          Filters: filters,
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
        next: (data: GetRefDataAuditListResponseDto) => {
          const items = data.Items ?? [];
          items.forEach(
            item => (item.Username = getShortLogonName(item.Username))
          );
          this.dispatchEvent(
            new CustomEvent('searching-project-audit-finished', {
              detail: {},
              bubbles: true,
              composed: true
            })
          );
          callback(items, data.TotalItems);
        },
        error: (err: any) => console.error(err),
        complete: () => {
          this.dispatchEvent(
            new CustomEvent('project-audit-loaded', {
              detail: {},
              bubbles: true,
              composed: true
            })
          );
        }
      });
  };
}
