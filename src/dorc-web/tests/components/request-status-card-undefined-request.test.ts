import { of } from 'rxjs';
import { vi } from 'vitest';
import { expect, fixture, html } from '../_helpers';

const { projectsGetSpy, environmentsGetSpy } = vi.hoisted(() => ({
  projectsGetSpy: vi.fn((request: { projectName: string }) =>
    of({
      ArtefactsUrl: `https://dev.azure.com/org/${request.projectName}/_git/repo`,
      ArtefactsSubPaths: request.projectName
    })
  ),
  environmentsGetSpy: vi.fn<(request: { env?: string }) => unknown>(() =>
    of([])
  )
}));

vi.mock('../../src/apis/dorc-api', async importOriginal => {
  const actual = (await importOriginal()) as Record<string, unknown>;
  return {
    ...actual,
    RefDataProjectsApi: class {
      refDataProjectsProjectNameGet = projectsGetSpy;
    },
    RefDataEnvironmentsApi: class {
      refDataEnvironmentsGet = environmentsGetSpy;
    }
  };
});

await import('../../src/components/request-status-card');

type StatusCard = HTMLElement & {
  deployRequest: unknown;
  updateComplete: Promise<unknown>;
  selectedLog: string;
  dialogOpened: boolean;
  openEnvironmentDetails: () => void;
  copyUncLogPath?: () => void;
};

const controls = (el: StatusCard) =>
  el.shadowRoot!.querySelector('request-controls') as HTMLElement & {
    requestId: number;
    cancelable: boolean;
    canRestart: boolean;
    canPause: boolean;
    canResume: boolean;
  };

const viewLogButton = (el: StatusCard) =>
  el.shadowRoot!.querySelector('vaadin-button[aria-label="View Log"]');

describe('request-status-card with an undefined deployRequest', () => {
  beforeEach(() => {
    projectsGetSpy.mockClear();
    environmentsGetSpy.mockClear();
  });

  it('renders without throwing before the request has loaded', async () => {
    const el = await fixture<StatusCard>(
      html`<request-status-card></request-status-card>`
    );

    expect(el.shadowRoot!.querySelector('request-controls')).to.not.be.null;
    expect(controls(el).requestId).to.equal(0);
    expect(controls(el).cancelable).to.be.false;
    expect(controls(el).canPause).to.be.false;
    expect(controls(el).canResume).to.be.false;
    expect(viewLogButton(el)).to.be.null;
  });

  it('does not look up the build link without a project', async () => {
    await fixture<StatusCard>(
      html`<request-status-card></request-status-card>`
    );

    expect(projectsGetSpy.mock.calls).to.have.length(0);
  });

  it('renders the request once it arrives', async () => {
    const el = await fixture<StatusCard>(
      html`<request-status-card></request-status-card>`
    );

    el.deployRequest = {
      Id: 42,
      Project: 'Bermuda',
      Status: 'Running',
      UserEditable: true,
      Log: 'boom'
    };
    await el.updateComplete;

    expect(controls(el).requestId).to.equal(42);
    expect(controls(el).cancelable).to.be.true;
    expect(viewLogButton(el)).to.not.be.null;
    expect(projectsGetSpy.mock.calls).to.have.length(1);
    expect(projectsGetSpy.mock.calls[0][0]).to.deep.equal({
      projectName: 'Bermuda'
    });
  });

  it('does not refetch the build link while the project is unchanged', async () => {
    const el = await fixture<StatusCard>(
      html`<request-status-card></request-status-card>`
    );

    el.deployRequest = { Id: 42, Project: 'Bermuda', Status: 'Running' };
    await el.updateComplete;
    el.deployRequest = { Id: 42, Project: 'Bermuda', Status: 'Complete' };
    await el.updateComplete;

    expect(projectsGetSpy.mock.calls).to.have.length(1);
  });

  it('does not issue an unfiltered environment lookup when EnvironmentName is missing', async () => {
    const el = await fixture<StatusCard>(
      html`<request-status-card></request-status-card>`
    );

    el.openEnvironmentDetails();
    expect(environmentsGetSpy.mock.calls).to.have.length(0);

    el.deployRequest = { Id: 42, Project: 'Bermuda', Status: 'Running', EnvironmentName: null };
    await el.updateComplete;
    el.openEnvironmentDetails();
    expect(environmentsGetSpy.mock.calls).to.have.length(0);

    el.deployRequest = { Id: 42, Project: 'Bermuda', Status: 'Running', EnvironmentName: 'Env-1' };
    await el.updateComplete;
    el.openEnvironmentDetails();
    expect(environmentsGetSpy.mock.calls).to.have.length(1);
    expect(environmentsGetSpy.mock.calls[0][0]).to.deep.equal({ env: 'Env-1' });
  });

  it('hides View Log when Log is "0" and handles action methods safely when deployRequest is undefined', async () => {
    const el = await fixture<StatusCard>(
      html`<request-status-card></request-status-card>`
    );

    expect(controls(el).canRestart).to.be.false;

    // Exercise private/action handlers with undefined deployRequest
    (el as unknown as { viewLog: () => void }).viewLog();
    expect(el.selectedLog).to.equal('');
    expect(el.dialogOpened).to.be.true;

    const copyButton = el.shadowRoot!.querySelector(
      'vaadin-button[aria-label="Copy Path"]'
    ) as HTMLElement | null;
    expect(copyButton).to.not.be.null;
    copyButton!.click();

    el.deployRequest = {
      Id: 43,
      Project: 'Bermuda',
      Status: 'Pending',
      UserEditable: true,
      Log: '0'
    };
    await el.updateComplete;
    expect(viewLogButton(el)).to.be.null;
    expect(controls(el).canPause).to.be.true;
    expect(controls(el).canRestart).to.be.false;
    expect(controls(el).canResume).to.be.false;

    el.deployRequest = {
      Id: 43,
      Project: 'Bermuda',
      Status: 'Paused',
      UserEditable: true,
      Log: 'log-output'
    };
    await el.updateComplete;
    expect(controls(el).canResume).to.be.true;
    expect(controls(el).canPause).to.be.false;
    expect(controls(el).canRestart).to.be.false;
    (viewLogButton(el) as HTMLElement).click();
    expect(el.selectedLog).to.equal('log-output');
  });
});
