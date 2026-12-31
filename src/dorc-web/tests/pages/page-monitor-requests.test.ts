import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render } from 'lit';

// --- Hoisted mock values (available before vi.mock factories run) ---
// Cast to `any` so test code can index `.mock.calls[i][j]` without strict-mode
// noise; vi.fn()'s inferred call tuple is empty when the factory takes no args.
const { mockRequestStatusesPut, mockSubscribe } = vi.hoisted(() => {
  const mockSubscribe = vi.fn();
  const mockRequestStatusesPut: any = vi.fn(() => ({
    subscribe: mockSubscribe
  }));
  return { mockRequestStatusesPut, mockSubscribe };
});

// --- Mock all heavy dependencies ---

// Vaadin web component side-effect registrations
vi.mock('@vaadin/grid/vaadin-grid', () => ({}));
vi.mock('@vaadin/grid/vaadin-grid-column', () => ({}));
vi.mock('@vaadin/grid/vaadin-grid-filter', () => ({}));
vi.mock('@vaadin/grid/vaadin-grid-sort-column', () => ({}));
vi.mock('@vaadin/grid/vaadin-grid-sorter', () => ({}));
vi.mock('@vaadin/text-field', () => ({}));
vi.mock('@vaadin/combo-box', () => ({}));
vi.mock('@vaadin/notification', () => ({
  Notification: { show: vi.fn() }
}));

// Internal component side-effect registrations
vi.mock('../../src/components/grid-button-groups/request-controls', () => ({}));
vi.mock('../../src/components/notifications/error-notification', () => ({
  ErrorNotification: class {
    constructor() {
      const element = document.createElement('div') as HTMLDivElement & {
        open: ReturnType<typeof vi.fn>;
      };
      element.open = vi.fn();
      return element;
    }
  }
}));
vi.mock('../../src/components/connection-status-indicator', () => ({}));

// SignalR
vi.mock('@microsoft/signalr', () => ({
  HubConnectionState: {
    Disconnected: 'Disconnected',
    Connected: 'Connected'
  }
}));
vi.mock('../../src/services/ServerEvents', () => ({
  DeploymentHub: {
    getConnection: vi.fn(() => ({
      onclose: vi.fn(),
      onreconnecting: vi.fn(),
      onreconnected: vi.fn(),
      start: vi.fn(() => Promise.resolve()),
      stop: vi.fn(() => Promise.resolve()),
      state: 'Disconnected'
    }))
  },
  getReceiverRegister: vi.fn(() => ({ register: vi.fn() }))
}));

// Helpers & router
vi.mock('../../src/helpers/user-extensions.js', () => ({
  getShortLogonName: vi.fn((name: string) => name)
}));
vi.mock('../../src/helpers/errorMessage-retriever.js', () => ({
  retrieveErrorMessage: vi.fn((err: unknown) => String(err))
}));
vi.mock('../../src/helpers/html-meta-manager', () => ({
  updateMetadata: vi.fn()
}));

// DOrc API
vi.mock('../../src/apis/dorc-api', () => ({
  Configuration: class {},
  RequestStatusesApi: class {
    requestStatusesPut = mockRequestStatusesPut;
  }
}));

// --- Import component after mocks are defined ---
import { PageMonitorRequests } from '../../src/pages/page-monitor-requests';

/** Flush microtask queue so async firstUpdated (SignalR init) completes. */
async function flushAsync(): Promise<void> {
  await new Promise(resolve => setTimeout(resolve, 0));
}

