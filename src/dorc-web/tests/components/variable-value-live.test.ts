import { expect, settle } from '../_helpers';
import { of, throwError } from 'rxjs';
import { vi } from 'vitest';
import '../../src/components/grid-button-groups/variable-value-controls';
import { PropertyValuesApi } from '../../src/apis/dorc-api';

// `variable-value-controls` is the editable Value cell of three grids (the
// Variables page, the environment Variables tab, and the value lookup). Its
// `.value` binding had no `live()`, so Lit dirty-checked against the value it
// last committed and skipped the write when the model had not changed — leaving
// whatever the DOM happened to hold. Under the directives a cell is reused
// across rows, so that stale text belongs to the previous variable.
//
// Scope note: this covers the recycling half only. There is a second, older
// defect in this component — `@value-changed` writes every keystroke straight
// into the grid item, and `_cancelClick` does not restore it — so an abandoned
// edit leaves the item mutated client-side. Both of those lines are byte
// identical at the merge base, so they are pre-existing and out of scope here;
// `live()` cannot help, because the model and the DOM genuinely agree by then.

type Control = HTMLElement & {
  value: { Id?: number; Value?: string };
  editing: boolean;
};

const fieldIn = (el: Control) =>
  el.shadowRoot?.querySelector('vaadin-text-field') as HTMLElement & {
    value: string;
  };

describe('variable value cell', () => {
  let el: Control;

  beforeEach(async () => {
    el = document.createElement('variable-value-controls') as Control;
    el.value = { Id: 1, Value: 'orig' };
    el.editing = true;
    document.body.appendChild(el);
    await settle();
  });

  afterEach(() => el.remove());

  it('shows the new row when the cell is recycled onto an equal value', async () => {
    // The DOM diverges without Lit knowing — the shape a half-typed cell is in
    // when the grid scrolls.
    fieldIn(el).value = 'scribble';
    await settle();

    // Recycled onto a different variable whose stored value equals the one this
    // cell started with, so Lit's committed value is unchanged.
    el.value = { Id: 2, Value: 'orig' };
    await settle();

    expect(fieldIn(el).value, 'shows the new row, not the leftover').to.equal(
      'orig'
    );
  });

  it('re-applies the stored value when the model is restored', async () => {
    fieldIn(el).value = 'scribble';
    await settle();

    // A caller that does restore the model — which is what the recycling path
    // does — must repaint the field.
    el.value = { Id: 1, Value: 'orig' };
    await settle();

    expect(fieldIn(el).value).to.equal('orig');
  });

  it('inspects Where Used references, surfaces IsIncomplete decryption warnings, and converts/escapes inline dollar syntax', async () => {
    const whereUsedSpy = vi.spyOn(
      PropertyValuesApi.prototype,
      'propertyValuesWhereUsedGet'
    );

    const ctrl = document.createElement('variable-value-controls') as any;
    ctrl.value = {
      Id: 101,
      Value: '${My_Token}',
      UserEditable: true,
      Property: { Name: 'BaseHost', Secure: false, IsArray: false }
    };
    ctrl.editing = true;
    document.body.appendChild(ctrl);
    await settle();

    // 1. Brace syntax conversion button ("Use $Variable$")
    const convertBtn = ctrl.shadowRoot?.querySelector(
      'vaadin-button[aria-label="Convert to $Variable$"]'
    ) as HTMLElement | null;
    expect(convertBtn).not.to.equal(null);
    convertBtn!.click();
    await settle();
    expect(ctrl.value.Value).to.equal('$My_Token$');

    // 2. Unclosed dollar escape button ("Escape $ → $$")
    ctrl.value = {
      ...ctrl.value,
      Value: '\\\\$BaseHost$\\E$\\Apps'
    };
    await settle();
    const escapeBtn = ctrl.shadowRoot?.querySelector(
      'vaadin-button[aria-label="Escape literal $ as $$"]'
    ) as HTMLElement | null;
    expect(escapeBtn).not.to.equal(null);
    escapeBtn!.click();
    await settle();
    expect(ctrl.value.Value).to.equal('\\\\$BaseHost$\\E$$\\Apps');

    // 3. Where Used with dependents + IsIncomplete = true
    whereUsedSpy.mockReturnValueOnce(
      of([
        {
          PropertyName: 'ConsumerUrl',
          Scope: 'Endur-UT1',
          PropertyValueFilter: 'Endur-UT1',
          RawValueSnippet: 'https://$BaseHost$/api',
          IsIncomplete: true
        }
      ]) as any
    );

    const whereUsedBtn = ctrl.shadowRoot?.querySelector(
      '#where-used'
    ) as HTMLElement;
    expect(whereUsedBtn).not.to.equal(null);
    whereUsedBtn.click();
    await settle();

    let badge = ctrl.shadowRoot?.querySelector(
      '.where-used-badge'
    ) as HTMLElement | null;
    expect(badge).not.to.equal(null);
    expect(badge!.classList.contains('has-dependents')).to.equal(true);
    expect(badge!.textContent).to.contain(
      'Used by 1: $ConsumerUrl$ (Endur-UT1) (incomplete: some secure values could not be decrypted)'
    );
    expect(badge!.getAttribute('title')).to.contain(
      '(incomplete: some secure values could not be decrypted)'
    );

    // Clicking Where Used again toggles the badge closed
    whereUsedBtn.click();
    await settle();
    expect(ctrl.shadowRoot?.querySelector('.where-used-badge')).to.equal(null);

    // 4. Where Used with zero valid dependents + IsIncomplete = true (sentinel entry)
    whereUsedSpy.mockReturnValueOnce(
      of([
        {
          IsIncomplete: true
        }
      ]) as any
    );
    whereUsedBtn.click();
    await settle();
    badge = ctrl.shadowRoot?.querySelector(
      '.where-used-badge'
    ) as HTMLElement | null;
    expect(badge).not.to.equal(null);
    expect(badge!.classList.contains('has-dependents')).to.equal(false);
    expect(badge!.textContent).to.equal(
      'No other variables reference $BaseHost$ (incomplete: some secure values could not be decrypted)'
    );

    // 5. Changing row resets Where Used state; error path clears loading cleanly
    ctrl.value = {
      Id: 102,
      Value: 'plain',
      UserEditable: true,
      Property: { Name: 'OtherVar', Secure: false, IsArray: false }
    };
    await settle();
    expect(ctrl.shadowRoot?.querySelector('.where-used-badge')).to.equal(null);

    whereUsedSpy.mockReturnValueOnce(
      throwError(() => new Error('WhereUsed endpoint unavailable'))
    );
    const otherWhereUsedBtn = ctrl.shadowRoot?.querySelector(
      '#where-used'
    ) as HTMLElement;
    otherWhereUsedBtn.click();
    await settle();
    expect(ctrl.shadowRoot?.querySelector('.where-used-badge')).to.equal(null);

    whereUsedSpy.mockRestore();
    ctrl.remove();
  });
});
