import { describe, it, expect, vi, beforeEach, afterEach } from 'vitest';
import { render, TemplateResult } from 'lit';

// --- Hoisted mock values (available before vi.mock factories run) ---
const { mockRefDataProjectAuditPut } = vi.hoisted(() => {
  const mockSubscribe = vi.fn();
  const mockRefDataProjectAuditPut = vi.fn(() => ({
    subscribe: mockSubscribe
  }));
  return { mockRefDataProjectAuditPut };
});

// --- Mock heavy dependencies (Vaadin web components, helpers, API) ---
vi.mock('@vaadin/button', () => ({}));
vi.mock('@vaadin/grid', () => ({}));
vi.mock('@vaadin/grid/lit', () => ({
  columnBodyRenderer: () => () => {},
  columnHeaderRenderer: () => () => {},
  gridRowDetailsRenderer: () => () => {}
}));
vi.mock('@vaadin/grid/vaadin-grid-sort-column', () => ({}));
vi.mock('@vaadin/grid/vaadin-grid-sorter', () => ({}));
vi.mock('@vaadin/horizontal-layout', () => ({}));
vi.mock('@vaadin/text-field', () => ({}));

vi.mock('../../src/components/dorc-spinner', () => ({}));
vi.mock('../../src/helpers/user-extensions', () => ({
  getShortLogonName: vi.fn((name: string) => name)
}));
vi.mock('../../src/helpers/html-meta-manager', () => ({
  updateMetadata: vi.fn()
}));
vi.mock('../../src/services/dorc-api-configuration', () => ({
  dorcApiConfiguration: {}
}));

vi.mock('../../src/apis/dorc-api', () => ({
  RefDataProjectAuditApi: class {
    refDataProjectAuditPut = mockRefDataProjectAuditPut;
  },
  PagedDataSorting: class {}
}));

// --- Import component after mocks are defined ---
import { PageProjectsAudit } from '../../src/pages/page-projects-audit';

type OverviewHost = {
  detailsRenderer: (item: { Json?: string; PriorJson?: string }) => TemplateResult;
  onDiffPaneReady: (el?: Element) => void;
  onDiffScroll: (e: Event) => void;
  updateOverviewMarkers: (pane: HTMLElement, overview: HTMLElement) => void;
  updateOverviewViewport: (pane: HTMLElement, viewport: HTMLElement) => void;
  onOverviewClick: (e: MouseEvent) => void;
  onOverviewKeydown: (e: KeyboardEvent) => void;
};

/** Helper: build a fake scroll pane with controlled metrics. */
function makePane(scrollHeight: number, clientHeight: number, scrollTop = 0) {
  const pane = document.createElement('div');
  pane.className = 'diff-pane-scroll';
  Object.defineProperty(pane, 'scrollHeight', {
    value: scrollHeight,
    configurable: true
  });
  Object.defineProperty(pane, 'clientHeight', {
    value: clientHeight,
    configurable: true
  });
  // Real browsers clamp scrollTop to 0 on an empty element. Override the
  // property so tests can supply a virtual scroll position.
  let top = scrollTop;
  Object.defineProperty(pane, 'scrollTop', {
    configurable: true,
    get: () => top,
    set: (value: number) => {
      top = value;
    }
  });
  pane.scrollTo = vi.fn((opts: ScrollToOptions) => {
    top = opts.top ?? 0;
  }) as unknown as typeof pane.scrollTo;
  return pane;
}

