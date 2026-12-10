import { vi } from 'vitest';
import type { ReactiveControllerHost } from 'lit';
import { expect, fixture, html } from '../_helpers';
import parserCases from '../fixtures/variable-token-parser-cases.json';
import {
  MAX_VARIABLE_NAME_LENGTH,
  parseVariableTokens,
  validateVariableName
} from '../../src/variable-resolution/variable-token-parser';
import {
  DollarTokenAutocompleteController,
  findDollarTokenSpanAtCaret,
  replaceDollarTokenSpan
} from '../../src/variable-resolution/dollar-token-autocomplete-controller';
import { ArgumentGridModel } from '../../src/variable-resolution/argument-grid-model';
import {
  parseScriptPathValue,
  serializeScriptPathValue
} from '../../src/helpers/generic-scripts';
import {
  sanitizeRequestOverridesForPreview,
  VariableResolutionClientCache
} from '../../src/variable-resolution/variable-resolution-client-cache';
import { PropertyResolutionSource } from '../../src/apis/dorc-api';
import '../../src/components/tag-token-hints';
import type { TagTokenHints } from '../../src/components/tag-token-hints';
import { resolveResourceTagTokens } from '../../src/components/resource-tags';
import { resolveDatabaseTagTokens } from '../../src/components/database-tags';

interface SharedParserCase {
  name: string;
  input: string;
  throwsInCSharp: boolean;
  tokens: Array<{ kind: string; value: string }>;
}

describe('Shared C#/TS variable token parser parity', () => {
  for (const testCase of parserCases as SharedParserCase[]) {
    it(`matches C# parser for case: ${testCase.name}`, () => {
      const tokens = parseVariableTokens(testCase.input, 'standard');
      if (testCase.throwsInCSharp) {
        expect(tokens.some(t => t.kind === 'unclosed-token')).to.equal(true);
      } else {
        // Fold escaped-dollar ('$') into adjacent static segments to match C# PropertyParser output
        const folded: Array<{ kind: string; value: string }> = [];
        for (const t of tokens) {
          const piece =
            t.kind === 'variable'
              ? { kind: 'variable', value: t.variableName }
              : t.kind === 'escaped-dollar'
                ? { kind: 'static', value: '$' }
                : t.kind === 'static'
                  ? { kind: 'static', value: t.value }
                  : { kind: t.kind, value: t.rawText };
          const prev = folded[folded.length - 1];
          if (piece.kind === 'static' && prev?.kind === 'static') {
            prev.value += piece.value;
          } else {
            folded.push(piece);
          }
        }
        expect(folded).to.deep.equal(testCase.tokens);
      }
    });
  }

  it('validates canonical DOrc variable names across all edge cases', () => {
    expect(validateVariableName('')).to.include('Variable Name');
    expect(validateVariableName('   ')).to.include('Variable Name');
    expect(
      validateVariableName('A'.repeat(MAX_VARIABLE_NAME_LENGTH + 1))
    ).to.include(String(MAX_VARIABLE_NAME_LENGTH));
    expect(validateVariableName('Has Space')).to.include('may only contain');
    expect(validateVariableName('Has$Dollar')).to.include('may only contain');
    expect(validateVariableName('Has/Slash')).to.include('may only contain');
    expect(validateVariableName('Line1\nLine2')).to.include('may only contain');

    expect(validateVariableName('A')).to.equal(null);
    expect(validateVariableName('_Valid_Name.v1-beta')).to.equal(null);
    expect(validateVariableName('DbName_I&R_ODS')).to.equal(null);
    expect(validateVariableName('A'.repeat(MAX_VARIABLE_NAME_LENGTH))).to.equal(
      null
    );
  });
});

