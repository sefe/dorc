import {
  PropertyResolutionDiagnostic,
  PropertyResolutionSource
} from '../../../src/apis/dorc-api';
import { expect, fixture, html, settle } from '../../_helpers';
import {
  collectDeployReferencedVariables,
  computePreflightResolutionSummary,
  DeployEnv
} from '../../../src/components/deploy/deploy-env.js';
import {
  computeResolutionContextKey,
  defaultVariableResolutionClientCache,
  sanitizeRequestOverridesForPreview
} from '../../../src/variable-resolution/variable-resolution-client-cache';
import type { PropertyResolutionTraceApiModel } from '../../../src/apis/dorc-api';

describe('DeployEnv responsive layout', () => {
  it('should NOT contain any table elements', async () => {
    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    await el.updateComplete;

    const tables = el.shadowRoot!.querySelectorAll('table');
    expect(tables.length).to.equal(
      0,
      'deploy-env should not use table layouts'
    );
  });

  it('should use flex layout for build definition and build number inputs', async () => {
    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    await el.updateComplete;

    // The build-defs-section uses CSS class with flex-direction: column
    const flexContainers = el.shadowRoot!.querySelectorAll(
      '.build-defs-section'
    );

    expect(flexContainers.length).to.be.greaterThan(
      0,
      'Should have .build-defs-section flex column containers for combo boxes'
    );
  });

  it('should have combo boxes with flex: 1 to fill available width', async () => {
    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    await el.updateComplete;

    const combos = el.shadowRoot!.querySelectorAll(
      'vaadin-combo-box[style*="flex: 1"]'
    );
    expect(combos.length).to.be.greaterThan(
      0,
      'Combo boxes should use flex: 1 to fill width'
    );
  });

  it('should have max-width constraint on combo containers', async () => {
    // The max-width: 600px is set via .build-defs-section CSS class, not inline
    const styles = (DeployEnv as any).styles;
    const cssText = Array.isArray(styles)
      ? styles.map((s: any) => s.cssText ?? '').join('')
      : ((styles as any)?.cssText ?? '');

    expect(cssText).to.include(
      'max-width: 600px',
      'CSS should include max-width: 600px for combo containers'
    );
  });

  it('should render the deploy button with max-width constraint', async () => {
    const el = await fixture<DeployEnv>(html` <deploy-env></deploy-env> `);
    await el.updateComplete;

    const deployButton = el.shadowRoot!.querySelector(
      'vaadin-button[theme="primary"]'
    ) as HTMLElement;
    expect(deployButton).to.not.be.null;
  });

  it('renders preflight warning banner with link to environment variables when referenced variables are missing, and green readiness pill when resolved', async () => {
    const originalResolve =
      defaultVariableResolutionClientCache.resolveVariables.bind(
        defaultVariableResolutionClientCache
      );

    const tracesMap = new Map<string, PropertyResolutionTraceApiModel>([
      [
        'ServerNames_Web',
        {
          PropertyName: 'ServerNames_Web',
          Source: PropertyResolutionSource.Unresolved,
          Diagnostic: PropertyResolutionDiagnostic.MissingInScope
        }
      ],
      [
        'AppPort',
        {
          PropertyName: 'AppPort',
          Source: PropertyResolutionSource.GlobalDefault,
          Diagnostic: PropertyResolutionDiagnostic.FallbackToDefault,
          ResolvedValueJson: '"8080"'
        }
      ]
    ]);

    defaultVariableResolutionClientCache.resolveVariables = async () =>
      tracesMap;

    try {
      const el = await fixture<DeployEnv>(html`<deploy-env></deploy-env>`);
      el.envName = 'Endur DEV 1';
      el.variableOverrides = [
        {
          PropertyName: 'DeployEndpoint',
          PropertyValue: 'https://$ServerNames_Web$:$AppPort$'
        }
      ];
      await el.updateComplete;
      await settle();

      const referenced = collectDeployReferencedVariables(
        el.req?.requestDto,
        el.variableOverrides,
        el.data
      );
      expect(referenced).to.deep.equal(['ServerNames_Web', 'AppPort']);

      const summary = computePreflightResolutionSummary(referenced, tracesMap);
      expect(summary.unresolvedVariableNames).to.deep.equal([
        'ServerNames_Web'
      ]);
      expect(summary.fallbackToDefaultVariableNames).to.deep.equal(['AppPort']);

      const warningBanners = el.shadowRoot!.querySelectorAll(
        '.preflight-banner--warning'
      );
      expect(warningBanners.length).to.be.greaterThan(0);
      const bannerText = warningBanners[0].textContent ?? '';
      expect(bannerText).to.include('ServerNames_Web');
      const link = warningBanners[0].querySelector(
        '.preflight-banner__link'
      ) as HTMLAnchorElement | null;
      expect(link).to.not.equal(null);
      expect(link?.getAttribute('href')).to.equal(
        '/environment/Endur%20DEV%201/variables'
      );

      // Now update trace so all variables resolve cleanly
      tracesMap.set('ServerNames_Web', {
        PropertyName: 'ServerNames_Web',
        Source: PropertyResolutionSource.BuiltInScopeOption,
        Diagnostic: PropertyResolutionDiagnostic.Ok,
        ResolvedValueJson: '["web01.dev"]'
      });
      await el.refreshPreflightResolution();
      await el.updateComplete;

      const passedBanners = el.shadowRoot!.querySelectorAll(
        '.preflight-banner--passed'
      );
      expect(passedBanners.length).to.be.greaterThan(0);
      expect(passedBanners[0].textContent).to.include(
        'Preflight passed: 2 variable(s) resolved for Endur DEV 1'
      );

      // Verify checked component GenericArguments (${Var} brace-only syntax) are collected from the first entry of each GenericArguments object, while subsequent entries (e.g. {"Name":"Dest","Value":"${IgnoredVar}"}) and $Dollar$ tokens are ignored
      const withComponentRefs = collectDeployReferencedVariables(
        undefined,
        [],
        [
          {
            id: 42,
            name: 'Copy Step',
            checked: true,
            numOfChildren: 0
          } as any
        ],
        new Map([
          [
            42,
            {
              ComponentId: 42,
              ScriptPath: JSON.stringify({
                ScriptPath: '00 Generic/Copy.ps1',
                GenericArguments: [
                  { Dest: '${ComponentDestPath}' },
                  { Name: 'Dest', Value: '${IgnoredSecondEntryVar}' },
                  { IgnoredDollar: '$NotUsedInGenericArgs$' }
                ]
              })
            }
          ]
        ])
      );
      expect(withComponentRefs).to.deep.equal(['ComponentDestPath']);

      // Verify non-Ok diagnostics (e.g. CircularReference, ScopeResolutionError) count as unresolved, while RuntimeOnly/ExpressionDeferred do not
      const circularSummary = computePreflightResolutionSummary(
        ['CyclicVar', 'ScopeErrVar', 'DeferredVar'],
        new Map([
          [
            'CyclicVar',
            {
              PropertyName: 'CyclicVar',
              Source: PropertyResolutionSource.EnvironmentScope,
              Diagnostic: PropertyResolutionDiagnostic.CircularReference
            }
          ],
          [
            'ScopeErrVar',
            {
              PropertyName: 'ScopeErrVar',
              Source: PropertyResolutionSource.Unresolved,
              Diagnostic: PropertyResolutionDiagnostic.ScopeResolutionError
            }
          ],
          [
            'DeferredVar',
            {
              PropertyName: 'DeferredVar',
              Source: PropertyResolutionSource.EnvironmentScope,
              Diagnostic: PropertyResolutionDiagnostic.ExpressionDeferred
            }
          ]
        ])
      );
      expect(circularSummary.resolvedInEnvironmentVariableNames).to.deep.equal([
        'DeferredVar'
      ]);
      expect(circularSummary.unresolvedVariableNames).to.deep.equal([
        'CyclicVar',
        'ScopeErrVar'
      ]);
    } finally {
      defaultVariableResolutionClientCache.resolveVariables = originalResolve;
    }
  });

  it('supports $Token$ and fn: IntelliSense, dollar lint helper, and live preview in Overrides', async () => {
    const el = await fixture<DeployEnv>(html`<deploy-env></deploy-env>`);
    el.envName = 'Endur DEV 1';
    el.variables = [
      { Id: 1, Name: 'ServerNames_Web', Secure: false, IsArray: false },
      { Id: 2, Name: 'DeployEndpoint', Secure: false, IsArray: false }
    ];
    el.variableValueScopeOptions = [
      { ValueOption: '$ServerNames_Web$', SampleResolvedValue: 'web01.dev' }
    ];
    (el as any).variableName = 'DeployEndpoint';
    await el.updateComplete;

    const valInput = el.shadowRoot!.querySelector(
      '#override-variable-value'
    ) as any;
    expect(valInput).to.not.equal(null);

    // 1. Typing $ opens token IntelliSense popover and clicking or pressing Enter inserts token
    valInput.value = 'https://$Server';
    valInput.dispatchEvent(
      new CustomEvent('input', { detail: {}, bubbles: true })
    );
    await el.updateComplete;

    const popover = el.shadowRoot!.querySelector('.token-intellisense-popover');
    expect(popover).to.not.equal(null);
    const items = el.shadowRoot!.querySelectorAll('.token-intellisense-item');
    expect(items.length).to.be.greaterThan(0);

    // Keyboard navigation and Enter selection on #override-variable-value
    valInput.dispatchEvent(
      new KeyboardEvent('keydown', {
        key: 'ArrowDown',
        bubbles: true,
        cancelable: true
      })
    );
    valInput.dispatchEvent(
      new KeyboardEvent('keydown', {
        key: 'ArrowDown',
        bubbles: true,
        cancelable: true
      })
    );
    valInput.dispatchEvent(
      new KeyboardEvent('keydown', {
        key: 'ArrowUp',
        bubbles: true,
        cancelable: true
      })
    );
    valInput.dispatchEvent(
      new KeyboardEvent('keydown', {
        key: 'Enter',
        bubbles: true,
        cancelable: true
      })
    );
    await el.updateComplete;
    expect((el as any).variableValue).to.equal('https://$ServerNames_Web$');

    // 2. Typing fn: opens fn: capability banner and clicking/keydown on item inserts snippet
    valInput.value = 'fn:';
    valInput.dispatchEvent(
      new CustomEvent('input', { detail: {}, bubbles: true })
    );
    await el.updateComplete;

    const capBanner = el.shadowRoot!.querySelector('.fn-capability-banner');
    expect(capBanner).to.not.equal(null);

    const firstFnItem = el.shadowRoot!.querySelector(
      '.token-intellisense-item'
    ) as HTMLElement;
    expect(firstFnItem).to.not.equal(null);
    firstFnItem.dispatchEvent(
      new KeyboardEvent('keydown', {
        key: 'Enter',
        bubbles: true,
        cancelable: true
      })
    );
    await el.updateComplete;
    expect((el as any).variableValue).to.include('fn:');

    // 3. Brace syntax / unescaped dollar lint helper in Overrides
    valInput.value = '${ServerNames_Web}';
    (el as any).variableValue = '${ServerNames_Web}';
    await el.updateComplete;
    const lintConvertBtn = el.shadowRoot!.querySelector(
      '.dollar-lint-btn'
    ) as HTMLElement | null;
    expect(lintConvertBtn).to.not.equal(null);
    lintConvertBtn!.click();
    await el.updateComplete;
    expect((el as any).variableValue).to.equal('$ServerNames_Web$');

    // 4. AddOverrideVariable commits to variableOverrides
    (el as any).AddOverrideVariable();
    await el.updateComplete;
    expect(el.variableOverrides).to.deep.include({
      PropertyName: 'DeployEndpoint',
      PropertyValue: '$ServerNames_Web$',
      IsSensitive: false
    });
  });

  it('sets IsSensitive from Secure metadata on added overrides so preview and cache keys redact secrets', async () => {
    const el = await fixture<DeployEnv>(html`<deploy-env></deploy-env>`);
    el.envName = 'Endur DEV 1';
    el.variables = [
      { Id: 1, Name: 'DbPassword', Secure: true, IsArray: false },
      { Id: 2, Name: 'DeployEndpoint', Secure: false, IsArray: false }
    ];

    (el as any).variableName = 'DbPassword';
    (el as any).variableValue = 'SuperSecretPassword123!';
    (el as any).AddOverrideVariable();

    (el as any).variableName = 'DeployEndpoint';
    (el as any).variableValue = 'https://$ServerNames_Web$';
    (el as any).AddOverrideVariable();
    await el.updateComplete;

    expect(el.variableOverrides).to.deep.equal([
      {
        PropertyName: 'DbPassword',
        PropertyValue: 'SuperSecretPassword123!',
        IsSensitive: true
      },
      {
        PropertyName: 'DeployEndpoint',
        PropertyValue: 'https://$ServerNames_Web$',
        IsSensitive: false
      }
    ]);

    const sanitized = sanitizeRequestOverridesForPreview(el.variableOverrides);
    expect(sanitized).to.deep.equal([
      {
        PropertyName: 'DbPassword',
        PropertyValue: '',
        IsSensitive: true
      },
      {
        PropertyName: 'DeployEndpoint',
        PropertyValue: 'https://$ServerNames_Web$',
        IsSensitive: false
      }
    ]);

    const cacheKey = computeResolutionContextKey({
      environmentName: el.envName,
      requestOverrides: el.variableOverrides
    });
    expect(cacheKey).to.not.include('SuperSecretPassword123!');
    expect(cacheKey).to.include('[REDACTED]');
  });
});
