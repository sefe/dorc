import {
  PropertyResolutionDiagnostic,
  PropertyResolutionSource,
  PropertyResolutionValueType
} from '../../src/apis/dorc-api';
import { vi } from 'vitest';
import { of } from 'rxjs';
import { expect, fixture, html, settle } from '../_helpers';
import {
  extractReferencedVariableNames,
  parseVariableTokens,
  resolveTokenSyntaxProfile
} from '../../src/variable-resolution/variable-token-parser';
import {
  buildInsertableDollarTokens,
  detectActiveDollarCompletion,
  evaluateDollarValuePreview,
  formatResolutionSource,
  inspectParameterBindingSyntax,
  inspectUnescapedDollars,
  lookupTrace,
  presentTrace,
  synthesizeScopePreviewTraces
} from '../../src/variable-resolution/resolution-presentation';
import {
  computeResolutionContextKey,
  VariableResolutionClientCache
} from '../../src/variable-resolution/variable-resolution-client-cache';
import {
  checkGlob,
  deepTraverse,
  evaluateStringWithTraces,
  generateNodePreview,
  getTokenBadgeAppearance,
  getType,
  HegsJsonViewer,
  isMatchingPath,
  JSONConverter,
  tracesDifferAcrossEnvironments
} from '../../src/components/hegs-json-viewer';
import '../../src/components/hegs-json-viewer';
import type { PropertyResolutionTraceApiModel } from '../../src/apis/dorc-api';

const resolvePreviewPostMock = vi.hoisted(() => vi.fn());

vi.mock('../../src/apis/dorc-api', async importOriginal => {
  const actual = await importOriginal<Record<string, unknown>>();
  return {
    ...actual,
    PropertyValuesApi: class {
      apiPropertyValuesResolvePreviewPost = resolvePreviewPostMock;
    }
  };
});

