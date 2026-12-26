import { afterEach, describe, expect, it, vi } from 'vitest';
import {
  assessProjectArtifactSupport,
  assessSelectedArtifactRequirement,
  executeDeploymentPlan,
  fetchProjectDeploymentCatalog,
  resolveNodeArtifactMode,
  shouldShowBuildControls
} from '../../src/components/deploy/deployment-plan-client';
import { dorcApiConfiguration } from '../../src/services/dorc-api-configuration';

describe('deployment-plan-client', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('resolves artifact mode from explicit mode, catalog source, terraform, or powershell fallback', () => {
    expect(resolveNodeArtifactMode({ artifactMode: 'Build' })).toBe('Build');
    expect(
      resolveNodeArtifactMode({ terraformSourceType: 'Catalog' })
    ).toBe('ModuleVersion');
    expect(resolveNodeArtifactMode({ componentType: 'Terraform' })).toBe(
      'Build'
    );
    expect(resolveNodeArtifactMode({ componentType: 'PowerShell' })).toBe(
      'OptionalBuild'
    );
  });

  it('assesses empty, build-required, catalog-only, and optional-build selections', () => {
    const empty = assessSelectedArtifactRequirement([]);
    expect(empty.anySelected).toBe(false);
    expect(empty.requiresBuildArtifact).toBe(true);

    const buildReq = assessSelectedArtifactRequirement([
      { artifactMode: 'ModuleVersion' },
      { artifactMode: 'Build' }
    ]);
    expect(buildReq.requiresBuildArtifact).toBe(true);
    expect(buildReq.allCatalog).toBe(false);

    const catalogOnly = assessSelectedArtifactRequirement([
      { artifactMode: 'ModuleVersion' }
    ]);
    expect(catalogOnly.requiresBuildArtifact).toBe(false);
    expect(catalogOnly.allCatalog).toBe(true);

    const optionalOnly = assessSelectedArtifactRequirement([
      { artifactMode: 'OptionalBuild' },
      { artifactMode: 'ModuleVersion' }
    ]);
    expect(optionalOnly.requiresBuildArtifact).toBe(false);
    expect(optionalOnly.allCatalog).toBe(false);
    expect(optionalOnly.summaryText).toContain('optional');
  });

  it('assesses project-wide artifact support across nested component trees', () => {
    const emptySupport = assessProjectArtifactSupport([]);
    expect(emptySupport.shouldFetchBuildDefinitions).toBe(false);
    expect(emptySupport.suppressMissingBuildDefinitionsError).toBe(true);

    const catalogOnlySupport = assessProjectArtifactSupport([
      {
        children: [
          { artifactMode: 'ModuleVersion' },
          { terraformSourceType: 'Catalog' }
        ]
      }
    ]);
    expect(catalogOnlySupport.hasRequiredBuild).toBe(false);
    expect(catalogOnlySupport.hasOptionalBuild).toBe(false);
    expect(catalogOnlySupport.shouldFetchBuildDefinitions).toBe(false);
    expect(catalogOnlySupport.suppressMissingBuildDefinitionsError).toBe(true);

    const optionalOnlySupport = assessProjectArtifactSupport([
      {
        children: [
          { artifactMode: 'ModuleVersion' },
          { artifactMode: 'OptionalBuild' }
        ]
      }
    ]);
    expect(optionalOnlySupport.hasRequiredBuild).toBe(false);
    expect(optionalOnlySupport.hasOptionalBuild).toBe(true);
    expect(optionalOnlySupport.shouldFetchBuildDefinitions).toBe(true);
    expect(optionalOnlySupport.suppressMissingBuildDefinitionsError).toBe(true);

    const requiredSupport = assessProjectArtifactSupport([
      { artifactMode: 'Build' }
    ]);
    expect(requiredSupport.hasRequiredBuild).toBe(true);
    expect(requiredSupport.shouldFetchBuildDefinitions).toBe(true);
    expect(requiredSupport.suppressMissingBuildDefinitionsError).toBe(false);
  });

  it('determines build control visibility for catalog-only, optional-without-builds, and required projects', () => {
    const catalogProject = assessProjectArtifactSupport([
      { artifactMode: 'ModuleVersion' }
    ]);
    const optionalProject = assessProjectArtifactSupport([
      { artifactMode: 'OptionalBuild' }
    ]);
    const requiredProject = assessProjectArtifactSupport([
      { artifactMode: 'Build' }
    ]);
    const noSelection = assessSelectedArtifactRequirement([]);
    const catalogSelection = assessSelectedArtifactRequirement([
      { artifactMode: 'ModuleVersion' }
    ]);

    expect(
      shouldShowBuildControls(catalogProject, noSelection, 0, false, false)
    ).toBe(false);
    expect(
      shouldShowBuildControls(requiredProject, catalogSelection, 2, false, false)
    ).toBe(false);
    expect(
      shouldShowBuildControls(optionalProject, noSelection, 0, false, false)
    ).toBe(false);
    expect(
      shouldShowBuildControls(optionalProject, noSelection, 0, true, false)
    ).toBe(true);
    expect(
      shouldShowBuildControls(optionalProject, noSelection, 1, false, false)
    ).toBe(true);
    expect(
      shouldShowBuildControls(optionalProject, noSelection, 0, false, true)
    ).toBe(true);
    expect(
      shouldShowBuildControls(requiredProject, noSelection, 0, false, false)
    ).toBe(true);
  });

  it('fetches project deployment catalog and surfaces HTTP errors', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          ProjectId: 10,
          ProjectName: 'Alpha',
          Steps: [],
          Profiles: []
        }),
        { status: 200 }
      )
    );

    const catalog = await fetchProjectDeploymentCatalog(10);
    expect(catalog.ProjectName).toBe('Alpha');

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response('Not found', { status: 404 })
    );
    await expect(fetchProjectDeploymentCatalog(99)).rejects.toThrow(
      'Not found'
    );

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response('', { status: 500 })
    );
    await expect(fetchProjectDeploymentCatalog(99)).rejects.toThrow('(500)');
  });

  it('includes bearer Authorization header when accessToken is configured', async () => {
    const fetchSpy = vi
      .spyOn(globalThis, 'fetch')
      .mockImplementation(() =>
        Promise.resolve(
          new Response(
            JSON.stringify({
              ProjectId: 10,
              ProjectName: 'Alpha',
              Steps: [],
              Profiles: []
            }),
            { status: 200 }
          )
        )
      );

    vi.spyOn(dorcApiConfiguration, 'accessToken', 'get').mockReturnValue(
      () => 'fn-token'
    );
    await fetchProjectDeploymentCatalog(10);
    expect(
      (fetchSpy.mock.calls[0]?.[1]?.headers as Record<string, string>)
        .Authorization
    ).toBe('Bearer fn-token');

    vi.spyOn(dorcApiConfiguration, 'accessToken', 'get').mockReturnValue(
      () => 'Bearer already-prefixed-token'
    );
    await fetchProjectDeploymentCatalog(10);
    expect(
      (fetchSpy.mock.calls[1]?.[1]?.headers as Record<string, string>)
        .Authorization
    ).toBe('Bearer already-prefixed-token');
  });

  it('executes deployment plan and surfaces HTTP errors', async () => {
    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response(
        JSON.stringify({
          TargetMode: 'NewEphemeralEnvironment',
          RequestId: 501,
          RequestIds: [501],
          EnvironmentName: 'alpha-eph-1234',
          Status: 'Provisioning',
          EffectiveArtifactMode: 'None'
        }),
        { status: 200 }
      )
    );

    const result = await executeDeploymentPlan({
      Project: 'Alpha',
      TargetMode: 'NewEphemeralEnvironment',
      BlueprintId: 7
    });
    expect(result.EnvironmentName).toBe('alpha-eph-1234');
    expect(result.RequestId).toBe(501);

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response('Bad plan', { status: 400 })
    );
    await expect(
      executeDeploymentPlan({
        Project: 'Alpha',
        TargetMode: 'ExistingEnvironment'
      })
    ).rejects.toThrow('Bad plan');

    vi.spyOn(globalThis, 'fetch').mockResolvedValueOnce(
      new Response('', { status: 502 })
    );
    await expect(
      executeDeploymentPlan({
        Project: 'Alpha',
        TargetMode: 'ExistingEnvironment'
      })
    ).rejects.toThrow('(502)');
  });
});
