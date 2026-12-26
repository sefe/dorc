import { of } from 'rxjs';
import { vi } from 'vitest';
import { expect, fixture, html, settle } from '../_helpers';
import type {
  EnvironmentBlueprintSchemaContextApiModel,
  EnvironmentTemplateApiModel
} from '../../src/apis/dorc-api';
import type { EphemeralBlueprintEditorDialog } from '../../src/components/ephemeral-blueprint-editor-dialog';
import {
  countBlueprintOverrides,
  parseBlueprintOverridesJson,
  resolveComponentIsolation,
  serializeBlueprintOverridesJson
} from '../../src/components/ephemeral-tier-policy';

const mocks = vi.hoisted(() => ({
  getSchemaContext: vi.fn(),
  createTemplate: vi.fn(),
  updateTemplate: vi.fn()
}));

vi.mock('../../src/apis/dorc-api', async importOriginal => ({
  ...(await importOriginal<Record<string, unknown>>()),
  EphemeralEnvironmentsApi: class {
    ephemeralEnvironmentsTemplatesSchemaContextGet = mocks.getSchemaContext;
    ephemeralEnvironmentsTemplatesPost = mocks.createTemplate;
    ephemeralEnvironmentsTemplatesTemplateIdPut = mocks.updateTemplate;
  }
}));

await import('../../src/components/ephemeral-blueprint-editor-dialog');

const sampleSchemaContext: EnvironmentBlueprintSchemaContextApiModel = {
  ProjectId: 10,
  ProjectName: 'Traveler',
  Components: [
    {
      ComponentId: 1,
      ComponentName: 'Aiven-Postgres',
      IsCatalogTerraform: true,
      IsEnabled: true,
      TerraformTemplateName: 'aiven-postgresql',
      Parameters: [
        {
          Name: 'create_service',
          Type: 'bool',
          DefaultValue: 'true'
        }
      ]
    }
  ]
};