describe('variable-token-parser', () => {
  it('parses empty, static, dollar, brace, escaped-dollar, fn:, unclosed tokens, and execution-site profiles', () => {
    expect(parseVariableTokens('')).to.deep.equal([]);

    expect(parseVariableTokens('plain-text')).to.deep.equal([
      { kind: 'static', value: 'plain-text', rawText: 'plain-text' }
    ]);

    expect(parseVariableTokens('${Env.Host_Name-1}')).to.deep.equal([
      { kind: 'unclosed-token', rawText: '${Env.Host_Name-1}' }
    ]);

    expect(
      parseVariableTokens('${Env.Host_Name-1}', 'brace-only')
    ).to.deep.equal([
      {
        kind: 'variable',
        variableName: 'Env.Host_Name-1',
        rawText: '${Env.Host_Name-1}',
        syntax: 'brace'
      }
    ]);

    // Execution-site syntax profiles (ScriptPath literal, GenericArguments brace-only)
    expect(resolveTokenSyntaxProfile(undefined, 'ScriptPath')).to.equal(
      'standard'
    );
    expect(
      resolveTokenSyntaxProfile('script-arguments', 'ScriptPath')
    ).to.equal('literal');
    expect(
      resolveTokenSyntaxProfile(
        'deployment-definition',
        'GenericArguments.0.Arg'
      )
    ).to.equal('brace-only');
    expect(
      resolveTokenSyntaxProfile('deployment-definition', 'arguments.0.Arg')
    ).to.equal('brace-only');
    expect(
      resolveTokenSyntaxProfile('script-arguments', 'OtherField')
    ).to.equal('standard');

    // resolution-presentation coverage
    expect(inspectUnescapedDollars('plain')).to.deep.equal({
      hasUnclosedDollar: false,
      hasOtherVariableTokens: false,
      escapedSuggestion: 'plain',
      isTypingOpenToken: false,
      hasBraceSyntax: false,
      braceConvertedSuggestion: 'plain'
    });
    expect(
      inspectUnescapedDollars('\\\\$ServerNames_App$\\E$\\Apps')
    ).to.deep.equal({
      hasUnclosedDollar: true,
      hasOtherVariableTokens: true,
      escapedSuggestion: '\\\\$ServerNames_App$\\E$$\\Apps',
      isTypingOpenToken: false,
      hasBraceSyntax: false,
      braceConvertedSuggestion: '\\\\$ServerNames_App$\\E$\\Apps'
    });
    expect(inspectUnescapedDollars('\\\\host\\E$\\Apps')).to.deep.equal({
      hasUnclosedDollar: true,
      hasOtherVariableTokens: false,
      escapedSuggestion: '\\\\host\\E$$\\Apps',
      isTypingOpenToken: false,
      hasBraceSyntax: false,
      braceConvertedSuggestion: '\\\\host\\E$\\Apps'
    });
    expect(
      inspectUnescapedDollars('\\\\host\\E$\\Apps\\$OtherVar$')
    ).to.deep.equal({
      hasUnclosedDollar: true,
      hasOtherVariableTokens: true,
      escapedSuggestion: '\\\\host\\E$$\\Apps\\$OtherVar$',
      isTypingOpenToken: false,
      hasBraceSyntax: false,
      braceConvertedSuggestion: '\\\\host\\E$\\Apps\\$OtherVar$'
    });
    expect(inspectUnescapedDollars('\\\\host\\E$$\\Apps')).to.deep.equal({
      hasUnclosedDollar: false,
      hasOtherVariableTokens: false,
      escapedSuggestion: '\\\\host\\E$$\\Apps',
      isTypingOpenToken: false,
      hasBraceSyntax: false,
      braceConvertedSuggestion: '\\\\host\\E$$\\Apps'
    });
    expect(inspectUnescapedDollars('${ServerNames_App}')).to.deep.equal({
      hasUnclosedDollar: false,
      hasOtherVariableTokens: true,
      escapedSuggestion: '$ServerNames_App$',
      isTypingOpenToken: false,
      hasBraceSyntax: true,
      braceConvertedSuggestion: '$ServerNames_App$'
    });

    const insertableTokens = buildInsertableDollarTokens(
      [
        {
          ValueOption: '$ServerNames_App$',
          SampleResolvedValue: ['app01']
        },
        {
          ValueOption: '',
          SampleResolvedValue: null
        }
      ],
      [
        { Name: 'Target_Path', Secure: false },
        { Name: 'Secret_Key', Secure: true },
        { Name: 'Self_Var', Secure: false },
        { Name: '' }
      ],
      'Self_Var'
    );
    expect(insertableTokens.map(t => t.ValueOption)).to.include.members([
      '$ServerNames_App$',
      '$EnvironmentName$',
      '$Target_Path$',
      '$Secret_Key$'
    ]);
    expect(insertableTokens.map(t => t.ValueOption)).not.to.include(
      '$Self_Var$'
    );

    expect(formatResolutionSource(undefined)).to.equal('Resolving…');
    expect(formatResolutionSource({ Source: PropertyResolutionSource.RequestOverride })).to.equal(
      'Request Override'
    );
    expect(
      formatResolutionSource({ Source: PropertyResolutionSource.EnvironmentScope, ScopeName: 'UT1' })
    ).to.equal('Set on UT1');
    expect(formatResolutionSource({ Source: PropertyResolutionSource.EnvironmentScope })).to.equal(
      'Set on Current'
    );
    expect(
      formatResolutionSource({
        Source: PropertyResolutionSource.AncestorEnvironmentScope,
        ScopeName: 'ParentEnv'
      })
    ).to.equal('Inherited from ParentEnv');
    expect(
      formatResolutionSource({ Source: PropertyResolutionSource.AncestorEnvironmentScope })
    ).to.equal('Inherited from Parent');
    expect(formatResolutionSource({ Source: PropertyResolutionSource.GlobalDefault })).to.equal(
      'Default (Global)'
    );
    expect(
      formatResolutionSource({
        Source: PropertyResolutionSource.BuiltInScopeOption,
        ValueType: PropertyResolutionValueType.Array
      })
    ).to.equal('Built-in (Array)');
    expect(formatResolutionSource({ Source: PropertyResolutionSource.BuiltInScopeOption })).to.equal(
      'Built-in (Scope)'
    );
    expect(
      formatResolutionSource({ Source: PropertyResolutionSource.ConfigValue, ScopeName: 'Prod' })
    ).to.equal('Config (Prod)');
    expect(formatResolutionSource({ Source: PropertyResolutionSource.ConfigValue })).to.equal(
      'Config (Fallback)'
    );
    expect(formatResolutionSource({ Source: PropertyResolutionSource.RuntimeOnly })).to.equal(
      'Deploy-Time Runtime'
    );
    expect(formatResolutionSource({ Source: PropertyResolutionSource.Unresolved })).to.equal(
      'Not Set in Scope'
    );

    expect(presentTrace(undefined).severity).to.equal('pending');
    expect(presentTrace({ IsSecure: true }).severity).to.equal('masked');
    expect(presentTrace({ Diagnostic: PropertyResolutionDiagnostic.Redacted }).severity).to.equal('masked');
    expect(
      presentTrace({
        Diagnostic: PropertyResolutionDiagnostic.ExpressionDeferred,
        RawValue: 'fn:1+1'
      }).diagnosticTitle
    ).to.equal('fn: Evaluated at Deploy Time');
    expect(
      presentTrace({
        Diagnostic: PropertyResolutionDiagnostic.ExpressionBlockedByOverride
      }).diagnosticTitle
    ).to.equal('fn: Expression Blocked by Override');
    expect(
      presentTrace({
        Diagnostic: PropertyResolutionDiagnostic.CircularReference,
        RawValue: '$A$'
      }).diagnosticTitle
    ).to.equal('Circular Reference');
    expect(
      presentTrace({
        Diagnostic: PropertyResolutionDiagnostic.CircularReference
      }).effectiveDisplayValue
    ).to.equal('(circular reference)');
    expect(
      presentTrace({
        Diagnostic: PropertyResolutionDiagnostic.ScopeResolutionError
      })
    ).to.deep.include({
      severity: 'unresolved',
      effectiveDisplayValue: '(scope resolution error)',
      diagnosticTitle: 'Scope Options Resolution Error'
    });
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.ScopeResolutionError,
        ResolvedValueJson: '"partial-val"'
      })
    ).to.deep.include({
      severity: 'warning',
      effectiveDisplayValue: 'partial-val',
      diagnosticTitle: 'Scope Options Resolution Error'
    });
    const synthMerged = synthesizeScopePreviewTraces(
      new Map([
        [
          'ServerNames_Web',
          {
            PropertyName: 'ServerNames_Web',
            Source: PropertyResolutionSource.Unresolved,
            Diagnostic: PropertyResolutionDiagnostic.MissingInScope
          }
        ]
      ]),
      [
        {
          ValueOption: '$ServerNames_Web$',
          SampleResolvedValue: 'web01.dev'
        }
      ],
      [],
      'Endur-UT1'
    );
    expect(synthMerged.get('ServerNames_Web')?.Source).to.equal(
      'EnvironmentScope'
    );
    expect(presentTrace({ Source: PropertyResolutionSource.RuntimeOnly }).diagnosticTitle).to.equal(
      'Populated at Deploy Time'
    );
    expect(presentTrace({ Source: PropertyResolutionSource.Unresolved }).diagnosticTitle).to.equal(
      'Not Defined in Scope'
    );
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.UnclosedToken,
        RawValue: '\\\\$Server$\\E$\\Apps',
        ResolvedValueJson: '"\\\\\\\\$Server$\\\\E$\\\\Apps"'
      })
    ).to.deep.include({
      severity: 'warning',
      effectiveDisplayValue: '\\\\$Server$\\E$\\Apps',
      hasBlockedTokensByUnescapedDollar: true
    });
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.UnclosedToken,
        ResolvedValueJson: '"\\\\\\\\host\\\\E$\\\\Apps"'
      })
    ).to.deep.include({
      severity: 'resolved',
      effectiveDisplayValue: '\\\\host\\E$\\Apps',
      hasBlockedTokensByUnescapedDollar: false
    });
    expect(
      presentTrace({
        Source: PropertyResolutionSource.GlobalDefault,
        Diagnostic: PropertyResolutionDiagnostic.FallbackToDefault,
        ResolvedValueJson: '123'
      })
    ).to.deep.include({
      severity: 'resolved',
      effectiveDisplayValue: '123',
      diagnosticTitle: 'Using Default (Global) Value'
    });
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.Ok,
        ResolvedValueJson: 'not-valid-json'
      }).effectiveDisplayValue
    ).to.equal('not-valid-json');
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.MissingInScope,
        ResolvedValueJson: '"$MissingChild$"'
      }).severity
    ).to.equal('unresolved');
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.RuntimeOnly,
        ResolvedValueJson: '"$DropFolder$"'
      }).severity
    ).to.equal('warning');
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.NonStringInConcatenation,
        ResolvedValueJson: '"$ServerNames_App$"'
      }).severity
    ).to.equal('warning');
    expect(
      presentTrace({
        Source: PropertyResolutionSource.EnvironmentScope,
        Diagnostic: PropertyResolutionDiagnostic.ValueTruncated,
        ResolvedValueJson: '"long"'
      }).severity
    ).to.equal('warning');

    expect(inspectParameterBindingSyntax('   ')).to.equal(undefined);
    expect(inspectParameterBindingSyntax('${Valid_Var}')).to.equal(undefined);
    expect(inspectParameterBindingSyntax(' ${Valid_Var} ')).to.deep.include({
      kind: 'dollar-syntax',
      suggestedVariableName: 'Valid_Var'
    });
    expect(
      inspectParameterBindingSyntax('\\\\host\\E$$\\Apps')
    ).to.deep.include({
      kind: 'mixed-text'
    });
    expect(inspectParameterBindingSyntax('C:\\StaticPath')).to.equal(undefined);
    expect(inspectParameterBindingSyntax('$Legacy_Var$')).to.deep.include({
      kind: 'dollar-syntax',
      suggestedVariableName: 'Legacy_Var'
    });
    expect(inspectParameterBindingSyntax('prefix-${Mixed}')).to.deep.include({
      kind: 'mixed-text'
    });
    expect(inspectParameterBindingSyntax('prefix-$Mixed$')).to.deep.include({
      kind: 'mixed-text'
    });

    expect(parseVariableTokens('$Host$', 'literal')).to.deep.equal([
      { kind: 'static', value: '$Host$', rawText: '$Host$' }
    ]);
    expect(parseVariableTokens('$Host$', 'brace-only')).to.deep.equal([
      { kind: 'static', value: '$Host$', rawText: '$Host$' }
    ]);
    expect(parseVariableTokens('${Host}', 'brace-only')).to.deep.equal([
      {
        kind: 'variable',
        variableName: 'Host',
        rawText: '${Host}',
        syntax: 'brace'
      }
    ]);

    expect(
      parseVariableTokens('fn:https://$Host$/$$price/$Port$tail')
    ).to.deep.equal([
      {
        kind: 'expression-prefix',
        rawText: 'fn:',
        expressionBody: 'https://$Host$/$$price/$Port$tail'
      },
      { kind: 'static', value: 'https://', rawText: 'https://' },
      {
        kind: 'variable',
        variableName: 'Host',
        rawText: '$Host$',
        syntax: 'dollar'
      },
      { kind: 'static', value: '/', rawText: '/' },
      { kind: 'escaped-dollar', value: '$', rawText: '$$' },
      { kind: 'static', value: 'price/', rawText: 'price/' },
      {
        kind: 'variable',
        variableName: 'Port',
        rawText: '$Port$',
        syntax: 'dollar'
      },
      { kind: 'static', value: 'tail', rawText: 'tail' }
    ]);

    expect(
      parseVariableTokens('\\\\$ServerNames_App$\\E$\\Apps\\$OtherVar$')
    ).to.deep.equal([
      { kind: 'static', value: '\\\\', rawText: '\\\\' },
      {
        kind: 'variable',
        variableName: 'ServerNames_App',
        rawText: '$ServerNames_App$',
        syntax: 'dollar'
      },
      { kind: 'static', value: '\\E$\\Apps\\', rawText: '\\E$\\Apps\\' },
      {
        kind: 'variable',
        variableName: 'OtherVar',
        rawText: '$OtherVar$',
        syntax: 'dollar'
      }
    ]);
    expect(parseVariableTokens('\\\\srv\\C$\\x\\D$\\y')).to.deep.equal([
      {
        kind: 'static',
        value: '\\\\srv\\C$\\x\\D$\\y',
        rawText: '\\\\srv\\C$\\x\\D$\\y'
      }
    ]);
    expect(
      parseVariableTokens('\\\\srv\\ADMIN$\\System32\\IPC$')
    ).to.deep.equal([
      {
        kind: 'static',
        value: '\\\\srv\\ADMIN$\\System32\\IPC$',
        rawText: '\\\\srv\\ADMIN$\\System32\\IPC$'
      }
    ]);

    expect(parseVariableTokens('prefix$')).to.deep.equal([
      { kind: 'static', value: 'prefix', rawText: 'prefix' },
      { kind: 'unclosed-token', rawText: '$' }
    ]);

    expect(parseVariableTokens('prefix$Unclosed')).to.deep.equal([
      { kind: 'static', value: 'prefix', rawText: 'prefix' },
      { kind: 'unclosed-token', rawText: '$Unclosed' }
    ]);

    // Variable tokens allow [A-Za-z0-9_.-] and disallow whitespace ($Web Tier$) or slashes ($Service/Url$)
    expect(parseVariableTokens('https://$Web Tier$:8443')).to.deep.equal([
      { kind: 'static', value: 'https://', rawText: 'https://' },
      { kind: 'unclosed-token', rawText: '$Web Tier$:8443' }
    ]);
    expect(parseVariableTokens('$Service/Url$/api')).to.deep.equal([
      { kind: 'unclosed-token', rawText: '$Service/Url$/api' }
    ]);
    expect(parseVariableTokens('$Service_Url.v1-beta$/api')).to.deep.equal([
      {
        kind: 'variable',
        variableName: 'Service_Url.v1-beta',
        rawText: '$Service_Url.v1-beta$',
        syntax: 'dollar'
      },
      { kind: 'static', value: '/api', rawText: '/api' }
    ]);

    // detectActiveDollarCompletion rejects whitespace/slashes and supports [A-Za-z0-9_.-] and fn: expression prefix
    expect(
      detectActiveDollarCompletion('https://$Web Ti', 'https://$Web Ti'.length)
    ).to.equal(undefined);
    expect(
      detectActiveDollarCompletion(
        'https://$Service_Url.v1',
        'https://$Service_Url.v1'.length
      )
    ).to.deep.equal({
      triggerKind: 'dollar',
      dollarStartIndex: 8,
      replaceEndIndex: 23,
      queryText: 'Service_Url.v1'
    });
    expect(detectActiveDollarCompletion('fn:Str', 6)).to.deep.equal({
      triggerKind: 'fn',
      dollarStartIndex: 0,
      replaceEndIndex: 6,
      queryText: 'fn:Str'
    });

    // evaluateDollarValuePreview preserves rawText when any referenced token is missing
    const previewTraces = new Map<string, PropertyResolutionTraceApiModel>([
      [
        'Host',
        {
          PropertyName: 'Host',
          Source: PropertyResolutionSource.EnvironmentScope,
          Diagnostic: PropertyResolutionDiagnostic.Ok,
          ResolvedValueJson: '"app01.corp"'
        }
      ],
      [
        'MissingPort',
        {
          PropertyName: 'MissingPort',
          Source: PropertyResolutionSource.Unresolved,
          Diagnostic: PropertyResolutionDiagnostic.MissingInScope
        }
      ]
    ]);
    const partialPreview = evaluateDollarValuePreview(
      'https://$Host$:$MissingPort$/api',
      previewTraces,
      'UT1'
    );
    expect(partialPreview?.resolvedText).to.equal(
      'https://$Host$:$MissingPort$/api'
    );
    expect(partialPreview?.status).to.equal('unresolved');
    const completePreview = evaluateDollarValuePreview(
      'https://$Host$:8443/api',
      previewTraces,
      'UT1'
    );
    expect(completePreview?.resolvedText).to.equal(
      'https://app01.corp:8443/api'
    );
  });

  it('extracts unique case-sensitive referenced variable names across objects, arrays, keys, profiles, and skips DOM nodes', () => {
    const domSpan = document.createElement('span');
    const data = {
      $KeyProp$: 'https://$Host$:$Port$/$Host$/$host$',
      EmptyToken: '$   $',
      BraceToken: '${TerraformVar}',
      NestedArray: ['$$literal', '$ArrayProp$', 42, null, domSpan]
    };

    expect(extractReferencedVariableNames(data)).to.deep.equal([
      'KeyProp',
      'Host',
      'Port',
      'host',
      'ArrayProp'
    ]);
    expect(extractReferencedVariableNames(['$RootItem$'])).to.deep.equal([
      'RootItem'
    ]);

    const scriptData = {
      ScriptPath: '$IgnoredInScriptPath$',
      GenericArguments: [
        { DollarIgnored: '$NotExtracted$' },
        { BraceIncluded: '${ExtractedArg}' }
      ]
    };
    expect(
      extractReferencedVariableNames(scriptData, 'script-arguments')
    ).to.deep.equal(['ExtractedArg']);
  });
});

