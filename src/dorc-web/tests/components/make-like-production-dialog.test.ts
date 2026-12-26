import { Observable, of, throwError } from 'rxjs';
import { vi } from 'vitest';
import { expect, fixture, html } from '../_helpers';
import {
  MakeLikeProdApi,
  PropertiesApi,
  PropertyApiModel
} from '../../src/apis/dorc-api/index.js';
import '../../src/components/make-like-production-dialog.js';
import '../../src/components/make-like-production.js';
import type { MakeLikeProductionDialog } from '../../src/components/make-like-production-dialog.js';
import type { MakeLikeProduction } from '../../src/components/make-like-production.js';
import {
  computeResolutionContextKey,
  sanitizeRequestOverridesForPreview
} from '../../src/variable-resolution/variable-resolution-client-cache';

describe('MakeLikeProductionDialog reset', () => {
  beforeEach(() => {
    const propertiesApi = PropertiesApi.prototype as unknown as {
      propertiesGet: () => Observable<PropertyApiModel[]>;
    };
    vi.spyOn(propertiesApi, 'propertiesGet').mockReturnValue(of([]));
  });

  afterEach(() => {
    vi.restoreAllMocks();
  });

  it('clears queued request state when closed', async () => {
    const el = await fixture<MakeLikeProductionDialog>(
      html`<make-like-production-dialog></make-like-production-dialog>`
    );
    el.Open();
    await el.updateComplete;
    const openedResetVersion = (el as unknown as { formResetVersion: number })
      .formResetVersion;

    el.bundleChanged('Bundle A');
    el.backupChanged('Backup A');
    el.variableAdded({
      PropertyName: 'Property A',
      PropertyValue: 'Value A'
    });

    expect((el as unknown as { canSubmit: boolean }).canSubmit).to.equal(true);

    el.closeDialog();

    expect((el as unknown as { canSubmit: boolean }).canSubmit).to.equal(false);
    expect(el.variableOverrides).to.deep.equal([]);
    expect(
      (el as unknown as { formResetVersion: number }).formResetVersion
    ).to.equal(openedResetVersion + 1);
  });

  it('clears the visible form values', async () => {
    const el = await fixture<MakeLikeProduction>(
      html`<make-like-production></make-like-production>`
    );
    const state = el as unknown as {
      selectedBundleName: string;
      selectedDataBackup: string;
      variableName: string;
      variableValue: string;
    };
    state.selectedBundleName = 'Bundle A';
    state.selectedDataBackup = 'Backup A';
    state.variableName = 'Property A';
    state.variableValue = 'Value A';
    el.variableOverrides = [
      { PropertyName: 'Property A', PropertyValue: 'Value A' }
    ];
    await el.updateComplete;

    el.resetVersion = 1;
    await el.updateComplete;

    const comboBoxes = el.shadowRoot!.querySelectorAll('vaadin-combo-box');
    const variableValue = el.shadowRoot!.querySelector('vaadin-text-field');
    expect(Array.from(comboBoxes).every(combo => combo.value === '')).to.equal(
      true
    );
    expect(variableValue!.value).to.equal('');
    expect(el.variableOverrides).to.deep.equal([]);
  });

  it('resets when the dialog is dismissed externally', async () => {
    const el = await fixture<MakeLikeProductionDialog>(
      html`<make-like-production-dialog></make-like-production-dialog>`
    );
    el.Open();
    await el.updateComplete;
    el.bundleChanged('Bundle A');
    el.backupChanged('Backup A');

    const dialog = el.shadowRoot!.querySelector('vaadin-dialog')!;
    dialog.dispatchEvent(
      new CustomEvent('opened-changed', { detail: { value: false } })
    );
    await el.updateComplete;

    expect((el as unknown as { canSubmit: boolean }).canSubmit).to.equal(false);
  });

  it('places the Make Like Production mascot centered in the right-hand whitespace pane', async () => {
    const el = await fixture<MakeLikeProduction>(
      html`<make-like-production></make-like-production>`
    );
    await el.updateComplete;

    const layout = el.shadowRoot!.querySelector(
      '.mlp-layout'
    ) as HTMLElement | null;
    const formCol = el.shadowRoot!.querySelector(
      '.mlp-form-column'
    ) as HTMLElement | null;
    const mascotPane = el.shadowRoot!.querySelector(
      '.mlp-mascot-pane'
    ) as HTMLElement | null;
    const mascotImg = el.shadowRoot!.querySelector(
      '.mlp-mascot'
    ) as HTMLImageElement | null;

    expect(layout).to.not.be.null;
    expect(formCol).to.not.be.null;
    expect(mascotPane).to.not.be.null;
    expect(mascotImg).to.not.be.null;
    expect(layout!.children[0]).to.equal(formCol);
    expect(layout!.children[1]).to.equal(mascotPane);
    expect(getComputedStyle(mascotPane!).justifyContent).to.equal('center');
    expect(getComputedStyle(mascotPane!).alignItems).to.equal('center');
  });

  it('dispatches error-alert with the API 403 message when queuing a bundle fails', async () => {
    const mlpApi = MakeLikeProdApi.prototype as unknown as {
      makeLikeProdPut: () => Observable<string>;
    };
    vi.spyOn(mlpApi, 'makeLikeProdPut').mockReturnValue(
      throwError(() => ({
        status: 403,
        response:
          "Only an Owner of environment 'Endur DV 10' (current owner: Jane Doe) or a DOrc Admin can queue a Bundle Request."
      }))
    );

    const el = await fixture<MakeLikeProductionDialog>(
      html`<make-like-production-dialog
        .targetEnv=${'Endur DV 10'}
      ></make-like-production-dialog>`
    );
    el.Open();
    await el.updateComplete;
    el.bundleChanged('EndurMLPMini');
    el.backupChanged('Live Snap');

    let capturedDetail: { description: string; result: string } | undefined;
    el.addEventListener('error-alert', (ev: Event) => {
      capturedDetail = (
        ev as CustomEvent<{ description: string; result: string }>
      ).detail;
    });

    el.makeLikeProd();

    expect(capturedDetail).to.not.be.undefined;
    expect(capturedDetail!.description).to.equal(
      'Unable to queue Bundle Request:'
    );
    expect(capturedDetail!.result).to.equal(
      "Only an Owner of environment 'Endur DV 10' (current owner: Jane Doe) or a DOrc Admin can queue a Bundle Request."
    );
  });

  it('supports $Token$ and fn: IntelliSense and dollar lint helper in MakeLikeProduction overrides', async () => {
    const el = await fixture<MakeLikeProduction>(
      html`<make-like-production
        .targetEnv=${'Endur DV 10'}
      ></make-like-production>`
    );
    (el as any).variables = [
      { Id: 1, Name: 'DbName_Core', Secure: false, IsArray: false },
      { Id: 2, Name: 'OverrideTargetDb', Secure: false, IsArray: false }
    ];
    el.variableValueScopeOptions = [
      { ValueOption: '$DbName_Core$', SampleResolvedValue: 'ENDUR_DV10_DB' }
    ];
    (el as any).variableName = 'OverrideTargetDb';
    await el.updateComplete;

    const valInput = el.shadowRoot!.querySelector(
      '#override-variable-value'
    ) as any;
    expect(valInput).to.not.equal(null);

    // Open $Token$ IntelliSense and select via Enter
    valInput.value = '$DbName';
    valInput.dispatchEvent(
      new CustomEvent('input', { detail: {}, bubbles: true })
    );
    await el.updateComplete;

    expect(
      el.shadowRoot!.querySelector('.token-intellisense-popover')
    ).to.not.equal(null);
    valInput.dispatchEvent(
      new KeyboardEvent('keydown', {
        key: 'ArrowDown',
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
    expect((el as any).variableValue).to.equal('$DbName_Core$');

    // Unclosed dollar lint helper escapes E$ to E$$
    valInput.value = '\\\\$DbName_Core$\\E$\\Backups';
    (el as any).variableValue = '\\\\$DbName_Core$\\E$\\Backups';
    await el.updateComplete;
    const escapeBtn = el.shadowRoot!.querySelector(
      '.dollar-lint-btn'
    ) as HTMLElement | null;
    expect(escapeBtn).to.not.equal(null);
    escapeBtn!.click();
    await el.updateComplete;
    expect((el as any).variableValue).to.equal(
      '\\\\$DbName_Core$\\E$$\\Backups'
    );

    // AddOverrideVariable
    (el as any).AddOverrideVariable();
    await el.updateComplete;
    expect(el.variableOverrides).to.deep.equal([
      {
        PropertyName: 'OverrideTargetDb',
        PropertyValue: '\\\\$DbName_Core$\\E$$\\Backups',
        IsSensitive: false
      }
    ]);
  });

  it('propagates Secure metadata into IsSensitive when adding overrides so preview and cache keys redact secrets', async () => {
    const dialog = await fixture<MakeLikeProductionDialog>(
      html`<make-like-production-dialog
        .targetEnv=${'Endur DV 10'}
      ></make-like-production-dialog>`
    );
    const el = await fixture<MakeLikeProduction>(
      html`<make-like-production
        .targetEnv=${'Endur DV 10'}
        .dialog=${dialog}
      ></make-like-production>`
    );
    (el as any).variables = [
      { Id: 1, Name: 'RestorePassword', Secure: true, IsArray: false },
      { Id: 2, Name: 'OverrideTargetDb', Secure: false, IsArray: false }
    ];

    (el as any).variableName = 'RestorePassword';
    (el as any).variableValue = 'TopSecretMlpValue!';
    (el as any).AddOverrideVariable();

    (el as any).variableName = 'OverrideTargetDb';
    (el as any).variableValue = '$DbName_Core$';
    (el as any).AddOverrideVariable();
    await el.updateComplete;

    const expectedOverrides = [
      {
        PropertyName: 'RestorePassword',
        PropertyValue: 'TopSecretMlpValue!',
        IsSensitive: true
      },
      {
        PropertyName: 'OverrideTargetDb',
        PropertyValue: '$DbName_Core$',
        IsSensitive: false
      }
    ];
    expect(el.variableOverrides).to.deep.equal(expectedOverrides);
    expect(dialog.variableOverrides).to.deep.equal(expectedOverrides);

    const sanitized = sanitizeRequestOverridesForPreview(el.variableOverrides);
    expect(sanitized).to.deep.equal([
      {
        PropertyName: 'RestorePassword',
        PropertyValue: '',
        IsSensitive: true
      },
      {
        PropertyName: 'OverrideTargetDb',
        PropertyValue: '$DbName_Core$',
        IsSensitive: false
      }
    ]);

    const cacheKey = computeResolutionContextKey({
      environmentName: 'Endur DV 10',
      requestOverrides: el.variableOverrides
    });
    expect(cacheKey).to.not.include('TopSecretMlpValue!');
    expect(cacheKey).to.include('[REDACTED]');
  });
});