describe('PageMonitorRequests', () => {
  let el: PageMonitorRequests;

  beforeEach(async () => {
    // Install the mock impl BEFORE mounting so the constructor's initial
    // subscription resolves synchronously rather than dangling pending.
    mockRequestStatusesPut.mockClear();
    mockSubscribe.mockClear();
    mockSubscribe.mockImplementation((handlers: any) => {
      handlers.next?.({ Items: [], TotalItems: 0 });
      handlers.complete?.();
    });

    // Use class constructor directly — more reliable than document.createElement
    el = new PageMonitorRequests();
    document.body.appendChild(el);
    await el.updateComplete;
    await flushAsync();

    // Provide clearCache on the mock grid element (real Vaadin grid is not loaded)
    const grid = el.shadowRoot?.querySelector('#grid');
    if (grid) {
      (grid as any).clearCache = vi.fn();
    }
  });

  afterEach(() => {
    el.remove();
    vi.useRealTimers();
    document.body.innerHTML = '';
  });

  // -------------------------------------------------------
  // Pause/resume live updates
  // -------------------------------------------------------
  describe('toggleAutoRefresh', () => {
    it('stops the hub connection when pausing', async () => {
      const hub = (el as any).hubConnection;
      expect(el.autoRefresh).toBe(true);

      await (el as any).toggleAutoRefresh();

      expect(el.autoRefresh).toBe(false);
      expect(hub.stop).toHaveBeenCalled();
    });

    it('restarts the hub connection when resuming while disconnected', async () => {
      const hub = (el as any).hubConnection;
      hub.state = 'Disconnected';
      el.autoRefresh = false;
      hub.start.mockClear();

      await (el as any).toggleAutoRefresh();

      expect(el.autoRefresh).toBe(true);
      expect(hub.start).toHaveBeenCalled();
    });

    it('waits for an in-flight stop before resuming', async () => {
      const hub = (el as any).hubConnection;
      let finishStop: (() => void) | undefined;
      hub.stop.mockImplementationOnce(
        () =>
          new Promise<void>(resolve => {
            hub.state = 'Disconnecting';
            finishStop = () => {
              hub.state = 'Disconnected';
              resolve();
            };
          })
      );
      hub.start.mockClear();

      await (el as any).toggleAutoRefresh();
      const resume = (el as any).toggleAutoRefresh();

      expect(el.autoRefresh).toBe(true);
      expect(hub.start).not.toHaveBeenCalled();

      finishStop?.();
      await resume;

      expect(hub.start).toHaveBeenCalledTimes(1);
    });

    it('does not reconnect when paused again during an in-flight stop', async () => {
      const hub = (el as any).hubConnection;
      let finishStop: (() => void) | undefined;
      hub.stop.mockImplementationOnce(
        () =>
          new Promise<void>(resolve => {
            hub.state = 'Disconnecting';
            finishStop = () => {
              hub.state = 'Disconnected';
              resolve();
            };
          })
      );
      hub.start.mockClear();

      await (el as any).toggleAutoRefresh();
      const staleResume = (el as any).toggleAutoRefresh();
      await (el as any).toggleAutoRefresh();

      finishStop?.();
      await staleResume;

      expect(el.autoRefresh).toBe(false);
      expect(hub.start).not.toHaveBeenCalled();
    });
  });

  // -------------------------------------------------------
  // Initial state
  // -------------------------------------------------------
  describe('initial state', () => {
    it('has empty project filter', () => {
      expect(el.projectFilter).toBe('');
    });

    it('has empty env filter', () => {
      expect(el.envFilter).toBe('');
    });

    it('has empty build filter', () => {
      expect(el.buildFilter).toBe('');
    });

    it('does not have the old combined detailsFilter property', () => {
      expect((el as any).detailsFilter).toBeUndefined();
    });
  });

  // -------------------------------------------------------
  // Filter event routing (via searching-requests-started)
  // -------------------------------------------------------
  describe('filter event routing', () => {
    beforeEach(() => {
      vi.useFakeTimers();
    });

    it('routes Project field to projectFilter', () => {
      el.dispatchEvent(
        new CustomEvent('searching-requests-started', {
          detail: { field: 'Project', value: 'MyProject' }
        })
      );
      vi.advanceTimersByTime(500);
      expect(el.projectFilter).toBe('MyProject');
    });

    it('routes EnvironmentName field to envFilter', () => {
      el.dispatchEvent(
        new CustomEvent('searching-requests-started', {
          detail: { field: 'EnvironmentName', value: 'staging' }
        })
      );
      vi.advanceTimersByTime(500);
      expect(el.envFilter).toBe('staging');
    });

    it('routes BuildNumber field to buildFilter', () => {
      el.dispatchEvent(
        new CustomEvent('searching-requests-started', {
          detail: { field: 'BuildNumber', value: '1.2.3' }
        })
      );
      vi.advanceTimersByTime(500);
      expect(el.buildFilter).toBe('1.2.3');
    });

    it('still routes Username field correctly', () => {
      el.dispatchEvent(
        new CustomEvent('searching-requests-started', {
          detail: { field: 'Username', value: 'testuser' }
        })
      );
      vi.advanceTimersByTime(500);
      expect(el.userFilter).toBe('testuser');
    });
  });

  // -------------------------------------------------------
  // DataProvider — filter construction
  // -------------------------------------------------------
  describe('dataProvider filter construction', () => {
    function getDataProvider(): (...args: any[]) => void {
      const grid = el.shadowRoot?.querySelector('#grid') as any;
      return grid?.dataProvider;
    }

    function callDataProvider(
      overrides: { filters?: any[]; sortOrders?: any[] } = {}
    ) {
      const dp = getDataProvider();
      const params = {
        page: 0,
        pageSize: 50,
        filters: overrides.filters ?? [],
        sortOrders: overrides.sortOrders ?? [{ path: 'Id', direction: 'desc' }]
      };
      const callback = vi.fn();
      dp(params, callback);
      return { params, callback };
    }

    it('sends selected statuses together and removes the filter when cleared', () => {
      const root = document.createElement('div');
      document.body.appendChild(root);
      render(el.statusHeaderRenderer(), root);
      const boxes = root.querySelectorAll<HTMLInputElement>('input[type=checkbox]');
      boxes[0].click();
      boxes[1].click();
      expect(el.grid?.clearCache).toHaveBeenCalledTimes(2);
      callDataProvider();
      expect(mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.Filters).toEqual([
        { Path: 'StatusIn', FilterValue: 'Pending,Running' }
      ]);

      boxes[0].click();
      boxes[1].click();
      callDataProvider();
      expect(mockRequestStatusesPut.mock.calls[1][0].pagedDataOperators.Filters).toEqual([]);
    });

    it('sends Project filter when projectFilter is set', () => {
      el.projectFilter = 'Alpha';
      callDataProvider();

      const args = mockRequestStatusesPut.mock.calls[0][0];
      expect(args.pagedDataOperators.Filters).toContainEqual(
        expect.objectContaining({ Path: 'Project', FilterValue: 'Alpha' })
      );
    });

    it('sends EnvironmentName filter when envFilter is set', () => {
      el.envFilter = 'staging';
      callDataProvider();

      const args = mockRequestStatusesPut.mock.calls[0][0];
      expect(args.pagedDataOperators.Filters).toContainEqual(
        expect.objectContaining({
          Path: 'EnvironmentName',
          FilterValue: 'staging'
        })
      );
    });

    it('sends BuildNumber filter when buildFilter is set', () => {
      el.buildFilter = '2.0.1';
      callDataProvider();

      const args = mockRequestStatusesPut.mock.calls[0][0];
      expect(args.pagedDataOperators.Filters).toContainEqual(
        expect.objectContaining({
          Path: 'BuildNumber',
          FilterValue: '2.0.1'
        })
      );
    });

    it('sends all three filters independently when all are set', () => {
      el.projectFilter = 'Alpha';
      el.envFilter = 'production';
      el.buildFilter = '5.0';
      callDataProvider();

      const filters =
        mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.Filters;

      expect(filters).toContainEqual(
        expect.objectContaining({ Path: 'Project', FilterValue: 'Alpha' })
      );
      expect(filters).toContainEqual(
        expect.objectContaining({
          Path: 'EnvironmentName',
          FilterValue: 'production'
        })
      );
      expect(filters).toContainEqual(
        expect.objectContaining({
          Path: 'BuildNumber',
          FilterValue: '5.0'
        })
      );
    });

    it('does not send filters for empty values', () => {
      el.projectFilter = '';
      el.envFilter = 'staging';
      el.buildFilter = '';
      callDataProvider();

      const filters =
        mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.Filters;

      expect(filters).toContainEqual(
        expect.objectContaining({
          Path: 'EnvironmentName',
          FilterValue: 'staging'
        })
      );
      expect(filters).not.toContainEqual(
        expect.objectContaining({ Path: 'Project' })
      );
      expect(filters).not.toContainEqual(
        expect.objectContaining({ Path: 'BuildNumber' })
      );
    });

    it('keeps the same provider across host re-renders', async () => {
      const before = getDataProvider();

      el.requestUpdate();
      await el.updateComplete;

      expect(getDataProvider()).toBe(before);
    });
  });

  // -------------------------------------------------------
  // DataProvider — multi-sort support
  // -------------------------------------------------------
  describe('dataProvider multi-sort', () => {
    function getDataProvider(): (...args: any[]) => void {
      const grid = el.shadowRoot?.querySelector('#grid') as any;
      return grid?.dataProvider;
    }

    it('allows multiple sort orders (no longer bails)', () => {
      const dp = getDataProvider();
      dp(
        {
          page: 0,
          pageSize: 50,
          filters: [],
          sortOrders: [
            { path: 'Project', direction: 'asc' },
            { path: 'EnvironmentName', direction: 'desc' }
          ]
        },
        vi.fn()
      );

      expect(mockRequestStatusesPut).toHaveBeenCalled();
      const sortOrders =
        mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.SortOrders;
      expect(sortOrders).toHaveLength(2);
    });

    it('allows zero sort orders', () => {
      const dp = getDataProvider();
      dp({ page: 0, pageSize: 50, filters: [], sortOrders: [] }, vi.fn());

      expect(mockRequestStatusesPut).toHaveBeenCalled();
    });

    it('passes sort path and direction to API', () => {
      const dp = getDataProvider();
      dp(
        {
          page: 0,
          pageSize: 50,
          filters: [],
          sortOrders: [{ path: 'BuildNumber', direction: 'asc' }]
        },
        vi.fn()
      );

      const sortOrders =
        mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.SortOrders;
      expect(sortOrders).toContainEqual(
        expect.objectContaining({ Path: 'BuildNumber', Direction: 'asc' })
      );
    });
  });

  describe('dataProvider errors', () => {
    function callDataProviderWithError(error: unknown) {
      mockSubscribe.mockImplementationOnce((handlers: any) => {
        handlers.error?.(error);
      });

      const grid = el.shadowRoot?.querySelector('#grid') as any;
      const callback = vi.fn();
      grid.dataProvider(
        {
          page: 0,
          pageSize: 50,
          filters: [],
          sortOrders: []
        },
        callback
      );
      return callback;
    }

    it.each([0, 401, 400])(
      'keeps automatic refresh enabled after request status %s',
      status => {
        const hub = (el as any).hubConnection;
        hub.stop.mockClear();

        callDataProviderWithError({ status, message: `ajax error ${status}` });

        expect(el.autoRefresh).toBe(true);
        expect(hub.stop).not.toHaveBeenCalled();
      }
    );
  });

  // -------------------------------------------------------
  // Details header renderer
  // -------------------------------------------------------
  describe('detailsHeaderRenderer', () => {
    let root: HTMLElement;

    beforeEach(() => {
      // These are Lit renderer directives now: they return a template rather
      // than writing into a root, so the test does the rendering.
      root = document.createElement('div');
      render(el.detailsHeaderRenderer(), root);
    });

    it('renders three filter text inputs', () => {
      const inputs = root.querySelectorAll('vaadin-text-field');
      expect(inputs.length).toBe(3);
    });

    it('uses correct placeholder labels', () => {
      const inputs = root.querySelectorAll('vaadin-text-field');
      expect(inputs[0].getAttribute('placeholder')).toBe('Project');
      expect(inputs[1].getAttribute('placeholder')).toBe('Environment');
      expect(inputs[2].getAttribute('placeholder')).toBe('Build#');
    });

    it('renders three sort toggles', () => {
      const sorters = root.querySelectorAll('vaadin-grid-sorter');
      expect(sorters.length).toBe(3);
    });

    it('maps sort paths to correct model fields', () => {
      const sorters = root.querySelectorAll('vaadin-grid-sorter');
      expect(sorters[0].getAttribute('path')).toBe('Project');
      expect(sorters[1].getAttribute('path')).toBe('EnvironmentName');
      expect(sorters[2].getAttribute('path')).toBe('BuildNumber');
    });

    it('lays out all filters in a single row with a dash separator', () => {
      const container = root.querySelector('div');
      expect(container).not.toBeNull();
      expect(container!.style.display).toBe('flex');

      const inputs = container!.querySelectorAll('vaadin-text-field');
      expect(inputs.length).toBe(3);
      expect(inputs[0].getAttribute('placeholder')).toBe('Project');
      expect(inputs[1].getAttribute('placeholder')).toBe('Environment');
      expect(inputs[2].getAttribute('placeholder')).toBe('Build#');

      expect(container!.querySelector('span')?.textContent).toBe('-');
    });
  });

  // -------------------------------------------------------
  // Details cell renderer (combined display preserved)
  // -------------------------------------------------------
  describe('details cell renderer', () => {
    it('renders project, environment, and build in a single cell', () => {
      const root = document.createElement('div');
      const item = {
        Project: 'TestProject',
        EnvironmentName: 'production',
        BuildNumber: '3.1.4'
      };

      render((el as any).detailsRenderer(item), root);

      const text = root.textContent ?? '';
      expect(text).toContain('TestProject');
      expect(text).toContain('production');
      expect(text).toContain('3.1.4');
    });
  });

  // -------------------------------------------------------
  // Id, Status column layout and monitor toolbar
  // -------------------------------------------------------
  describe('Id, Status column layout and monitor toolbar', () => {
    it('renders compact Id header without connection status indicator', () => {
      const root = document.createElement('div');
      render(el.idHeaderRenderer(), root);

      expect(root.querySelector('connection-status-indicator')).toBeNull();
      const sorter = root.querySelector('vaadin-grid-sorter');
      expect(sorter?.getAttribute('path')).toBe('Id');
      const input = root.querySelector('vaadin-text-field') as HTMLElement;
      expect(input?.getAttribute('placeholder')).toBe('Id');
      expect(input?.style.width).toBe('75px');
    });

    it('renders Status filter in statusHeaderRenderer without connection status indicator', () => {
      const root = document.createElement('div');
      render(el.statusHeaderRenderer(), root);

      expect(root.querySelector('connection-status-indicator')).toBeNull();
      expect(root.querySelector('button')?.getAttribute('popovertarget')).toBe(
        'status-options'
      );
      const boxes = root.querySelectorAll<HTMLInputElement>(
        '#status-options input[type=checkbox]'
      );
      expect(Array.from(boxes, box => box.value)).toEqual([
        'Pending',
        'Running',
        'Paused',
        'Cancelled',
        'Completed',
        'Failed'
      ]);
    });

    it('renders connection-status-indicator strip above the grid', async () => {
      el.autoRefresh = true;
      await el.updateComplete;

      const indicator = el.shadowRoot?.querySelector(
        'connection-status-indicator'
      ) as any;
      expect(indicator).not.toBeNull();
      expect(indicator?.autoRefresh).toBe(true);

      el.autoRefresh = false;
      await el.updateComplete;

      expect(indicator?.autoRefresh).toBe(false);
    });

    it('pairs status text and request-controls inside statusRenderer and removes separate controls column', () => {
      const root = document.createElement('div');
      const item = {
        Id: 2085274,
        Status: 'Completed',
        UserEditable: true
      };

      render((el as any).statusRenderer(item), root);

      const statusCell = root.querySelector('.status-cell');
      expect(statusCell).not.toBeNull();
      expect(statusCell?.querySelector('.status-text')?.textContent).toBe(
        'Completed'
      );
      const controls = statusCell?.querySelector('request-controls') as any;
      expect(controls).not.toBeNull();
      expect(controls.requestId).toBe(2085274);
      expect(controls.canRestart).toBe(true);

      const columns = el.shadowRoot?.querySelectorAll(
        '#grid > vaadin-grid-column'
      );
      expect(columns?.length).toBe(6);
    });

    it('enforces a minimum width on .status-cell and recalculates column widths after loading so all 4 control buttons fit', async () => {
      const cssText = PageMonitorRequests.styles
        .map((s: any) => s.cssText ?? '')
        .join('');
      expect(cssText).toContain('min-width: 245px');

      const grid = el.shadowRoot?.querySelector('#grid') as any;
      grid.recalculateColumnWidths = vi.fn();

      (el as any).monitorRequestsLoaded();
      await new Promise(resolve => requestAnimationFrame(resolve));

      expect(grid.recalculateColumnWidths).toHaveBeenCalled();
    });
  });

  describe('started time filter and searching state', () => {
    let el: PageMonitorRequests;

    beforeEach(async () => {
      vi.useFakeTimers();
      vi.setSystemTime(new Date('2026-12-08T14:30:00.000Z'));

      el = document.createElement(
        'page-monitor-requests'
      ) as PageMonitorRequests;
      document.body.appendChild(el);
      await el.updateComplete;
      const grid = el.shadowRoot?.querySelector('#grid') as any;
      if (grid) {
        grid.recalculateColumnWidths = vi.fn();
      }
      mockRequestStatusesPut.mockClear();
      mockSubscribe.mockClear();
    });

    afterEach(() => {
      vi.useRealTimers();
      if (el && el.parentNode) {
        el.parentNode.removeChild(el);
      }
    });

    it('renders timingsHeaderRenderer with all six started-time presets', () => {
      const root = document.createElement('div');
      render(el.timingsHeaderRenderer(), root);

      const combo = root.querySelector('vaadin-combo-box') as any;
      expect(combo).not.toBeNull();
      expect(combo.getAttribute('placeholder')).toBe('Timings');
      expect(combo.items.map((item: { value: string }) => item.value)).toEqual([
        'last15Minutes',
        'last30Minutes',
        'lastHour',
        'last2Hours',
        'today',
        'yesterday'
      ]);
    });

    it.each([
      {
        preset: 'last15Minutes',
        expectedFrom: new Date('2026-12-08T14:15:00.000Z').toISOString(),
        expectedBefore: undefined
      },
      {
        preset: 'last30Minutes',
        expectedFrom: new Date('2026-12-08T14:00:00.000Z').toISOString(),
        expectedBefore: undefined
      },
      {
        preset: 'lastHour',
        expectedFrom: new Date('2026-12-08T13:30:00.000Z').toISOString(),
        expectedBefore: undefined
      },
      {
        preset: 'last2Hours',
        expectedFrom: new Date('2026-12-08T12:30:00.000Z').toISOString(),
        expectedBefore: undefined
      },
      {
        preset: 'today',
        expectedFrom: new Date(2026, 11, 8).toISOString(),
        expectedBefore: undefined
      },
      {
        preset: 'yesterday',
        expectedFrom: new Date(2026, 11, 7).toISOString(),
        expectedBefore: new Date(2026, 11, 8).toISOString()
      }
    ])(
      'computes and sends StartedTime filters for preset "$preset"',
      ({ preset, expectedFrom, expectedBefore }) => {
        const grid = el.shadowRoot?.querySelector('#grid') as any;
        grid.clearCache = vi.fn();

        (el as any).startedTimeFilterChanged(
          new CustomEvent('value-changed', { detail: { value: preset } })
        );
        expect(grid.clearCache).toHaveBeenCalledTimes(1);

        const params = {
          page: 0,
          pageSize: 50,
          filters: [] as Array<{ path: string; value: string }>,
          sortOrders: []
        };
        (el as any).monitorDataProvider(params, vi.fn());

        const sentFilters =
          mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.Filters;
        expect(sentFilters).toContainEqual({
          Path: 'StartedTimeFrom',
          FilterValue: expectedFrom
        });
        if (expectedBefore) {
          expect(sentFilters).toContainEqual({
            Path: 'StartedTimeBefore',
            FilterValue: expectedBefore
          });
        } else {
          expect(
            sentFilters.find((f: { Path: string }) => f.Path === 'StartedTimeBefore')
          ).toBeUndefined();
        }
      }
    );

    it('clears started time filters when preset is cleared and preserves range across pages', () => {
      const grid = el.shadowRoot?.querySelector('#grid') as any;
      grid.clearCache = vi.fn();

      // Set preset and fetch page 0, then advance clock and fetch page 1 — range should stay frozen
      (el as any).startedTimeFilterChanged(
        new CustomEvent('value-changed', { detail: { value: 'last15Minutes' } })
      );
      const page0Params = {
        page: 0,
        pageSize: 50,
        filters: [] as Array<{ path: string; value: string }>,
        sortOrders: []
      };
      (el as any).monitorDataProvider(page0Params, vi.fn());
      const firstFrom = mockRequestStatusesPut.mock.calls[0][0].pagedDataOperators.Filters.find(
        (f: { Path: string }) => f.Path === 'StartedTimeFrom'
      ).FilterValue;

      vi.advanceTimersByTime(5 * 60 * 1000);
      const page1Params = {
        page: 1,
        pageSize: 50,
        filters: [] as Array<{ path: string; value: string }>,
        sortOrders: []
      };
      (el as any).monitorDataProvider(page1Params, vi.fn());
      const secondFrom = mockRequestStatusesPut.mock.calls[1][0].pagedDataOperators.Filters.find(
        (f: { Path: string }) => f.Path === 'StartedTimeFrom'
      ).FilterValue;
      expect(secondFrom).toBe(firstFrom);

      // Clearing the combo-box removes StartedTime filters
      (el as any).startedTimeFilterChanged(
        new CustomEvent('value-changed', { detail: { value: '' } })
      );
      const clearedParams = {
        page: 0,
        pageSize: 50,
        filters: [] as Array<{ path: string; value: string }>,
        sortOrders: []
      };
      (el as any).monitorDataProvider(clearedParams, vi.fn());
      const clearedFilters =
        mockRequestStatusesPut.mock.calls[2][0].pagedDataOperators.Filters;
      expect(clearedFilters).toEqual([]);
    });

    it('tracks isSearching across concurrent foreground searches and resets on complete or error', () => {
      const grid = el.shadowRoot?.querySelector('#grid') as any;
      grid.clearCache = vi.fn();

      const observers: Array<{
        next?: (v: any) => void;
        error?: (e: any) => void;
        complete?: () => void;
      }> = [];
      mockSubscribe.mockImplementation((observer: any) => {
        observers.push(observer);
        return { unsubscribe: vi.fn() };
      });

      // Trigger first foreground search
      (el as any).startedTimeFilterChanged(
        new CustomEvent('value-changed', { detail: { value: 'lastHour' } })
      );
      (el as any).monitorDataProvider(
        { page: 0, pageSize: 50, filters: [], sortOrders: [] },
        vi.fn()
      );
      expect(el.isSearching).toBe(true);

      // Trigger a second concurrent foreground search before first finishes
      (el as any).startedTimeFilterChanged(
        new CustomEvent('value-changed', { detail: { value: 'last2Hours' } })
      );
      (el as any).monitorDataProvider(
        { page: 0, pageSize: 50, filters: [], sortOrders: [] },
        vi.fn()
      );
      expect(el.isSearching).toBe(true);

      // First request errors — isSearching must remain true while second is still in-flight
      observers[0].error?.({ response: 'boom' });
      expect(el.isSearching).toBe(true);

      // Second request completes — isSearching must reset to false
      observers[1].complete?.();
      expect(el.isSearching).toBe(false);
    });
  });
});