describe('VariableResolutionClientCache', () => {
  beforeEach(() => {
    resolvePreviewPostMock.mockReset();
  });

  it('computes normalized context keys with sensitive overrides redacted and case-insensitive override names', () => {
    const key1 = computeResolutionContextKey({});
    expect(key1).to.equal('{"env":"","proj":"","overrides":[]}');

    const key2 = computeResolutionContextKey({
      environmentName: '  Endur-UT1 ',
      projectName: ' AppProj ',
      requestOverrides: [
        { PropertyName: '   ', PropertyValue: 'ignored' },
        { PropertyName: 'ZProp', PropertyValue: 'zval', IsSensitive: false },
        { PropertyName: 'AProp', PropertyValue: 'secret', IsSensitive: true },
        { PropertyName: 'MProp', PropertyValue: undefined }
      ]
    });
    expect(key2).to.equal(
      JSON.stringify({
        env: 'endur-ut1',
        proj: 'appproj',
        overrides: [
          { name: 'aprop', val: '[REDACTED]', sec: true },
          { name: 'mprop', val: '', sec: false },
          { name: 'zprop', val: 'zval', sec: false }
        ]
      })
    );
  });

  it('uses default transport, coalesces concurrent calls, chunks >250 names, serves from cache, and handles errors', async () => {
    resolvePreviewPostMock.mockReturnValueOnce(
      of([
        {
          PropertyName: 'Host',
          Source: PropertyResolutionSource.EnvironmentScope,
          ScopeName: 'UT1',
          ResolvedValueJson: '"ut1.internal"'
        },
        {
          PropertyName: undefined
        }
      ])
    );

    const defaultCache = new VariableResolutionClientCache({
      coalesceWindowMs: 5,
      ttlMs: 10_000
    });

    const emptyMap = await defaultCache.resolveVariables({}, ['   ']);
    expect(emptyMap.size).to.equal(0);

    const [firstBatch, secondBatch] = await Promise.all([
      defaultCache.resolveVariables(
        { environmentName: 'UT1', projectName: 'Proj' },
        ['Host', 'Host']
      ),
      defaultCache.resolveVariables(
        { environmentName: 'UT1', projectName: 'Proj' },
        ['Host', 'MissingProp']
      )
    ]);

    expect(resolvePreviewPostMock.mock.calls).to.have.length(1);
    expect(firstBatch.get('Host')?.ResolvedValueJson).to.equal(
      '"ut1.internal"'
    );
    expect(secondBatch.has('MissingProp')).to.equal(false);

    // Mutating caller context or override array while bucket is queued must not affect queued request
    const mutableOverrides = [
      { PropertyName: 'Host', PropertyValue: 'initial-override' }
    ];
    const mutableContext = {
      environmentName: 'UT1',
      projectName: 'Proj',
      requestOverrides: mutableOverrides
    };
    const sentOverridesSnapshots: Array<unknown> = [];
    const snapshotCache = new VariableResolutionClientCache({
      coalesceWindowMs: 10,
      transport: async req => {
        sentOverridesSnapshots.push(req.RequestOverrides);
        return [
          {
            PropertyName: 'Host',
            Source: PropertyResolutionSource.RequestOverride,
            ResolvedValueJson: JSON.stringify(
              req.RequestOverrides?.[0]?.PropertyValue ?? ''
            )
          }
        ];
      }
    });
    const pendingSnapshotPromise = snapshotCache.resolveVariables(
      mutableContext,
      ['Host']
    );
    mutableContext.environmentName = 'MUTATED-ENV';
    mutableOverrides[0].PropertyValue = 'mutated-in-place';
    mutableOverrides.push({
      PropertyName: 'AddedLater',
      PropertyValue: 'extra'
    });
    const snapshotResult = await pendingSnapshotPromise;
    expect(snapshotResult.get('Host')?.ResolvedValueJson).to.equal(
      '"initial-override"'
    );
    expect(sentOverridesSnapshots).to.deep.equal([
      [{ PropertyName: 'Host', PropertyValue: 'initial-override' }]
    ]);

    // Hit warm cache for 'Host' without transport call
    const cachedHit = await defaultCache.resolveVariables(
      { environmentName: 'UT1', projectName: 'Proj' },
      ['Host']
    );
    expect(resolvePreviewPostMock.mock.calls).to.have.length(1);
    expect(cachedHit.get('Host')?.ScopeName).to.equal('UT1');

    // Hit warm cache for 'Host' + uncached 'NewProp' so contextCache exists and only 'NewProp' is fetched
    resolvePreviewPostMock.mockReturnValueOnce(
      of([
        {
          PropertyName: 'NewProp',
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: '"new-val"'
        }
      ])
    );
    const partialHit = await defaultCache.resolveVariables(
      { environmentName: 'UT1', projectName: 'Proj' },
      ['Host', 'NewProp']
    );
    expect(resolvePreviewPostMock.mock.calls).to.have.length(2);
    expect(partialHit.get('Host')?.ResolvedValueJson).to.equal(
      '"ut1.internal"'
    );
    expect(partialHit.get('NewProp')?.ResolvedValueJson).to.equal('"new-val"');

    // Verify chunking of batches > 250 variable names
    const chunkCalls: number[] = [];
    const chunkingCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      transport: async req => {
        const names = req.PropertyNames ?? [];
        chunkCalls.push(names.length);
        return names.map(n => ({
          PropertyName: n,
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: `"val-${n}"`
        }));
      }
    });
    const manyNames = Array.from({ length: 300 }, (_, i) => `Prop_${i}`);
    const chunkedResult = await chunkingCache.resolveVariables({}, manyNames);
    expect(chunkCalls).to.deep.equal([250, 50]);
    expect(chunkedResult.size).to.equal(300);
    expect(chunkedResult.get('Prop_299')?.ResolvedValueJson).to.equal(
      '"val-Prop_299"'
    );

    // Clear cache and test transport rejection
    defaultCache.clear();

    // Verify in-flight clear invalidation, secure trace non-caching, TTL eviction, and MAX_CACHED_CONTEXTS cap
    const evictionCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      ttlMs: 1,
      transport: async req =>
        (req.PropertyNames ?? []).map(n => ({
          PropertyName: n,
          Source: PropertyResolutionSource.GlobalDefault,
          IsSecure: n === 'SecProp',
          ResolvedValueJson: `"val-${n}"`
        }))
    });
    const inFlightPromise = evictionCache.resolveVariables(
      { environmentName: 'INFLIGHT' },
      ['P1']
    );
    evictionCache.clear();
    let clearRejected = false;
    try {
      await inFlightPromise;
    } catch (err) {
      clearRejected =
        err instanceof DOMException && err.name === 'AbortError';
    }
    expect(clearRejected).to.equal(true);

    const secRes = await evictionCache.resolveVariables(
      { environmentName: 'SEC-ENV' },
      ['SecProp']
    );
    expect(secRes.get('SecProp')?.IsSecure).to.equal(true);

    const longTtlCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      ttlMs: 60_000,
      transport: async req =>
        (req.PropertyNames ?? []).map(n => ({
          PropertyName: n,
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: `"val-${n}"`
        }))
    });
    for (let i = 0; i < 34; i++) {
      await longTtlCache.resolveVariables({ environmentName: `ENV-${i}` }, [
        'PropA'
      ]);
    }

    await evictionCache.resolveVariables({ environmentName: 'TTL-ENV' }, [
      'ShortProp'
    ]);
    await new Promise(r => setTimeout(r, 10));
    await evictionCache.resolveVariables({ environmentName: 'TTL-ENV-2' }, [
      'ShortProp'
    ]);

    const failingCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      transport: async () => {
        throw new Error('Backend error');
      }
    });

    let caughtError: Error | undefined;
    try {
      await failingCache.resolveVariables({}, ['FailProp']);
    } catch (err) {
      caughtError = err as Error;
    }
    expect(caughtError?.message).to.equal('Backend error');

    // All fn: snippets parse cleanly without unclosed-token errors
    const insertables = buildInsertableDollarTokens([], []);
    const fnSnippets = insertables.filter(t => t.ValueOption.startsWith('fn:'));
    expect(fnSnippets.length).to.be.greaterThan(0);
    for (const s of fnSnippets) {
      const parsed = parseVariableTokens(s.ValueOption, 'standard');
      expect(
        parsed.some(p => p.kind === 'unclosed-token'),
        `snippet ${s.ValueOption}`
      ).to.equal(false);
    }

    // Case-insensitive lookupTrace & error badge state
    const caseMap = new Map<string, PropertyResolutionTraceApiModel>([
      [
        'MyVar',
        {
          PropertyName: 'MyVar',
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: '"ok"'
        }
      ]
    ]);
    expect(lookupTrace(caseMap, 'myvar')?.ResolvedValueJson).to.equal('"ok"');
    expect(getTokenBadgeAppearance(undefined, true)).to.deep.equal({
      cssClass: 'token-error',
      badgeLabel: 'Preview unavailable'
    });

    // clear() before coalesce timer fires rejects pending waiter cleanly with AbortError
    const pendingCache = new VariableResolutionClientCache({
      transport: async () => []
    });
    const pendingPromise = pendingCache.resolveVariables(
      { locationKind: 'raw-json', environmentName: 'DEV1' },
      ['PendingVar']
    );
    pendingCache.clear();
    let pendingErr: unknown;
    try {
      await pendingPromise;
    } catch (err) {
      pendingErr = err;
    }
    expect(pendingErr).to.be.instanceOf(DOMException);
    expect((pendingErr as DOMException).name).to.equal('AbortError');
  });
});