describe('DollarTokenAutocompleteController', () => {
  const createHost = (): ReactiveControllerHost & { updateCount: number } => ({
    updateCount: 0,
    addController() {
      /* noop */
    },
    removeController() {
      /* noop */
    },
    requestUpdate() {
      this.updateCount++;
    },
    updateComplete: Promise.resolve(true)
  });

  it('finds active dollar token spans and ignores bare $, escaped $$, and invalid characters', () => {
    expect(findDollarTokenSpanAtCaret('$Host', 0)).to.equal(null);
    expect(findDollarTokenSpanAtCaret('$', 1)).to.equal(null);
    expect(findDollarTokenSpanAtCaret('$$Host', 6)).to.equal(null);
    expect(findDollarTokenSpanAtCaret('prefix $Host name', 15)).to.equal(null);
    expect(findDollarTokenSpanAtCaret('no dollar here', 5)).to.equal(null);
    expect(findDollarTokenSpanAtCaret('$ ', 1)).to.equal(null);

    expect(findDollarTokenSpanAtCaret('https://$Ho', 11)).to.deep.equal({
      start: 8,
      end: 11,
      query: 'Ho'
    });
    expect(findDollarTokenSpanAtCaret('https://$Ho$tail', 11)).to.deep.equal({
      start: 8,
      end: 12,
      query: 'Ho'
    });
    expect(
      findDollarTokenSpanAtCaret('https://$HostName$/api', 12)
    ).to.deep.equal({
      start: 8,
      end: 18,
      query: 'Hos'
    });

    expect(
      replaceDollarTokenSpan(
        'https://$Ho$/api',
        { start: 8, end: 12, query: 'Ho' },
        'HostName'
      )
    ).to.deep.equal({
      nextValue: 'https://$HostName$/api',
      nextCaret: 18
    });
  });

  it('requires explicit ArrowDown/ArrowUp before Enter accepts, closes on Tab/Escape, and supports selectAt', () => {
    const host = createHost();
    const controller = new DollarTokenAutocompleteController(host, {
      maxSuggestions: 2,
      listboxId: 'test-listbox'
    });
    controller.hostConnected();
    controller.setCandidates([
      { name: 'MyHost' },
      { name: 'HostName' },
      { name: 'HostPort' }
    ]);

    // Bare $ does not open
    controller.updateFromInput('$', 1);
    expect(controller.open).to.equal(false);
    expect(controller.activeOptionId).to.equal(undefined);

    // No matches closes
    controller.updateFromInput('$NoMatch', 8);
    expect(controller.open).to.equal(false);

    // Matches sorted prefix-first and capped to maxSuggestions
    controller.updateFromInput('https://$Ho', 11);
    expect(controller.open).to.equal(true);
    expect(controller.activeIndex).to.equal(-1);
    expect(controller.activeOptionId).to.equal(undefined);
    expect(controller.suggestions.map(s => s.name)).to.deep.equal([
      'HostName',
      'HostPort'
    ]);

    // Enter without explicit selection must NOT accept
    const accepted: Array<{
      nextValue: string;
      nextCaret: number;
      name: string;
    }> = [];
    const enterNoSelect = new KeyboardEvent('keydown', {
      key: 'Enter',
      cancelable: true
    });
    expect(
      controller.handleKeyDown(enterNoSelect, 'https://$Ho', (v, c, item) =>
        accepted.push({ nextValue: v, nextCaret: c, name: item.name })
      )
    ).to.equal(false);
    expect(accepted).to.have.length(0);

    // ArrowDown cycles through suggestions
    expect(
      controller.handleKeyDown(
        new KeyboardEvent('keydown', { key: 'ArrowDown', cancelable: true }),
        'https://$Ho',
        () => undefined
      )
    ).to.equal(true);
    expect(controller.activeIndex).to.equal(0);
    expect(controller.activeOptionId).to.equal('test-listbox-opt-0');

    // ArrowUp wraps to last item
    expect(
      controller.handleKeyDown(
        new KeyboardEvent('keydown', { key: 'ArrowUp', cancelable: true }),
        'https://$Ho',
        () => undefined
      )
    ).to.equal(true);
    expect(controller.activeIndex).to.equal(1);

    // Unhandled key returns false
    expect(
      controller.handleKeyDown(
        new KeyboardEvent('keydown', { key: 'a', cancelable: true }),
        'https://$Ho',
        () => undefined
      )
    ).to.equal(false);

    // Enter now accepts selected item
    const enterAccept = new KeyboardEvent('keydown', {
      key: 'Enter',
      cancelable: true
    });
    expect(
      controller.handleKeyDown(enterAccept, 'https://$Ho', (v, c, item) =>
        accepted.push({ nextValue: v, nextCaret: c, name: item.name })
      )
    ).to.equal(true);
    expect(accepted).to.deep.equal([
      { nextValue: 'https://$HostPort$', nextCaret: 18, name: 'HostPort' }
    ]);
    expect(controller.open).to.equal(false);

    // Closed controller ignores keydown
    expect(
      controller.handleKeyDown(
        new KeyboardEvent('keydown', { key: 'ArrowDown' }),
        'https://$Ho',
        () => undefined
      )
    ).to.equal(false);

    // Tab closes without accepting
    controller.updateFromInput('https://$Ho', 11);
    expect(
      controller.handleKeyDown(
        new KeyboardEvent('keydown', { key: 'Tab' }),
        'https://$Ho',
        () => undefined
      )
    ).to.equal(false);
    expect(controller.open).to.equal(false);

    // Escape closes
    controller.updateFromInput('https://$Ho', 11);
    expect(
      controller.handleKeyDown(
        new KeyboardEvent('keydown', { key: 'Escape', cancelable: true }),
        'https://$Ho',
        () => undefined
      )
    ).to.equal(true);
    expect(controller.open).to.equal(false);

    // selectAt handles invalid indices and valid click selection
    expect(controller.selectAt(0, 'https://$Ho', () => undefined)).to.equal(
      false
    );
    controller.updateFromInput('https://$Ho', 11);
    expect(controller.selectAt(-1, 'https://$Ho', () => undefined)).to.equal(
      false
    );
    expect(controller.selectAt(99, 'https://$Ho', () => undefined)).to.equal(
      false
    );
    expect(
      controller.selectAt(0, 'https://$Ho', (v, c, item) =>
        accepted.push({ nextValue: v, nextCaret: c, name: item.name })
      )
    ).to.equal(true);
    expect(accepted[1].name).to.equal('HostName');

    // hostDisconnected closes popup
    controller.updateFromInput('https://$Ho', 11);
    controller.hostDisconnected();
    expect(controller.open).to.equal(false);
  });
});

