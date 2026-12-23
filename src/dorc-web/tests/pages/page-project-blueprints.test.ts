import { of } from 'rxjs';
import { vi } from 'vitest';
import { expect, fixture, html, settle } from '../_helpers';
import type {
  EnvironmentBlueprintSchemaContextApiModel,
  EnvironmentTemplateApiModel
} from '../../src/apis/dorc-api';
import type { PageProjectBlueprints } from '../../src/pages/page-project-blueprints';

const mocks = vi.hoisted(() => ({
  getProjectMappings: vi.fn(),
  getEnvironments: vi.fn(),
  getTemplates: vi.fn(),
  getSchemaContext: vi.fn(),
  navigate: vi.fn()
}));

vi.mock('../../src/router/router', async importOriginal => ({
  ...(await importOriginal<Record<string, unknown>>()),
  navigate: mocks.navigate
}));
vi.mock('../../src/apis/dorc-api', async importOriginal => ({
  ...(await importOriginal<Record<string, unknown>>()),
  RefDataProjectEnvironmentMappingsApi: class {
    refDataProjectEnvironmentMappingsGet = mocks.getProjectMappings;
  },
  RefDataEnvironmentsApi: class {
    refDataEnvironmentsGet = mocks.getEnvironments;
  },
  EphemeralEnvironmentsApi: class {
    ephemeralEnvironmentsTemplatesGet = mocks.getTemplates;
    ephemeralEnvironmentsTemplatesSchemaContextGet = mocks.getSchemaContext;
  }
}));

await import('../../src/pages/page-project-blueprints');

const initialTemplates: EnvironmentTemplateApiModel[] = [
  {
    Id: 1,
    ProjectId: 10,
    ProjectName: 'Traveler',
    Name: 'Initial Blueprint',
    DefaultTier: 'ephemeral',
    DefaultTtlMinutes: 240,
    MaxTtlMinutes: 1440,
    ProvisionComponentIds: [1],
    ValidationComponentIds: [],
    TeardownComponentIds: [2],
    TierParameterOverridesJson: JSON.stringify({
      global_region: 'westeurope',
      ephemeral: { create_service: 'false' }
    })
  }
];

const refreshedTemplates: EnvironmentTemplateApiModel[] = [
  ...initialTemplates,
  {
    Id: 2,
    ProjectId: 10,
    ProjectName: 'Traveler',
    Name: 'Newly Saved Blueprint',
    DefaultTier: 'qa',
    DefaultTtlMinutes: 120,
    MaxTtlMinutes: 480,
    ProvisionComponentIds: [1],
    ValidationComponentIds: []
  }
];

const sampleSchema: EnvironmentBlueprintSchemaContextApiModel = {
  ProjectId: 10,
  ProjectName: 'Traveler',
  Components: [
    { ComponentId: 1, ComponentName: 'Aiven-Postgres' },
    { ComponentId: 2, ComponentName: 'OnPrem-SqlDb-Teardown' }
  ],
  TemplateHealth: [{ TemplateId: 1, IsHealthy: true, Warnings: [] }]
};

describe('PageProjectBlueprints', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    window.history.replaceState({}, '', '/project-envs/Traveler/blueprints');
    mocks.getProjectMappings.mockReturnValue(
      of({
        Project: { ProjectId: 10, ProjectName: 'Traveler' },
        Items: []
      })
    );
    mocks.getEnvironments.mockReturnValue(of([]));
    mocks.getTemplates.mockReturnValue(of(initialTemplates));
    mocks.getSchemaContext.mockReturnValue(of(sampleSchema));
  });

  it('refreshes blueprints list immediately when editor dialog emits blueprint-saved', async () => {
    const pageEl = await fixture<PageProjectBlueprints>(html`
      <page-project-blueprints></page-project-blueprints>
    `);
    await settle(50);

    expect(mocks.getTemplates.mock.calls.length).to.equal(1);
    expect(mocks.getSchemaContext.mock.calls.length).to.equal(1);
    expect(pageEl.shadowRoot!.textContent).to.contain('Initial Blueprint');
    expect(pageEl.shadowRoot!.textContent).to.contain('2 Tier');
    expect(pageEl.shadowRoot!.textContent).to.contain(
      'Explicit Teardown Components'
    );
    expect(pageEl.shadowRoot!.textContent).to.contain('OnPrem-SqlDb-Teardown');

    // Simulate editor dialog saving a new blueprint and emitting 'blueprint-saved'
    mocks.getTemplates.mockReturnValueOnce(of(refreshedTemplates));
    const editorDialog = pageEl.shadowRoot!.querySelector(
      '#blueprint-editor-dialog'
    )!;
    expect(editorDialog).not.to.equal(null);

    editorDialog.dispatchEvent(
      new CustomEvent('blueprint-saved', {
        detail: { template: refreshedTemplates[1] },
        bubbles: true,
        composed: true
      })
    );
    await settle(50);

    expect(mocks.getTemplates.mock.calls.length).to.equal(2);
    expect(mocks.getSchemaContext.mock.calls.length).to.equal(2);
    expect(pageEl.shadowRoot!.textContent).to.contain('Newly Saved Blueprint');
  });
});