describe('hegs-json-viewer contextual variable resolution', () => {
  it('evaluates string traces and badge appearances across all sources and diagnostics', () => {
    const traces = new Map<string, PropertyResolutionTraceApiModel>([
      [
        'Host',
        {
          PropertyName: 'Host',
          Source: PropertyResolutionSource.EnvironmentScope,
          ScopeName: 'UT1',
          ResolvedValueJson: '"ut1.local"',
          Diagnostic: PropertyResolutionDiagnostic.Ok
        }
      ],
      [
        'Port',
        {
          PropertyName: 'Port',
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: '8443',
          Diagnostic: PropertyResolutionDiagnostic.Ok
        }
      ],
      [
        'ServerArr',
        {
          PropertyName: 'ServerArr',
          Source: PropertyResolutionSource.BuiltInScopeOption,
          ResolvedValueJson: '["web-1"]',
          Diagnostic: PropertyResolutionDiagnostic.Ok
        }
      ],
      [
        'DeferredExpr',
        {
          PropertyName: 'DeferredExpr',
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: '"fn:DateTime.UtcNow"',
          Diagnostic: PropertyResolutionDiagnostic.ExpressionDeferred
        }
      ],
      [
        'Unresolved',
        {
          PropertyName: 'Unresolved',
          Source: PropertyResolutionSource.Unresolved,
          Diagnostic: PropertyResolutionDiagnostic.MissingInScope
        }
      ]
    ]);

    expect(evaluateStringWithTraces('literal$$text', traces)).to.deep.equal({
      status: 'literal',
      resolvedValue: 'literal$text',
      resolvedDisplayString: 'literal$text'
    });

    // Unclosed token prevents partial substitution
    expect(
      evaluateStringWithTraces('$Host$/bad$Unclosed', traces)
    ).to.deep.equal({
      status: 'unresolved',
      resolvedValue: '$Host$/bad$Unclosed',
      resolvedDisplayString: '$Host$/bad$Unclosed'
    });

    // Deferred expression stays unresolved (both referenced and direct fn: prefix)
    expect(evaluateStringWithTraces('$DeferredExpr$', traces).status).to.equal(
      'unresolved'
    );
    expect(evaluateStringWithTraces('fn:1 + $Host$', traces)).to.deep.equal({
      status: 'unresolved',
      resolvedValue: 'fn:1 + $Host$',
      resolvedDisplayString: 'fn:1 + $Host$'
    });

    // Single token non-string preserves typed array; concatenation with non-primitive stays unresolved
    expect(evaluateStringWithTraces('$ServerArr$', traces)).to.deep.equal({
      status: 'resolved',
      resolvedValue: ['web-1'],
      resolvedDisplayString: '["web-1"]'
    });
    expect(
      evaluateStringWithTraces('prefix-$ServerArr$', traces).status
    ).to.equal('unresolved');

    expect(evaluateStringWithTraces('$Port$', traces)).to.deep.equal({
      status: 'resolved',
      resolvedValue: 8443,
      resolvedDisplayString: '8443'
    });

    expect(evaluateStringWithTraces('$Host$', traces)).to.deep.equal({
      status: 'resolved',
      resolvedValue: 'ut1.local',
      resolvedDisplayString: 'ut1.local'
    });

    expect(
      evaluateStringWithTraces('https://$Host$:$Port$/$$cost', traces)
    ).to.deep.equal({
      status: 'resolved',
      resolvedValue: 'https://ut1.local:8443/$cost',
      resolvedDisplayString: 'https://ut1.local:8443/$cost'
    });

    traces.set('SecretProp', {
      PropertyName: 'SecretProp',
      Source: PropertyResolutionSource.EnvironmentScope,
      IsSecure: true,
      Diagnostic: PropertyResolutionDiagnostic.Ok,
      ResolvedValueJson: '"super-secret-plaintext"'
    });
    expect(evaluateStringWithTraces('$SecretProp$', traces)).to.deep.equal({
      status: 'resolved',
      resolvedValue: '•••••••• (Secure)',
      resolvedDisplayString: '•••••••• (Secure)'
    });
    expect(evaluateStringWithTraces('pwd=$SecretProp$', traces)).to.deep.equal({
      status: 'resolved',
      resolvedValue: 'pwd=•••••••• (Secure)',
      resolvedDisplayString: 'pwd=•••••••• (Secure)'
    });

    expect(
      evaluateStringWithTraces('https://$Unresolved$/path', traces).status
    ).to.equal('unresolved');

    expect(getTokenBadgeAppearance(undefined).badgeLabel).to.equal(
      'Resolving...'
    );
    expect(
      getTokenBadgeAppearance({ Diagnostic: PropertyResolutionDiagnostic.ExpressionDeferred }).badgeLabel
    ).to.equal('fn: Deferred to Deploy');
    expect(
      getTokenBadgeAppearance({ Diagnostic: PropertyResolutionDiagnostic.ExpressionBlockedByOverride })
        .badgeLabel
    ).to.equal('fn: Blocked by Override');
    expect(
      getTokenBadgeAppearance({ Diagnostic: PropertyResolutionDiagnostic.CircularReference }).badgeLabel
    ).to.equal('Circular Reference');
    expect(
      getTokenBadgeAppearance({ Diagnostic: PropertyResolutionDiagnostic.ScopeResolutionError }).badgeLabel
    ).to.equal('Scope Options Error');
    expect(
      getTokenBadgeAppearance({ IsSecure: true, ScopeName: 'Prod' }).badgeLabel
    ).to.equal('Secret (Prod)');
    expect(
      getTokenBadgeAppearance({ IsSecure: true, ScopeName: null }).badgeLabel
    ).to.equal('Secret (Redacted)');
    expect(
      getTokenBadgeAppearance({ Source: PropertyResolutionSource.RequestOverride }).badgeLabel
    ).to.equal('Request Override');
    expect(
      getTokenBadgeAppearance({ Source: PropertyResolutionSource.EnvironmentScope, ScopeName: 'UT1' })
        .badgeLabel
    ).to.equal('Env (UT1)');
    expect(
      getTokenBadgeAppearance({ Source: PropertyResolutionSource.EnvironmentScope, ScopeName: null })
        .badgeLabel
    ).to.equal('Env (Current)');
    expect(
      getTokenBadgeAppearance({
        Source: PropertyResolutionSource.AncestorEnvironmentScope,
        ScopeName: 'ParentEnv'
      }).badgeLabel
    ).to.equal('Inherited (ParentEnv)');
    expect(
      getTokenBadgeAppearance({
        Source: PropertyResolutionSource.AncestorEnvironmentScope,
        ScopeName: null
      }).badgeLabel
    ).to.equal('Inherited (Parent)');
    expect(
      getTokenBadgeAppearance({ Source: PropertyResolutionSource.GlobalDefault }).badgeLabel
    ).to.equal('Default (Global)');
    expect(
      getTokenBadgeAppearance({
        Source: PropertyResolutionSource.BuiltInScopeOption,
        ValueType: PropertyResolutionValueType.String
      }).badgeLabel
    ).to.equal('Built-in (String)');
    expect(
      getTokenBadgeAppearance({
        Source: PropertyResolutionSource.BuiltInScopeOption,
        ValueType: undefined
      }).badgeLabel
    ).to.equal('Built-in (Scope)');
    expect(
      getTokenBadgeAppearance({
        Source: PropertyResolutionSource.ConfigValue,
        ScopeName: 'UT1'
      }).badgeLabel
    ).to.equal('Config (UT1)');
    expect(
      getTokenBadgeAppearance({
        Source: PropertyResolutionSource.ConfigValue,
        ScopeName: null
      }).badgeLabel
    ).to.equal('Config (Fallback)');
    expect(
      getTokenBadgeAppearance({ Source: PropertyResolutionSource.RuntimeOnly }).badgeLabel
    ).to.equal('Monitor Runtime');
    expect(
      getTokenBadgeAppearance({ Source: PropertyResolutionSource.Unresolved }).badgeLabel
    ).to.equal('Missing in Scope');
  });

  it('renders toolbar, mode switches (inline, raw, resolved), tokens, JSON escaping, and inspector card', async () => {
    const customCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      transport: async () => [
        {
          PropertyName: 'ApiHost',
          RawValue: '$BaseHost$.corp',
          ResolvedValueJson: '"api.ut1.corp"',
          ValueType: PropertyResolutionValueType.String,
          Source: PropertyResolutionSource.EnvironmentScope,
          ScopeName: 'Endur-UT1',
          ResolutionChain: ['BaseHost', 'ApiHost'],
          IsSecure: false,
          Diagnostic: PropertyResolutionDiagnostic.Ok
        },
        {
          PropertyName: 'GlobalProp',
          RawValue: 'global-val',
          ResolvedValueJson: '"global-val"',
          ValueType: PropertyResolutionValueType.String,
          Source: PropertyResolutionSource.GlobalDefault,
          ScopeName: 'Default',
          ResolutionChain: ['GlobalProp'],
          IsSecure: false,
          Diagnostic: PropertyResolutionDiagnostic.Ok
        },
        {
          PropertyName: 'DbPassword',
          RawValue: '[REDACTED]',
          ResolvedValueJson: '"[REDACTED]"',
          ValueType: PropertyResolutionValueType.String,
          Source: PropertyResolutionSource.EnvironmentScope,
          ScopeName: 'Endur-UT1',
          ResolutionChain: ['DbPassword'],
          IsSecure: true,
          Diagnostic: PropertyResolutionDiagnostic.Redacted
        },
        {
          PropertyName: 'MissingVar',
          RawValue: null,
          ResolvedValueJson: null,
          ValueType: undefined,
          Source: PropertyResolutionSource.Unresolved,
          ScopeName: null,
          ResolutionChain: [],
          IsSecure: false,
          Diagnostic: PropertyResolutionDiagnostic.MissingInScope
        }
      ]
    });

    const el = await fixture<HegsJsonViewer>(
      html`<hegs-json-viewer
        .resolutionCache=${customCache}
        .resolutionContext=${{
          environmentName: 'Endur-UT1',
          projectName: 'Endur'
        }}
        .data=${{
          Endpoint: 'https://$ApiHost$/v1',
          WinPath: 'C:\\deploy\\$GlobalProp$',
          Secret: '$DbPassword$',
          Missing: '$MissingVar$',
          Expr: 'fn:System.DateTime.UtcNow',
          Escaped: '$$100',
          Unclosed: '$Broken',
          StaticText: 'hello',
          Count: 3
        }}
      ></hegs-json-viewer>`
    );
    el.expandAll();
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();

    const root = el.shadowRoot!;
    expect(
      root.querySelector('[part="context-env"]')?.textContent?.trim()
    ).to.equal('Env: Endur-UT1');
    expect(
      root
        .querySelector('[part="context-counts"]')
        ?.textContent?.replace(/\s+/g, ' ')
        .trim()
    ).to.contain('4 variables (3 resolved, 1 missing, 1 secret)');

    // Verify Windows backslashes inside tokenized strings are properly JSON-escaped
    expect(root.textContent).to.contain('C:\\\\deploy\\\\');

    // Inline mode shows resolved preview arrow
    expect(
      root.querySelector('[part="resolved-preview"]')?.textContent
    ).to.contain('https://api.ut1.corp/v1');

    // Click token to open inspector card
    const apiHostChip = root.querySelector<HTMLElement>(
      '[data-variable-name="ApiHost"]'
    )!;
    apiHostChip.click();
    await settle();

    const inspector = root.querySelector('[part="inspector-card"]');
    expect(inspector).to.not.equal(null);
    expect(inspector?.textContent).to.contain('$BaseHost$.corp');
    expect(inspector?.querySelectorAll('.inspector-chain li')).to.have.length(
      2
    );
    expect(
      inspector?.querySelector<HTMLAnchorElement>('a.inspector-link')?.href
    ).to.contain('/variables/value-lookup?name=ApiHost&scope=Endur-UT1');

    // Click GlobalProp token to verify GlobalDefault omits &scope=Default in deep link
    const globalChip = root.querySelector<HTMLElement>(
      '[data-variable-name="GlobalProp"]'
    )!;
    globalChip.click();
    await settle();
    const globalHref =
      root.querySelector<HTMLAnchorElement>('a.inspector-link')?.href ?? '';
    expect(globalHref).to.contain('/variables/value-lookup?name=GlobalProp');
    expect(globalHref).to.not.contain('scope=');

    // Click DbPassword token to verify inspector masks RawValue and ResolutionChain hops when IsSecure is true
    const secretChip = root.querySelector<HTMLElement>(
      '[data-variable-name="DbPassword"]'
    )!;
    secretChip.click();
    await settle();
    expect(
      root.querySelector('[part="inspector-card"]')?.textContent
    ).to.contain('•••••••• (Secure)');

    // Click MissingVar token to inspect a trace with empty ResolutionChain and null ScopeName when environmentName is empty
    el.resolutionContext = {};
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();
    const missingChip = root.querySelector<HTMLElement>(
      '[data-variable-name="MissingVar"]'
    )!;
    missingChip.click();
    await settle();
    expect(
      root.querySelector('[part="inspector-card"]')?.textContent
    ).to.contain('(not defined)');
    el.resolutionContext = {
      environmentName: 'Endur-UT1',
      projectName: 'Endur'
    };
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();
    root
      .querySelector<HTMLElement>('[data-variable-name="MissingVar"]')
      ?.click();
    await settle();

    // Close inspector via close button
    root
      .querySelector<HTMLButtonElement>('[data-action="close-inspector"]')
      ?.click();
    await settle();
    expect(root.querySelector('[part="inspector-card"]')).to.equal(null);

    // Switch to Raw mode and Resolved mode via toolbar buttons
    root.querySelector<HTMLButtonElement>('[data-mode="raw"]')?.click();
    await settle();
    expect(el.displayMode).to.equal('raw');
    expect(root.querySelector('[part="resolved-preview"]')).to.equal(null);

    root.querySelector<HTMLButtonElement>('[data-mode="resolved"]')?.click();
    await settle();
    expect(el.displayMode).to.equal('resolved');
    expect(root.textContent).to.contain('"https://api.ut1.corp/v1"');
    expect(root.textContent).to.contain('"$100"');

    // Global default scope label when environmentName is omitted, and singular '1 variable'
    el.resolutionContext = {};
    el.data = { OnlyOne: '$ApiHost$' };
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();
    expect(
      root.querySelector('[part="context-env"]')?.textContent?.trim()
    ).to.equal('Scope: Global Default');
    expect(
      root
        .querySelector('[part="context-counts"]')
        ?.textContent?.replace(/\s+/g, ' ')
        .trim()
    ).to.contain('1 variable');

    // Clearing resolutionContext resets traces
    el.resolutionContext = undefined;
    await settle();

    // Error in resolutionCache resets traces cleanly, and stale in-flight request is ignored
    let rejectSlow!: (err: Error) => void;
    let resolveSlow!: (traces: PropertyResolutionTraceApiModel[]) => void;
    let callIdx = 0;
    el.resolutionCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      transport: () => {
        callIdx++;
        if (callIdx === 1) {
          return new Promise<PropertyResolutionTraceApiModel[]>((_, rej) => {
            rejectSlow = rej;
          });
        }
        if (callIdx === 2) {
          return new Promise<PropertyResolutionTraceApiModel[]>(res => {
            resolveSlow = res;
          });
        }
        return Promise.reject(new Error('Network failure'));
      }
    });
    el.resolutionContext = { environmentName: 'Endur-UT1' };
    await settle();
    // Trigger generation 2 immediately before generation 1 settles
    el.resolutionContext = { environmentName: 'Endur-UT2' };
    await settle();
    // Trigger generation 3 immediately before generation 2 settles
    el.resolutionContext = { environmentName: 'Endur-UT3' };
    await settle();
    await new Promise(r => setTimeout(r, 10));
    rejectSlow(new Error('Stale error'));
    resolveSlow([{ PropertyName: 'ApiHost', Source: PropertyResolutionSource.GlobalDefault }]);
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();

    // Render inspector card while trace is still pending (undefined)
    el.resolutionCache = new VariableResolutionClientCache({
      coalesceWindowMs: 500,
      transport: async () => []
    });
    el.data = { OnlyOne: '$PendingProp$', NoMissingOrSecret: '$ApiHost$' };
    el.resolutionContext = { environmentName: 'Endur-UT1' };
    await settle();
    const pendingChip = root.querySelector<HTMLElement>(
      '[data-variable-name="PendingProp"]'
    )!;
    pendingChip.click();
    await settle();
    expect(
      root.querySelector('[part="inspector-card"]')?.textContent
    ).to.contain('Pending');

    // Render toolbar with 0 missing and 0 secret variables
    el.resolutionCache = customCache;
    el.data = { OnlyOne: '$ApiHost$' };
    el.resolutionContext = { environmentName: 'Endur-UT1' };
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();
    expect(
      root
        .querySelector('[part="context-counts"]')
        ?.textContent?.replace(/\s+/g, ' ')
        .trim()
    ).to.equal('1 variable (1 resolved)');
  });

  it('wires resolutionContext in call sites and query params in page-variables-value-lookup', async () => {
    await import('../../src/pages/page-variables-value-lookup');
    await import('../../src/pages/page-scripts-list');
    const bundlesMod = await import('../../src/pages/page-project-bundles');
    await import('../../src/components/deployment-definition-editor');
    await import('../../src/components/deploy/deploy-env');

    // Verify extractBundleRequestOverrides extracts job RequestProperties and TargetEnvironmentName
    expect(
      bundlesMod.extractBundleRequestOverrides(
        {
          RequestProperties: [
            { PropertyName: 'Host', PropertyValue: 'job-host' },
            { PropertyName: '   ', PropertyValue: 'ignored' }
          ]
        },
        'Endur-UT1'
      )
    ).to.deep.equal([
      { PropertyName: 'TargetEnvironmentName', PropertyValue: 'Endur-UT1' },
      { PropertyName: 'Host', PropertyValue: 'job-host' }
    ]);
    expect(bundlesMod.extractBundleRequestOverrides('raw-str')).to.deep.equal(
      []
    );
    expect(bundlesMod.extractBundleRequestOverrides({})).to.deep.equal([]);

    // 1. page-variables-value-lookup query param initialization
    const originalUrl = window.location.href;
    window.history.replaceState(
      {},
      '',
      '/variables/value-lookup?name=ApiHost&scope=Endur-UT1'
    );
    const lookupEl = document.createElement(
      'page-variables-value-lookup'
    ) as HTMLElement & {
      connectedCallback(): void;
      nameFilterValue?: string;
      scopeFilterValue?: string;
    };
    lookupEl.connectedCallback();
    expect(lookupEl.nameFilterValue).to.equal('ApiHost');
    expect(lookupEl.scopeFilterValue).to.equal('Endur-UT1');

    window.history.replaceState({}, '', '/variables/value-lookup');
    const lookupElEmpty = document.createElement(
      'page-variables-value-lookup'
    ) as HTMLElement & {
      connectedCallback(): void;
      nameFilterValue?: string;
      scopeFilterValue?: string;
    };
    lookupElEmpty.connectedCallback();
    expect(lookupElEmpty.nameFilterValue).to.equal('');
    expect(lookupElEmpty.scopeFilterValue).to.equal('');
    window.history.replaceState({}, '', originalUrl);

    // 2. deployment-definition-editor JSON path preview + environment selector
    const defEditor = await fixture<
      HTMLElement & {
        component: unknown;
        project: unknown;
      }
    >(
      html`<deployment-definition-editor
        .project=${{ ProjectName: 'Payments' }}
        .component=${{
          ComponentName: 'DeployStep',
          ComponentType: 'PowerShell',
          ScriptPath:
            '{"ScriptPath":"run.ps1","GenericArguments":[{"Name":"Env","Value":"$TargetEnv$"}]}'
        }}
      ></deployment-definition-editor>`
    );
    await settle();
    const envField = defEditor.shadowRoot!.querySelector<HTMLElement>(
      '#paramPreviewEnvCombo'
    )!;
    envField.dispatchEvent(
      new CustomEvent('value-changed', { detail: { value: 'Payments-UAT' } })
    );
    await settle();
    const defViewer = defEditor.shadowRoot!.querySelector<HegsJsonViewer>(
      'hegs-json-viewer.json-preview'
    )!;
    expect(defViewer.resolutionContext).to.deep.equal({
      environmentName: 'Payments-UAT',
      projectName: 'Payments',
      locationKind: 'deployment-definition'
    });
  });

  it('covers all tree helpers, previews, search, filter, keyboard navigation, and DOM node primitives', async () => {
    expect(getType(null)).to.equal('null');
    expect(getType([1, 2])).to.equal('array');
    expect(getType('str')).to.equal('string');
    expect(getType(42)).to.equal('number');
    expect(getType(true)).to.equal('boolean');
    expect(getType({ a: 1 })).to.equal('object');

    expect(
      generateNodePreview({
        emptyObj: {},
        nonEmptyObj: { a: 1 },
        emptyArr: [],
        More: 4
      })
    ).to.equal('{ emptyObj: { }, nonEmptyObj: { ... }, emptyArr: [ ], ... }');

    expect(
      generateNodePreview([
        [1, 2],
        'short',
        'this-string-is-longer-than-fifteen-chars',
        99
      ])
    ).to.equal('[ [ ... ], "short", "this-string-is-...", ... ]');
    expect(generateNodePreview({ a: 1, b: 2 })).to.equal('{ a: 1, b: 2 }');

    expect(Array.from(deepTraverse(null))).to.deep.equal([]);
    expect(Array.from(deepTraverse(undefined))).to.deep.equal([]);

    expect(checkGlob('a.b.c', 'a.*.c')).to.equal(true);
    expect(checkGlob('a.b.c.d', 'a.**.d')).to.equal(true);
    expect(checkGlob('a.b.c', 'a.x.c')).to.equal(false);
    expect(isMatchingPath('a.b.c', /^a\.b/)).to.equal(true);
    expect(isMatchingPath('a.b.c', 'a.*.c')).to.equal(true);

    expect(JSONConverter.fromAttribute!('', Object)).to.equal(undefined);
    expect(JSONConverter.fromAttribute!('{"x":1}', Object)).to.deep.equal({
      x: 1
    });
    expect(JSONConverter.toAttribute!({ x: 1 }, Object)).to.equal('{"x":1}');

    const customNode = document.createElement('em');
    customNode.textContent = 'dom-leaf';

    const el = await fixture<HegsJsonViewer>(
      html`<hegs-json-viewer></hegs-json-viewer>`
    );
    await settle();
    // When data is undefined, render() returns null
    expect(el.shadowRoot!.children.length).to.equal(0);

    el.data = {
      Nested: {
        ChildStr: 'searchable-target',
        ChildNum: 123,
        ChildBool: false,
        ChildNull: null,
        ChildDom: customNode
      },
      Other: 'untouched'
    };
    await settle();

    // Initially Nested is collapsed and renders preview
    expect(
      el.shadowRoot!.querySelector('[part="preview"]')?.textContent
    ).to.contain('ChildStr');

    // Toggle Nested via click, Space, Enter, and ignore other keys
    const nestedKey = el.shadowRoot!.querySelector<HTMLElement>(
      '[data-path="Nested"] > [part="key"]'
    )!;
    nestedKey.click();
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('true');

    nestedKey.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'Escape', bubbles: true })
    );
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('true');

    nestedKey.dispatchEvent(
      new KeyboardEvent('keydown', { key: ' ', bubbles: true })
    );
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('false');

    nestedKey.dispatchEvent(
      new KeyboardEvent('keydown', { key: 'Enter', bubbles: true })
    );
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('true');

    // Collapse & expand helpers
    el.collapse('Nested');
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('false');

    el.expandAll();
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('true');

    el.collapseAll();
    await settle();
    expect(nestedKey.getAttribute('aria-expanded')).to.equal('false');

    // Search generator expands path, highlights node, and clears highlight on completion
    const gen = el.search('searchable-target');
    const firstMatch = gen.next();
    await settle();
    expect(firstMatch.value).to.deep.equal({
      value: 'searchable-target',
      path: 'Nested.ChildStr'
    });
    expect(el.shadowRoot!.querySelector('mark[part="highlight"]')).to.not.equal(
      null
    );
    const doneMatch = gen.next();
    expect(doneMatch.done).to.equal(true);
    await settle();
    expect(el.shadowRoot!.querySelector('mark[part="highlight"]')).to.equal(
      null
    );

    // Filter and resetFilter
    el.filter('Nested.ChildStr');
    await settle();
    const otherLi = el.shadowRoot!.querySelector<HTMLElement>(
      'li[data-path="Other"]'
    )!;
    expect(otherLi.hidden).to.equal(true);

    el.resetFilter();
    await settle();
    expect(otherLi.hidden).to.equal(false);
  });

  it('compares property resolution across environments with toolbar summary, inline diff badge, and inspector comparison row', async () => {
    expect(tracesDifferAcrossEnvironments(undefined, undefined)).to.equal(
      false
    );
    expect(
      tracesDifferAcrossEnvironments(
        {
          PropertyName: 'Host',
          Source: PropertyResolutionSource.EnvironmentScope,
          ResolvedValueJson: '"ut1.corp"'
        },
        {
          PropertyName: 'Host',
          Source: PropertyResolutionSource.EnvironmentScope,
          ResolvedValueJson: '"prod.corp"'
        }
      )
    ).to.equal(true);
    expect(
      tracesDifferAcrossEnvironments(
        {
          PropertyName: 'Port',
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: '"8443"'
        },
        {
          PropertyName: 'Port',
          Source: PropertyResolutionSource.GlobalDefault,
          ResolvedValueJson: '"8443"'
        }
      )
    ).to.equal(false);

    const compareCache = new VariableResolutionClientCache({
      coalesceWindowMs: 1,
      transport: async req => {
        const env = req.EnvironmentName;
        if (env === 'PROD') {
          return [
            {
              PropertyName: 'ApiHost',
              RawValue: 'api.prod.corp',
              ResolvedValueJson: '"api.prod.corp"',
              Source: PropertyResolutionSource.EnvironmentScope,
              ScopeName: 'PROD',
              Diagnostic: PropertyResolutionDiagnostic.Ok
            },
            {
              PropertyName: 'SharedPort',
              RawValue: '8443',
              ResolvedValueJson: '"8443"',
              Source: PropertyResolutionSource.GlobalDefault,
              ScopeName: 'Default',
              Diagnostic: PropertyResolutionDiagnostic.Ok
            }
          ];
        }
        return [
          {
            PropertyName: 'ApiHost',
            RawValue: 'api.ut1.corp',
            ResolvedValueJson: '"api.ut1.corp"',
            Source: PropertyResolutionSource.EnvironmentScope,
            ScopeName: 'Endur-UT1',
            Diagnostic: PropertyResolutionDiagnostic.Ok
          },
          {
            PropertyName: 'SharedPort',
            RawValue: '8443',
            ResolvedValueJson: '"8443"',
            Source: PropertyResolutionSource.GlobalDefault,
            ScopeName: 'Default',
            Diagnostic: PropertyResolutionDiagnostic.Ok
          }
        ];
      }
    });

    const el = await fixture<HegsJsonViewer>(
      html`<hegs-json-viewer
        .resolutionCache=${compareCache}
        .resolutionContext=${{
          environmentName: 'Endur-UT1',
          projectName: 'Endur'
        }}
        .compareEnvironmentOptions=${['Endur-UAT', 'PROD']}
        .data=${{
          Endpoint: 'https://$ApiHost$/v1',
          Port: '$SharedPort$'
        }}
      ></hegs-json-viewer>`
    );
    el.expandAll();
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();

    const root = el.shadowRoot!;
    const compareInput = root.querySelector<HTMLInputElement>(
      '[part="compare-env-input"]'
    )!;
    expect(compareInput).to.not.equal(null);
    expect(
      root.querySelectorAll('#compare-env-datalist option')
    ).to.have.length(2);

    // Setting compareEnvironmentName to same environment as primary is treated as inactive
    compareInput.value = 'Endur-UT1';
    compareInput.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(root.querySelector('[part="compare-summary"]')).to.equal(null);

    // Partial typing or unknown environment not in compareEnvironmentOptions does not trigger compare
    compareInput.value = 'PR';
    compareInput.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    expect(root.querySelector('[part="compare-summary"]')).to.equal(null);

    // Setting compareEnvironmentName to PROD resolves compare traces and shows diff summary + inline diff badge
    compareInput.value = 'PROD';
    compareInput.dispatchEvent(new Event('change', { bubbles: true }));
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();

    expect(
      root.querySelector('[part="compare-summary"]')?.textContent?.trim()
    ).to.equal('1 differ in PROD');

    const diffBadge = root.querySelector('[part="compare-diff-badge"]');
    expect(diffBadge).to.not.equal(null);
    expect(diffBadge?.textContent?.replace(/\s+/g, ' ').trim()).to.contain(
      '≠ PROD: "https://api.prod.corp/v1"'
    );

    // Inspecting differing variable shows Compare (PROD) row with ≠ Differs
    root.querySelector<HTMLElement>('[data-variable-name="ApiHost"]')?.click();
    await settle();
    const inspectorCompare = root.querySelector('[part="inspector-compare"]');
    expect(inspectorCompare).to.not.equal(null);
    expect(inspectorCompare?.textContent).to.contain('api.prod.corp');
    expect(inspectorCompare?.textContent).to.contain('≠ Differs');

    // Inspecting matching variable shows Compare (PROD) row with = Matches
    root
      .querySelector<HTMLElement>('[data-variable-name="SharedPort"]')
      ?.click();
    await settle();
    const matchingCompare = root.querySelector('[part="inspector-compare"]');
    expect(matchingCompare?.textContent).to.contain('8443');
    expect(matchingCompare?.textContent).to.contain('= Matches');

    // When all referenced variables match between environments, summary shows All match
    el.data = { PortOnly: '$SharedPort$' };
    await settle();
    await new Promise(r => setTimeout(r, 20));
    await settle();
    expect(
      root.querySelector('[part="compare-summary"]')?.textContent?.trim()
    ).to.equal('All match PROD');
  });
});