describe('ArgumentGridModel', () => {
  it('preserves typed values, empty objects, multi-key objects, raw entries, and handles edits without data loss', () => {
    const original = [
      { sourcePath: 'C:\\Build' },
      { destinationPath: '${Dest}', extraMeta: 42 },
      {},
      { count: 2 },
      { nested: { flag: true } },
      { nullableVal: null },
      'raw-positional-arg',
      123
    ];
    const model = new ArgumentGridModel(original);

    // Unedited round-trip preserves exact types, nested objects, nulls, and empty objects
    expect(model.toJsonArray()).to.deep.equal(original);

    const rows = model.getRows();
    expect(rows[3].value).to.equal('2');
    expect(rows[4].value).to.equal('{"flag":true}');

    // No-op setRow preserves rawEntry
    model.setRow(3, 'count', '2');
    expect(model.toJsonArray()[3]).to.deep.equal({ count: 2 });

    model.setRow(-1, 'ignored', 'ignored');
    model.setRow(99, 'ignored', 'ignored');
    model.setRow(1, 'destinationPath', '${NewDest}');
    model.addRow('addedKey', 'addedVal');
    model.removeRow(-1);
    model.removeRow(99);
    model.removeRow(2); // removes empty {}

    expect(model.toJsonArray()).to.deep.equal([
      { sourcePath: 'C:\\Build' },
      { destinationPath: '${NewDest}', extraMeta: 42 },
      { count: 2 },
      { nested: { flag: true } },
      { nullableVal: null },
      'raw-positional-arg',
      123,
      { addedKey: 'addedVal' }
    ]);

    // parseScriptPathValue / serializeScriptPathValue preserve typed/nested/empty entries on unedited rows
    const rawJson = JSON.stringify({
      ScriptPath: 'Scripts\\Run.ps1',
      GenericArguments: [
        { Port: 8080 },
        { Config: { retries: 3 } },
        {},
        { Target: 'old' }
      ]
    });
    const parsed = parseScriptPathValue(rawJson);
    expect(parsed.arguments[1].value).to.equal('{"retries":3}');
    expect(
      JSON.parse(
        serializeScriptPathValue(parsed.scriptPath, parsed.arguments, true)
      )
    ).to.deep.equal(JSON.parse(rawJson));
    const edited = [...parsed.arguments];
    edited[3] = { key: 'Target', value: 'new' };
    expect(
      JSON.parse(serializeScriptPathValue(parsed.scriptPath, edited, true))
    ).to.deep.equal({
      ScriptPath: 'Scripts\\Run.ps1',
      GenericArguments: [
        { Port: 8080 },
        { Config: { retries: 3 } },
        {},
        { Target: 'new' }
      ]
    });
  });
});

