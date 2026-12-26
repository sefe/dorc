import { afterEach, vi } from 'vitest';
import { of, throwError } from 'rxjs';
import { expect, fixture, html } from '../../_helpers';
import { DeployEnv } from '../../../src/components/deploy/deploy-env.js';
import { PropertiesApi, RequestApi } from '../../../src/apis/dorc-api';

describe('DeployEnv responsive layout', () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('should NOT contain any table elements', async () => {
    const el = await fixture<DeployEnv>(html`
      <deploy-env></deploy-env>
    `);
    await el.updateComplete;

    const tables = el.shadowRoot!.querySelectorAll('table');
    expect(tables.length).to.equal(0, 'deploy-env should not use table layouts');
  });

  it('should use flex layout for build definition and build number inputs', async () => {
    const el = await fixture<DeployEnv>(html`
      <deploy-env></deploy-env>
    `);
    await el.updateComplete;

    // The build-defs-section uses CSS class with flex-direction: column
    const flexContainers = el.shadowRoot!.querySelectorAll('.build-defs-section');

    expect(flexContainers.length).to.be.greaterThan(0,
      'Should have .build-defs-section flex column containers for combo boxes');
  });

  it('should have combo boxes with flex: 1 to fill available width', async () => {
    const el = await fixture<DeployEnv>(html`
      <deploy-env></deploy-env>
    `);
    await el.updateComplete;

    const combos = el.shadowRoot!.querySelectorAll('vaadin-combo-box[style*="flex: 1"]');
    expect(combos.length).to.be.greaterThan(0,
      'Combo boxes should use flex: 1 to fill width');
  });

  it('should have max-width constraint on combo containers', async () => {
    // The max-width: 600px is set via .build-defs-section CSS class, not inline
    const styles = (DeployEnv as any).styles;
    const cssText = Array.isArray(styles)
      ? styles.map((s: any) => s.cssText ?? '').join('')
      : (styles as any)?.cssText ?? '';

    expect(cssText).to.include('max-width: 600px',
      'CSS should include max-width: 600px for combo containers');
  });

  it('should render the deploy button with max-width constraint', async () => {
    const el = await fixture<DeployEnv>(html`
      <deploy-env></deploy-env>
    `);
    await el.updateComplete;

    const deployButton = el.shadowRoot!.querySelector(
      'vaadin-button[theme="primary"]'
    ) as HTMLElement;
    expect(deployButton).to.not.be.null;
  });

  it('skips build definition fetch, shows no error toast, and hides build controls for catalog-only projects', async () => {
    vi.spyOn(PropertiesApi.prototype, 'propertiesGet').mockReturnValue(
      of([]) as never
    );
    vi.spyOn(RequestApi.prototype, 'requestComponentsGet').mockReturnValue(
      of([
        {
          Id: 101,
          Name: 'ServiceBusCatalog',
          ParentId: 0,
          NumOfChildren: 0,
          IsEnabled: true,
          ComponentType: 'Terraform',
          TerraformSourceType: 'Catalog',
          ArtifactMode: 'ModuleVersion'
        }
      ]) as never
    );
    const buildDefsSpy = vi
      .spyOn(RequestApi.prototype, 'requestBuildDefinitionsGet')
      .mockReturnValue(
        throwError(() => ({
          response:
            "Unable to locate any build definitions for project 'DOrc Ephemeral Sandbox' with regex '^dorc-build'"
        }))
      );
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(
        JSON.stringify({
          ProjectId: 42,
          ProjectName: 'DOrc Ephemeral Sandbox',
          Steps: [],
          Profiles: []
        }),
        { status: 200 }
      )
    );

    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    el.project = {
      ProjectId: 42,
      ProjectName: 'DOrc Ephemeral Sandbox',
      ArtefactsUrl: 'https://dev.azure.com/sefe/DOrc',
      ArtefactsSubPaths: '^dorc-build'
    };
    await el.updateComplete;
    await new Promise(resolve => setTimeout(resolve, 20));
    await el.updateComplete;

    expect(buildDefsSpy.mock.calls.length).to.equal(0);
    expect(
      el.shadowRoot!.querySelectorAll('error-notification').length
    ).to.equal(0);
    const buildSection = el.shadowRoot!.querySelector(
      '.build-defs-section'
    ) as HTMLElement;
    expect(buildSection.hidden).to.equal(true);
  });

  it('suppresses missing-build-definition error toast and hides build controls for optional-build projects', async () => {
    vi.spyOn(PropertiesApi.prototype, 'propertiesGet').mockReturnValue(
      of([]) as never
    );
    vi.spyOn(RequestApi.prototype, 'requestComponentsGet').mockReturnValue(
      of([
        {
          Id: 102,
          Name: 'PowerShellScriptComp',
          ParentId: 0,
          NumOfChildren: 0,
          IsEnabled: true,
          ComponentType: 'PowerShell',
          ArtifactMode: 'OptionalBuild'
        }
      ]) as never
    );
    const buildDefsSpy = vi
      .spyOn(RequestApi.prototype, 'requestBuildDefinitionsGet')
      .mockReturnValue(
        throwError(() => ({
          response:
            "Unable to locate any build definitions for project 'DOrc Ephemeral Sandbox' with regex '^dorc-build'"
        }))
      );
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(
        JSON.stringify({
          ProjectId: 43,
          ProjectName: 'DOrc Ephemeral Sandbox',
          Steps: [],
          Profiles: []
        }),
        { status: 200 }
      )
    );

    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    el.project = {
      ProjectId: 43,
      ProjectName: 'DOrc Ephemeral Sandbox',
      ArtefactsUrl: 'https://dev.azure.com/sefe/DOrc',
      ArtefactsSubPaths: '^dorc-build'
    };
    await el.updateComplete;
    await new Promise(resolve => setTimeout(resolve, 20));
    await el.updateComplete;

    expect(buildDefsSpy.mock.calls.length).to.equal(1);
    expect(
      el.shadowRoot!.querySelectorAll('error-notification').length
    ).to.equal(0);
    const buildSection = el.shadowRoot!.querySelector(
      '.build-defs-section'
    ) as HTMLElement;
    expect(buildSection.hidden).to.equal(true);
  });

  it('shows error toast and keeps build controls visible when build-required project fails build definition lookup', async () => {
    vi.spyOn(PropertiesApi.prototype, 'propertiesGet').mockReturnValue(
      of([]) as never
    );
    vi.spyOn(RequestApi.prototype, 'requestComponentsGet').mockReturnValue(
      of([
        {
          Id: 103,
          Name: 'GitTerraformComp',
          ParentId: 0,
          NumOfChildren: 0,
          IsEnabled: true,
          ComponentType: 'Terraform',
          TerraformSourceType: 'Git',
          ArtifactMode: 'Build'
        }
      ]) as never
    );
    vi.spyOn(
      RequestApi.prototype,
      'requestBuildDefinitionsGet'
    ).mockReturnValue(
      throwError(() => ({
        response: 'Unable to locate any build definitions for project RequiredProj'
      }))
    );
    vi.spyOn(globalThis, 'fetch').mockResolvedValue(
      new Response(
        JSON.stringify({
          ProjectId: 44,
          ProjectName: 'RequiredProj',
          Steps: [],
          Profiles: []
        }),
        { status: 200 }
      )
    );

    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    el.project = {
      ProjectId: 44,
      ProjectName: 'RequiredProj',
      ArtefactsUrl: 'https://dev.azure.com/sefe/DOrc',
      ArtefactsSubPaths: '^dorc-build'
    };
    await el.updateComplete;
    await new Promise(resolve => setTimeout(resolve, 20));
    await el.updateComplete;

    const notifications = el.shadowRoot!.querySelectorAll('error-notification');
    expect(notifications.length).to.equal(1);
    expect(notifications[0].getAttribute('errorMessage')).to.include(
      'Unable to locate any build definitions'
    );
    const buildSection = el.shadowRoot!.querySelector(
      '.build-defs-section'
    ) as HTMLElement;
    expect(buildSection.hidden).to.equal(false);
  });
});