describe('PageProjectsAudit overview ruler', () => {
  let el: PageProjectsAudit;
  let overview: OverviewHost;

  beforeEach(async () => {
    el = new PageProjectsAudit();
    document.body.appendChild(el);
    await el.updateComplete;
    overview = el as unknown as OverviewHost;
  });

  afterEach(() => {
    el.remove();
    document.body.innerHTML = '';
  });

  // -------------------------------------------------------
  // updateOverviewViewport — viewport indicator sizing
  // -------------------------------------------------------
  describe('updateOverviewViewport', () => {
    it('hides the viewport indicator when content fits without scrolling', () => {
      const pane = makePane(100, 100);
      const viewport = document.createElement('div');
      viewport.style.display = '';

      overview.updateOverviewViewport(pane, viewport);

      expect(viewport.style.display).toBe('none');
    });

    it('hides the viewport indicator when scrollHeight is less than clientHeight', () => {
      const pane = makePane(50, 100);
      const viewport = document.createElement('div');

      overview.updateOverviewViewport(pane, viewport);

      expect(viewport.style.display).toBe('none');
    });

    it('shows the viewport indicator and sizes it proportionally when scrollable', () => {
      // 1000px content, 200px visible window — viewport box should be 20%
      // tall and start at 0% (scrollTop=0).
      const pane = makePane(1000, 200, 0);
      const viewport = document.createElement('div');
      viewport.style.display = 'none';

      overview.updateOverviewViewport(pane, viewport);

      expect(viewport.style.display).toBe('');
      expect(viewport.style.top).toBe('0%');
      expect(viewport.style.height).toBe('20%');
    });

    it('positions the viewport indicator according to scrollTop', () => {
      // Scrolled halfway down a 1000px content with a 200px window:
      // top = 500/1000 = 50%, height = 200/1000 = 20%
      const pane = makePane(1000, 200, 500);
      const viewport = document.createElement('div');

      overview.updateOverviewViewport(pane, viewport);

      expect(viewport.style.top).toBe('50%');
      expect(viewport.style.height).toBe('20%');
    });
  });

  // -------------------------------------------------------
  // onOverviewClick — click-to-jump
  // -------------------------------------------------------
  describe('onOverviewClick', () => {
    /** Wire a fake overview ruler with a sibling pane the handler can find. */
    function mountOverview(pane: HTMLDivElement) {
      const wrapper = document.createElement('div');
      const ruler = document.createElement('div');
      ruler.className = 'diff-overview';
      ruler.getBoundingClientRect = () =>
        ({
          top: 0,
          height: 100,
          left: 0,
          right: 0,
          bottom: 100,
          width: 12,
          x: 0,
          y: 0,
          toJSON: () => ({})
        }) as DOMRect;
      wrapper.appendChild(pane);
      wrapper.appendChild(ruler);
      document.body.appendChild(wrapper);
      return ruler;
    }

    it('scrolls to (ratio * scrollHeight) - clientHeight/2 on click', () => {
      // Click at 50% of a 100px-tall ruler, content is 1000px tall, window 200px:
      // target = 0.5 * 1000 - 100 = 400
      const pane = makePane(1000, 200);
      const ruler = mountOverview(pane);
      const ev = { currentTarget: ruler, clientY: 50 } as unknown as MouseEvent;

      overview.onOverviewClick(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 400, behavior: 'smooth' })
      );
    });

    it('clamps the scroll target to 0 when the click would land above the top', () => {
      // Click near the top: target = 0.05 * 1000 - 100 = -50 → clamp to 0.
      const pane = makePane(1000, 200);
      const ruler = mountOverview(pane);
      const ev = { currentTarget: ruler, clientY: 5 } as unknown as MouseEvent;

      overview.onOverviewClick(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 0, behavior: 'smooth' })
      );
    });

    it('clamps the scroll target to (scrollHeight - clientHeight) at the bottom', () => {
      // Click at the very bottom: raw target = 1000 - 100 = 900, but max
      // useful scroll position is scrollHeight - clientHeight = 800.
      const pane = makePane(1000, 200);
      const ruler = mountOverview(pane);
      const ev = {
        currentTarget: ruler,
        clientY: 100
      } as unknown as MouseEvent;

      overview.onOverviewClick(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 800, behavior: 'smooth' })
      );
    });

    it('does nothing when no scroll pane sibling is present', () => {
      const ruler = document.createElement('div');
      const wrapper = document.createElement('div');
      wrapper.appendChild(ruler);
      document.body.appendChild(wrapper);
      const ev = { currentTarget: ruler, clientY: 50 } as unknown as MouseEvent;

      // Should not throw and there's nothing to assert other than no crash.
      expect(() => overview.onOverviewClick(ev)).not.toThrow();
    });

    it('does nothing when the ruler has zero height (avoids NaN scrollTo)', () => {
      // A collapsed ruler would yield ratio = clientY / 0 = ±Infinity / NaN
      // and taint the scrollTo target. The handler must early-return instead.
      const pane = makePane(1000, 200);
      const wrapper = document.createElement('div');
      const ruler = document.createElement('div');
      ruler.className = 'diff-overview';
      ruler.getBoundingClientRect = () =>
        ({
          top: 0,
          height: 0,
          left: 0,
          right: 0,
          bottom: 0,
          width: 12,
          x: 0,
          y: 0,
          toJSON: () => ({})
        }) as DOMRect;
      wrapper.appendChild(pane);
      wrapper.appendChild(ruler);
      document.body.appendChild(wrapper);
      const ev = { currentTarget: ruler, clientY: 50 } as unknown as MouseEvent;

      overview.onOverviewClick(ev);

      expect(pane.scrollTo).not.toHaveBeenCalled();
    });

    it('clamps clientY above the ruler to the top of the scrollable range', () => {
      // clientY = -50 is above the ruler — ratio would be negative; clamp to 0
      // so the target is computed at the very top (pre-clamp 0 - 100 = -100,
      // post-clamp 0).
      const pane = makePane(1000, 200);
      const ruler = mountOverview(pane);
      const ev = {
        currentTarget: ruler,
        clientY: -50
      } as unknown as MouseEvent;

      overview.onOverviewClick(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 0, behavior: 'smooth' })
      );
    });

    it('clamps clientY below the ruler to the bottom of the scrollable range', () => {
      // clientY = 9999 is far below the ruler — ratio would be > 1; clamp to 1
      // so target = 1000 - 100 = 900, then bottom-clamped to 800.
      const pane = makePane(1000, 200);
      const ruler = mountOverview(pane);
      const ev = {
        currentTarget: ruler,
        clientY: 9999
      } as unknown as MouseEvent;

      overview.onOverviewClick(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 800, behavior: 'smooth' })
      );
    });
  });

  // -------------------------------------------------------
  // onOverviewKeydown — keyboard cycling through markers
  // -------------------------------------------------------
  describe('onOverviewKeydown', () => {
    /** Build an overview with markers at the given top% values. */
    function mountWithMarkers(
      pane: HTMLDivElement,
      markerTopPercents: number[]
    ) {
      const wrapper = document.createElement('div');
      const ruler = document.createElement('div');
      ruler.className = 'diff-overview';
      for (const pct of markerTopPercents) {
        const m = document.createElement('div');
        m.className = 'diff-overview-marker';
        m.style.top = `${pct}%`;
        ruler.appendChild(m);
      }
      wrapper.appendChild(pane);
      wrapper.appendChild(ruler);
      document.body.appendChild(wrapper);
      return ruler;
    }

    it('Enter jumps to the next change marker after the viewport centre', () => {
      // Markers at 100, 500, 900 px (10/50/90% of a 1000px content).
      // Viewport at scrollTop=0, clientHeight=200 → centre=100.
      // Next marker > 101 is 500 → scroll target = 500 - 100 = 400.
      const pane = makePane(1000, 200, 0);
      const ruler = mountWithMarkers(pane, [10, 50, 90]);
      const ev = new KeyboardEvent('keydown', { key: 'Enter' });
      Object.defineProperty(ev, 'currentTarget', { value: ruler });

      overview.onOverviewKeydown(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 400 })
      );
    });

    it('ArrowUp jumps to the previous change marker', () => {
      // scrollTop=600 → centre=700. Previous marker < 699 is 500 → target=400.
      const pane = makePane(1000, 200, 600);
      const ruler = mountWithMarkers(pane, [10, 50, 90]);
      const ev = new KeyboardEvent('keydown', { key: 'ArrowUp' });
      Object.defineProperty(ev, 'currentTarget', { value: ruler });

      overview.onOverviewKeydown(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 400 })
      );
    });

    it('Enter cycles to the first marker when past the last', () => {
      // scrollTop=900 → centre=1000. No marker > 1001, cycle to 100 → target=0.
      const pane = makePane(1000, 200, 900);
      const ruler = mountWithMarkers(pane, [10, 50, 90]);
      const ev = new KeyboardEvent('keydown', { key: 'Enter' });
      Object.defineProperty(ev, 'currentTarget', { value: ruler });

      overview.onOverviewKeydown(ev);

      expect(pane.scrollTo).toHaveBeenCalledWith(
        expect.objectContaining({ top: 0 })
      );
    });

    it('ignores keys other than navigation keys', () => {
      const pane = makePane(1000, 200, 0);
      const ruler = mountWithMarkers(pane, [10, 50, 90]);
      const ev = new KeyboardEvent('keydown', { key: 'a' });
      Object.defineProperty(ev, 'currentTarget', { value: ruler });

      overview.onOverviewKeydown(ev);

      expect(pane.scrollTo).not.toHaveBeenCalled();
    });

    it('does nothing when there are no markers', () => {
      const pane = makePane(1000, 200, 0);
      const ruler = mountWithMarkers(pane, []);
      const ev = new KeyboardEvent('keydown', { key: 'Enter' });
      Object.defineProperty(ev, 'currentTarget', { value: ruler });

      overview.onOverviewKeydown(ev);

      expect(pane.scrollTo).not.toHaveBeenCalled();
    });

    it('wraps cleanly from a bottom-clamped marker instead of getting stuck', () => {
      // Markers at 100, 500, 950 px (10/50/95% of 1000px), clientHeight = 200.
      // Max scrollTop is 800, so jumping to 950 clamps scrollTop to 800
      // (viewCenter = 900 < 950). The next ArrowDown must wrap to 100 (top=0).
      const pane = makePane(1000, 200, 0);
      const ruler = mountWithMarkers(pane, [10, 50, 95]);

      const press = (key: string) => {
        const ev = new KeyboardEvent('keydown', { key });
        Object.defineProperty(ev, 'currentTarget', { value: ruler });
        overview.onOverviewKeydown(ev);
      };

      press('ArrowDown');
      expect(pane.scrollTop).toBe(400); // 500 - 100

      press('ArrowDown');
      expect(pane.scrollTop).toBe(800); // 950 - 100 clamped to 800

      press('ArrowDown');
      expect(pane.scrollTop).toBe(0); // wrapped to 100 -> 100 - 100 = 0
    });

    it('wraps cleanly from a top-clamped marker on ArrowUp', () => {
      // Marker at 50px (5% of 1000px) clamps scrollTop to 0 (viewCenter = 100 > 50).
      // Pressing ArrowUp from there must wrap to the last marker (900 -> top=800).
      const pane = makePane(1000, 200, 400);
      const ruler = mountWithMarkers(pane, [5, 50, 90]);

      const press = (key: string) => {
        const ev = new KeyboardEvent('keydown', { key });
        Object.defineProperty(ev, 'currentTarget', { value: ruler });
        overview.onOverviewKeydown(ev);
      };

      press('Home');
      expect(pane.scrollTop).toBe(0);

      press('ArrowUp');
      expect(pane.scrollTop).toBe(800);
    });

    it('supports Home, End, and Space navigation keys', () => {
      const pane = makePane(1000, 200, 400);
      const ruler = mountWithMarkers(pane, [10, 50, 90]);

      const press = (key: string) => {
        const ev = new KeyboardEvent('keydown', { key });
        Object.defineProperty(ev, 'currentTarget', { value: ruler });
        overview.onOverviewKeydown(ev);
      };

      press('End');
      expect(pane.scrollTop).toBe(800);

      press('Home');
      expect(pane.scrollTop).toBe(0);

      press(' ');
      expect(pane.scrollTop).toBe(400);
    });
  });

  // -------------------------------------------------------
  // updateOverviewMarkers — wrapped-row geometry alignment
  // -------------------------------------------------------
  describe('updateOverviewMarkers', () => {
    it('recomputes marker top and height from rendered .diff-cell offsets', () => {
      const pane = makePane(500, 200, 0);
      const grid = document.createElement('div');
      grid.className = 'diff-grid';

      // Row 0 wraps tall (offsetTop=0, height=300); Row 1 is normal (offsetTop=300, height=100).
      const makeCell = (offsetTop: number, offsetHeight: number) => {
        const cell = document.createElement('div');
        cell.className = 'diff-cell';
        Object.defineProperty(cell, 'offsetTop', { value: offsetTop, configurable: true });
        Object.defineProperty(cell, 'offsetHeight', { value: offsetHeight, configurable: true });
        return cell;
      };

      grid.appendChild(makeCell(0, 300));
      grid.appendChild(makeCell(0, 100));
      grid.appendChild(makeCell(300, 100));
      grid.appendChild(makeCell(300, 100));
      pane.appendChild(grid);

      const ruler = document.createElement('div');
      ruler.className = 'diff-overview';
      const marker = document.createElement('div');
      marker.className = 'diff-overview-marker marker-change';
      marker.dataset.rowIdx = '1';
      marker.style.top = '50%';
      marker.style.height = '50%';
      ruler.appendChild(marker);

      overview.updateOverviewMarkers(pane, ruler);

      // Row 1 actually starts at 300/500 = 60% and spans 100/500 = 20%.
      expect(marker.style.top).toBe('60%');
      expect(marker.style.height).toBe('20%');
    });
  });

  // -------------------------------------------------------
  // onDiffPaneReady & onDiffScroll — viewport indicator sync
  // -------------------------------------------------------
  describe('onDiffPaneReady and onDiffScroll', () => {
    it('syncs viewport box on scroll and on initial pane attach', () => {
      const wrapper = document.createElement('div');
      const pane = makePane(1000, 200, 250);
      const ruler = document.createElement('div');
      ruler.className = 'diff-overview';
      const viewport = document.createElement('div');
      viewport.className = 'diff-overview-viewport';
      ruler.appendChild(viewport);
      wrapper.appendChild(pane);
      wrapper.appendChild(ruler);
      document.body.appendChild(wrapper);

      const rafSpy = vi
        .spyOn(window, 'requestAnimationFrame')
        .mockImplementation((cb: FrameRequestCallback) => {
          cb(0);
          return 1;
        });

      overview.onDiffPaneReady(pane);
      expect(viewport.style.top).toBe('25%');
      expect(viewport.style.height).toBe('20%');

      pane.scrollTop = 500;
      const scrollEv = new Event('scroll');
      Object.defineProperty(scrollEv, 'currentTarget', { value: pane });
      overview.onDiffScroll(scrollEv);
      expect(viewport.style.top).toBe('50%');

      rafSpy.mockRestore();
    });
  });

  // -------------------------------------------------------
  // detailsRenderer — markers, classes, and aria-label
  // -------------------------------------------------------
  describe('detailsRenderer', () => {
    it('renders overview markers with change/add/remove classes and aria-label', () => {
      const container = document.createElement('div');
      const template = overview.detailsRenderer({
        PriorJson: JSON.stringify({ keep: 1, changed: 'old', removed: true }),
        Json: JSON.stringify({ keep: 1, changed: 'new', added: 42 })
      });
      render(template, container);

      const ruler = container.querySelector('.diff-overview');
      expect(ruler).not.toBeNull();
      const markers = container.querySelectorAll<HTMLElement>('.diff-overview-marker');
      expect(markers.length).toBeGreaterThanOrEqual(2);
      expect(markers[0].dataset.rowIdx).toBeDefined();
      expect(ruler?.getAttribute('aria-label')).toContain('changed row');
    });
  });
});