describe('tag-token-hints', () => {
  it('renders nothing when empty, renders normal and collision chips, and copies tokens on click', async () => {
    const el = await fixture<TagTokenHints>(
      html`<tag-token-hints></tag-token-hints>`
    );
    expect(el.shadowRoot!.querySelector('.hints-container')).to.equal(null);

    el.descriptors = [
      {
        TokenName: 'ServerNames_Web',
        Description: 'Web servers',
        HasCollision: false
      },
      {
        TokenName: 'ServerNames_Web_App',
        HasCollision: true,
        CollisionDiagnostic: 'Multiple tags map to ServerNames_Web_App'
      },
      {
        TokenName: ''
      }
    ];
    await el.updateComplete;

    const chips =
      el.shadowRoot!.querySelectorAll<HTMLButtonElement>('.token-chip');
    expect(chips).to.have.length(2);
    expect(chips[0].textContent?.trim()).to.equal('$ServerNames_Web$');
    expect(chips[0].classList.contains('collision')).to.equal(false);
    expect(chips[1].classList.contains('collision')).to.equal(true);
    expect(chips[1].title).to.include('Multiple tags map');

    const writeTextSpy = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText: writeTextSpy },
      configurable: true
    });
    chips[0].click();
    await Promise.resolve();
    expect(writeTextSpy.mock.calls[0]).to.deep.equal(['$ServerNames_Web$']);

    // Clipboard failure shows error notification gracefully without throwing
    writeTextSpy.mockRejectedValueOnce(new Error('denied'));
    chips[1].click();
    await Promise.resolve();
    expect(writeTextSpy.mock.calls[1]).to.deep.equal(['$ServerNames_Web_App$']);
  });
});