describe('EphemeralBlueprintEditorDialog & Tier Policy', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    mocks.getSchemaContext.mockReturnValue(of(sampleSchemaContext));
  });

  it('preserves root-level global scalar overrides alongside nested tier overrides through edit and save', async () => {
    const importedOverridesJson = JSON.stringify({
      global_region: 'westeurope',
      'Aiven-Postgres:backup_hour': 3,
      enable_telemetry: true,
      ephemeral: {
        create_service: 'false',
        'Aiven-Postgres:plan': 'startup-4'
      },
      qa: {
        create_service: 'true'
      }
    });

    const importedTemplate: EnvironmentTemplateApiModel = {
      Id: 42,
      ProjectId: 10,
      ProjectName: 'Traveler',
      Name: 'Imported Blueprint',
      Description: 'Imported with global scalar overrides',
      BaseEnvironmentId: 101,
      DefaultTier: 'ephemeral',
      DefaultTtlMinutes: 240,
      MaxTtlMinutes: 1440,
      ProvisionComponentIds: [1],
      ValidationComponentIds: [],
      TierParameterOverridesJson: importedOverridesJson
    };

    mocks.updateTemplate.mockImplementation(
      (req: { environmentTemplateApiModel: EnvironmentTemplateApiModel }) =>
        of(req.environmentTemplateApiModel)
    );

    const el = await fixture<EphemeralBlueprintEditorDialog>(html`
      <ephemeral-blueprint-editor-dialog></ephemeral-blueprint-editor-dialog>
    `);

    const savedEvents: CustomEvent[] = [];
    el.addEventListener('blueprint-saved', e =>
      savedEvents.push(e as CustomEvent)
    );

    el.openEdit({
      projectId: 10,
      projectName: 'Traveler',
      template: importedTemplate,
      nonProdEnvironments: [
        { EnvironmentId: 101, EnvironmentName: 'Traveler-Dev' }
      ]
    });
    await settle(50);

    // Add a new tier-scoped override while editing to ensure serialization merges both
    const internal = el as unknown as {
      customParamKey: string;
      customParamValue: string;
      addCustomTierOverride: () => void;
      saveBlueprint: () => void;
      buildPortablePreviewObject: () => Record<string, unknown>;
    };
    internal.customParamKey = 'kafka_partitions';
    internal.customParamValue = '2';
    internal.addCustomTierOverride();
    await el.updateComplete;

    // Portable preview includes both GlobalParameterOverrides and TierParameterOverrides
    const preview = internal.buildPortablePreviewObject();
    expect(preview.GlobalParameterOverrides).to.deep.equal({
      global_region: 'westeurope',
      'Aiven-Postgres:backup_hour': '3',
      enable_telemetry: 'true'
    });

    internal.saveBlueprint();
    await settle(50);

    expect(mocks.updateTemplate.mock.calls.length).to.equal(1);
    expect(savedEvents.length).to.equal(1);

    const sentPayload = mocks.updateTemplate.mock.calls[0][0]
      .environmentTemplateApiModel as EnvironmentTemplateApiModel;
    const savedParsed = JSON.parse(
      sentPayload.TierParameterOverridesJson || '{}'
    ) as Record<string, unknown>;

    expect(savedParsed).to.deep.equal({
      global_region: 'westeurope',
      'Aiven-Postgres:backup_hour': '3',
      enable_telemetry: 'true',
      ephemeral: {
        create_service: 'false',
        'Aiven-Postgres:plan': 'startup-4',
        'Aiven-Postgres:kafka_partitions': '2'
      },
      qa: {
        create_service: 'true'
      }
    });
  });

  it('round-trips global scalar and nested tier overrides in policy helpers and counts all overrides', () => {
    const raw = JSON.stringify({
      global_key: 'global_val',
      QA: { create_service: 'true', replicas: 2 }
    });

    const parsed = parseBlueprintOverridesJson(raw);
    expect(parsed.globalOverrides).to.deep.equal({ global_key: 'global_val' });
    expect(parsed.tierOverrides).to.deep.equal({
      qa: { create_service: 'true', replicas: '2' }
    });
    expect(countBlueprintOverrides(raw)).to.equal(3);

    const serialized = serializeBlueprintOverridesJson(
      parsed.globalOverrides,
      parsed.tierOverrides
    );
    expect(JSON.parse(serialized)).to.deep.equal({
      global_key: 'global_val',
      qa: { create_service: 'true', replicas: '2' }
    });
  });

  it('models service and Azure resource-group isolation accurately in resolveComponentIsolation', () => {
    const sharedBoth = resolveComponentIsolation({
      IsSharedService: false,
      ResolvedParameters: {
        create_service: 'false',
        create_resource_group: 'false'
      }
    });
    expect(sharedBoth.label).to.equal('Shared Host Service (Shared RG)');
    expect(sharedBoth.badgeClass).to.equal('badge-shared');

    const dedicatedSharedRg = resolveComponentIsolation({
      IsSharedService: false,
      ResolvedParameters: {
        create_service: 'true',
        create_resource_group: 'false'
      }
    });
    expect(dedicatedSharedRg.label).to.equal('Dedicated Service (Shared RG)');
    expect(dedicatedSharedRg.badgeClass).to.equal('badge-shared-rg');

    const dedicatedIsolatedRg = resolveComponentIsolation({
      IsSharedService: false,
      ResolvedParameters: {
        create_service: 'true',
        create_resource_group: 'true'
      }
    });
    expect(dedicatedIsolatedRg.label).to.equal(
      'Dedicated Service (Isolated RG)'
    );
    expect(dedicatedIsolatedRg.badgeClass).to.equal('badge-dedicated');
  });

  it('surfaces parse error for malformed TierParameterOverridesJson and blocks silent overwrite on save', async () => {
    const malformedParsed = parseBlueprintOverridesJson('{broken-json');
    expect(malformedParsed.parseError).to.be.a('string');
    expect(malformedParsed.parseError).to.include('Malformed');
    expect(malformedParsed.globalOverrides).to.deep.equal({});
    expect(malformedParsed.tierOverrides).to.deep.equal({});

    const arrayParsed = parseBlueprintOverridesJson('[1, 2, 3]');
    expect(arrayParsed.parseError).to.equal(
      'TierParameterOverridesJson must be a JSON object.'
    );

    const validParsed = parseBlueprintOverridesJson('{}');
    expect(validParsed.parseError).to.be.undefined;

    const corruptTemplate: EnvironmentTemplateApiModel = {
      Id: 99,
      ProjectId: 10,
      ProjectName: 'Traveler',
      Name: 'Corrupt Overrides Blueprint',
      BaseEnvironmentId: 101,
      DefaultTier: 'ephemeral',
      DefaultTtlMinutes: 240,
      MaxTtlMinutes: 1440,
      ProvisionComponentIds: [1],
      ValidationComponentIds: [],
      TierParameterOverridesJson: '{corrupt-json'
    };

    const el = await fixture<EphemeralBlueprintEditorDialog>(html`
      <ephemeral-blueprint-editor-dialog></ephemeral-blueprint-editor-dialog>
    `);

    el.openEdit({
      projectId: 10,
      projectName: 'Traveler',
      template: corruptTemplate,
      nonProdEnvironments: [
        { EnvironmentId: 101, EnvironmentName: 'Traveler-Dev' }
      ]
    });
    await settle(50);

    const internal = el as unknown as {
      overridesParseError: string | null;
      saveBlueprint: () => void;
    };
    expect(internal.overridesParseError).to.be.a('string');
    expect(internal.overridesParseError).to.include('Malformed');

    // Attempt to save while corrupt: must NOT call updateTemplate or silently overwrite with {}
    internal.saveBlueprint();
    await settle(50);
    expect(mocks.updateTemplate.mock.calls.length).to.equal(0);
  });

  it('rejects top-level arrays, nested arrays, nested objects, and null values in TierParameterOverridesJson and blocks Save', async () => {
    const topLevelArray = parseBlueprintOverridesJson(
      JSON.stringify({ ephemeral: ['a', 'b'] })
    );
    expect(topLevelArray.parseError).to.equal(
      "TierParameterOverridesJson entry 'ephemeral' must be a scalar value or a tier object."
    );

    const topLevelNull = parseBlueprintOverridesJson(
      JSON.stringify({ ephemeral: null })
    );
    expect(topLevelNull.parseError).to.equal(
      "TierParameterOverridesJson entry 'ephemeral' must be a scalar value or a tier object."
    );

    const nestedArray = parseBlueprintOverridesJson(
      JSON.stringify({ ephemeral: { ports: [80, 443] } })
    );
    expect(nestedArray.parseError).to.equal(
      "TierParameterOverridesJson entry 'ephemeral.ports' must be a scalar string, number, or boolean."
    );

    const nestedObject = parseBlueprintOverridesJson(
      JSON.stringify({ ephemeral: { nested: { plan: 'startup-4' } } })
    );
    expect(nestedObject.parseError).to.equal(
      "TierParameterOverridesJson entry 'ephemeral.nested' must be a scalar string, number, or boolean."
    );

    const nestedNull = parseBlueprintOverridesJson(
      JSON.stringify({ ephemeral: { plan: null } })
    );
    expect(nestedNull.parseError).to.equal(
      "TierParameterOverridesJson entry 'ephemeral.plan' must be a scalar string, number, or boolean."
    );

    const structuralInvalidTemplate: EnvironmentTemplateApiModel = {
      Id: 100,
      ProjectId: 10,
      ProjectName: 'Traveler',
      Name: 'Nested Object Blueprint',
      BaseEnvironmentId: 101,
      DefaultTier: 'ephemeral',
      DefaultTtlMinutes: 240,
      MaxTtlMinutes: 1440,
      ProvisionComponentIds: [1],
      ValidationComponentIds: [],
      TierParameterOverridesJson: JSON.stringify({
        ephemeral: { nested: { a: 1 } }
      })
    };

    const el = await fixture<EphemeralBlueprintEditorDialog>(html`
      <ephemeral-blueprint-editor-dialog></ephemeral-blueprint-editor-dialog>
    `);

    el.openEdit({
      projectId: 10,
      projectName: 'Traveler',
      template: structuralInvalidTemplate,
      nonProdEnvironments: [
        { EnvironmentId: 101, EnvironmentName: 'Traveler-Dev' }
      ]
    });
    await settle(50);

    const internal = el as unknown as {
      overridesParseError: string | null;
      saveBlueprint: () => void;
    };
    expect(internal.overridesParseError).to.equal(
      "TierParameterOverridesJson entry 'ephemeral.nested' must be a scalar string, number, or boolean."
    );

    internal.saveBlueprint();
    await settle(50);
    expect(mocks.updateTemplate.mock.calls.length).to.equal(0);
  });

  it('round-trips optional TeardownComponentIds across edit, toggle, portable preview, and save for PowerShell and Terraform components', async () => {
    const hybridSchemaContext: EnvironmentBlueprintSchemaContextApiModel = {
      ProjectId: 10,
      ProjectName: 'Traveler',
      Components: [
        {
          ComponentId: 1,
          ComponentName: 'Aiven-Postgres',
          ComponentType: 'Terraform',
          IsCatalogTerraform: true,
          IsEnabled: true,
          TerraformTemplateName: 'aiven-postgresql',
          Parameters: []
        },
        {
          ComponentId: 2,
          ComponentName: 'OnPrem-SqlDb-Teardown',
          ComponentType: 'PowerShell',
          IsCatalogTerraform: false,
          IsEnabled: true,
          Parameters: []
        },
        {
          ComponentId: 3,
          ComponentName: 'ArgoCD-GitOps-App',
          ComponentType: 'PowerShell',
          IsCatalogTerraform: false,
          IsEnabled: true,
          Parameters: []
        }
      ]
    };
    mocks.getSchemaContext.mockReturnValue(of(hybridSchemaContext));

    const hybridTemplate: EnvironmentTemplateApiModel = {
      Id: 55,
      ProjectId: 10,
      ProjectName: 'Traveler',
      Name: 'Hybrid On-Prem Blueprint',
      BaseEnvironmentId: 101,
      DefaultTier: 'ephemeral',
      DefaultTtlMinutes: 240,
      MaxTtlMinutes: 1440,
      ProvisionComponentIds: [1, 2, 3],
      ValidationComponentIds: [],
      TeardownComponentIds: [3],
      TierParameterOverridesJson: '{}'
    };

    mocks.updateTemplate.mockImplementation(
      (req: { environmentTemplateApiModel: EnvironmentTemplateApiModel }) =>
        of(req.environmentTemplateApiModel)
    );

    const el = await fixture<EphemeralBlueprintEditorDialog>(html`
      <ephemeral-blueprint-editor-dialog></ephemeral-blueprint-editor-dialog>
    `);

    el.openEdit({
      projectId: 10,
      projectName: 'Traveler',
      template: hybridTemplate,
      nonProdEnvironments: [
        { EnvironmentId: 101, EnvironmentName: 'Traveler-Dev' }
      ]
    });
    await settle(50);

    const internal = el as unknown as {
      toggleTeardownComponent: (compId: number, checked: boolean) => void;
      buildPortablePreviewObject: () => Record<string, unknown>;
      saveBlueprint: () => void;
    };

    internal.toggleTeardownComponent(2, true);
    await el.updateComplete;

    const preview = internal.buildPortablePreviewObject();
    expect(preview.TeardownComponentNames).to.deep.equal([
      'ArgoCD-GitOps-App',
      'OnPrem-SqlDb-Teardown'
    ]);

    internal.saveBlueprint();
    await settle(50);

    expect(mocks.updateTemplate.mock.calls.length).to.equal(1);
    const sentPayload = mocks.updateTemplate.mock.calls[0][0]
      .environmentTemplateApiModel as EnvironmentTemplateApiModel;
    expect(sentPayload.TeardownComponentIds).to.deep.equal([3, 2]);
  });

  it('renders numbered teardown sequence badges and reorders TeardownComponentIds with Move Up / Move Down buttons', async () => {
    const hybridSchemaContext: EnvironmentBlueprintSchemaContextApiModel = {
      ProjectId: 10,
      ProjectName: 'Traveler',
      Components: [
        {
          ComponentId: 1,
          ComponentName: 'Aiven-Postgres',
          ComponentType: 'Terraform',
          IsCatalogTerraform: true,
          IsEnabled: true,
          TerraformTemplateName: 'aiven-postgresql',
          Parameters: []
        },
        {
          ComponentId: 2,
          ComponentName: 'OnPrem-SqlDb-Teardown',
          ComponentType: 'PowerShell',
          IsCatalogTerraform: false,
          IsEnabled: true,
          Parameters: []
        },
        {
          ComponentId: 3,
          ComponentName: 'ArgoCD-GitOps-App',
          ComponentType: 'PowerShell',
          IsCatalogTerraform: false,
          IsEnabled: true,
          Parameters: []
        }
      ]
    };
    mocks.getSchemaContext.mockReturnValue(of(hybridSchemaContext));

    const hybridTemplate: EnvironmentTemplateApiModel = {
      Id: 56,
      ProjectId: 10,
      ProjectName: 'Traveler',
      Name: 'Ordered Teardown Blueprint',
      BaseEnvironmentId: 101,
      DefaultTier: 'ephemeral',
      DefaultTtlMinutes: 240,
      MaxTtlMinutes: 1440,
      ProvisionComponentIds: [1, 2, 3],
      ValidationComponentIds: [],
      TeardownComponentIds: [3, 2, 1],
      TierParameterOverridesJson: '{}'
    };

    mocks.updateTemplate.mockImplementation(
      (req: { environmentTemplateApiModel: EnvironmentTemplateApiModel }) =>
        of(req.environmentTemplateApiModel)
    );

    const el = await fixture<EphemeralBlueprintEditorDialog>(html`
      <ephemeral-blueprint-editor-dialog></ephemeral-blueprint-editor-dialog>
    `);

    el.openEdit({
      projectId: 10,
      projectName: 'Traveler',
      template: hybridTemplate,
      nonProdEnvironments: [
        { EnvironmentId: 101, EnvironmentName: 'Traveler-Dev' }
      ]
    });
    await settle(80);

    const dialog = el.shadowRoot!.querySelector('vaadin-dialog');
    expect(dialog).to.not.be.null;

    const getBadges = () =>
      Array.from(
        dialog!.querySelectorAll<HTMLElement>('[data-teardown-order]')
      ).map(node => node.textContent?.trim());

    expect(getBadges()).to.deep.equal(['#1', '#2', '#3']);

    const moveFirstUpBtn = dialog!.querySelector<HTMLButtonElement>(
      'vaadin-button[aria-label="Move ArgoCD-GitOps-App up in teardown order"]'
    );
    const moveLastDownBtn = dialog!.querySelector<HTMLButtonElement>(
      'vaadin-button[aria-label="Move Aiven-Postgres down in teardown order"]'
    );
    expect(moveFirstUpBtn?.hasAttribute('disabled')).to.equal(true);
    expect(moveLastDownBtn?.hasAttribute('disabled')).to.equal(true);

    // Move OnPrem-SqlDb-Teardown (#2) UP to #1 -> [2, 3, 1]
    const moveSqlUpBtn = dialog!.querySelector<HTMLElement>(
      'vaadin-button[aria-label="Move OnPrem-SqlDb-Teardown up in teardown order"]'
    );
    expect(moveSqlUpBtn).to.not.be.null;
    moveSqlUpBtn!.click();
    await settle(50);

    // Move ArgoCD-GitOps-App (now #2) DOWN to #3 -> [2, 1, 3]
    const moveArgoDownBtn = dialog!.querySelector<HTMLElement>(
      'vaadin-button[aria-label="Move ArgoCD-GitOps-App down in teardown order"]'
    );
    expect(moveArgoDownBtn).to.not.be.null;
    moveArgoDownBtn!.click();
    await settle(50);

    expect(getBadges()).to.deep.equal(['#1', '#2', '#3']);

    const internal = el as unknown as {
      buildPortablePreviewObject: () => Record<string, unknown>;
      saveBlueprint: () => void;
    };

    const preview = internal.buildPortablePreviewObject();
    expect(preview.TeardownComponentNames).to.deep.equal([
      'OnPrem-SqlDb-Teardown',
      'Aiven-Postgres',
      'ArgoCD-GitOps-App'
    ]);

    internal.saveBlueprint();
    await settle(50);

    expect(mocks.updateTemplate.mock.calls.length).to.equal(1);
    const sentPayload = mocks.updateTemplate.mock.calls[0][0]
      .environmentTemplateApiModel as EnvironmentTemplateApiModel;
    expect(sentPayload.TeardownComponentIds).to.deep.equal([2, 1, 3]);
  });
});