describe('VariableResolutionClientCache enhancements', () => {
  it('blanks sensitive request overrides before preview transport', () => {
    expect(sanitizeRequestOverridesForPreview(undefined)).to.equal(null);
    expect(sanitizeRequestOverridesForPreview([])).to.equal(null);
    expect(
      sanitizeRequestOverridesForPreview([
        {
          PropertyName: 'Secret',
          PropertyValue: 'top-secret',
          IsSensitive: true
        },
        { PropertyName: 'Host', PropertyValue: 'srv01', IsSensitive: false }
      ])
    ).to.deep.equal([
      { PropertyName: 'Secret', PropertyValue: '', IsSensitive: true },
      { PropertyName: 'Host', PropertyValue: 'srv01', IsSensitive: false }
    ]);
  });

  it('deduplicates in-flight requests, supports AbortSignal, and aborts active requests on clear()', async () => {
    let callCount = 0;
    let lastSignal: AbortSignal | undefined;
    let releaseFirst!: () => void;

    const cache = new VariableResolutionClientCache({
      coalesceWindowMs: 5,
      transport: async (req, signal) => {
        callCount++;
        lastSignal = signal;
        await new Promise<void>((resolve, reject) => {
          releaseFirst = resolve;
          signal?.addEventListener('abort', () =>
            reject(new DOMException('Aborted', 'AbortError'))
          );
        });
        return (req.PropertyNames ?? []).map(name => ({
          PropertyName: name,
          Source: PropertyResolutionSource.EnvironmentScope,
          ResolvedValueJson: JSON.stringify(`val:${name}`)
        }));
      }
    });

    // Pre-aborted signal rejects immediately
    const preAborted = new AbortController();
    preAborted.abort();
    let abortedErr: unknown;
    try {
      await cache.resolveVariables(
        { environmentName: 'UT1' },
        ['VarA'],
        preAborted.signal
      );
    } catch (e) {
      abortedErr = e;
    }
    expect((abortedErr as DOMException)?.name).to.equal('AbortError');

    // Start first request and let bucket flush into inFlight
    const p1 = cache.resolveVariables({ environmentName: 'UT1' }, ['VarA']);
    await new Promise(r => setTimeout(r, 20));
    expect(callCount).to.equal(1);

    // Second caller for same variable attaches to inFlight without a new transport call
    const p2 = cache.resolveVariables({ environmentName: 'UT1' }, ['VarA']);
    releaseFirst();
    const [r1, r2] = await Promise.all([p1, p2]);
    expect(callCount).to.equal(1);
    expect(r1.get('VarA')?.ResolvedValueJson).to.equal('"val:VarA"');
    expect(r2.get('VarA')?.ResolvedValueJson).to.equal('"val:VarA"');

    // clear() aborts any active in-flight transport controller
    const p3Result = cache
      .resolveVariables({ environmentName: 'UT1' }, ['VarB'])
      .then(() => undefined)
      .catch((e: unknown) => e);
    await new Promise(r => setTimeout(r, 20));
    expect(callCount).to.equal(2);
    expect(lastSignal?.aborted).to.equal(false);
    cache.clear();
    expect(lastSignal?.aborted).to.equal(true);
    const clearErr = await p3Result;
    expect(clearErr).not.to.equal(undefined);
  });
});

describe('Tag token deduplication vs normalization collisions', () => {
  it('deduplicates case-only repeats while flagging genuine space/underscore collisions', () => {
    const resCaseOnly = resolveResourceTagTokens('ContainerNames_', [
      'web',
      'WEB',
      '  Web  '
    ]);
    expect(resCaseOnly.conflicts).to.deep.equal([]);
    expect(resCaseOnly.tokens).to.deep.equal(['$ContainerNames_web$']);

    const resCollision = resolveResourceTagTokens('ContainerNames_', [
      'A B',
      'A_B',
      'safe'
    ]);
    expect(resCollision.conflicts).to.deep.equal(["'A B' and 'A_B'"]);
    expect(resCollision.tokens).to.deep.equal(['$ContainerNames_safe$']);

    const dbCaseOnly = resolveDatabaseTagTokens(['web', 'WEB']);
    expect(dbCaseOnly.conflicts).to.deep.equal([]);
    expect(dbCaseOnly.tokens).to.deep.equal(['$DbServer_web$', '$DbName_web$']);

    const dbCollision = resolveDatabaseTagTokens(['A B', 'A_B', 'Safe']);
    expect(dbCollision.conflicts).to.deep.equal(["'A B' and 'A_B'"]);
    expect(dbCollision.tokens).to.deep.equal([
      '$DbServer_Safe$',
      '$DbName_Safe$'
    ]);
  });
});
