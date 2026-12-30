import { expect, fixture, html } from '../_helpers';
import '../../src/components/environment-tabs/env-control-center.js';
import type { EnvControlCenter } from '../../src/components/environment-tabs/env-control-center.js';

async function deletingEnvironment(): Promise<EnvControlCenter> {
  const el = await fixture<EnvControlCenter>(
    html`<env-control-center></env-control-center>`
  );

  (el as unknown as { isAdmin: boolean }).isAdmin = true;
  (el as unknown as { isEnvOwner: boolean }).isEnvOwner = true;
  (el as unknown as { environment: unknown }).environment = {
    EnvironmentName: 'Endur DV 14'
  };
  (el as unknown as { isDeletingEnvironment: boolean }).isDeletingEnvironment =
    true;
  await el.updateComplete;

  return el;
}

describe('EnvControlCenter delete status', () => {
  it('does not check ownership until the environment name is available', async () => {
    const el = await fixture<EnvControlCenter>(
      html`<env-control-center></env-control-center>`
    );
    let ownershipChecks = 0;
    el.isEnvironmentOwner = () => {
      ownershipChecks += 1;
    };

    el.notifyEnvironmentReady();
    expect(ownershipChecks).to.equal(0);

    el.environment = { EnvironmentName: 'ADS IT 01' };
    await el.updateComplete;
    expect(ownershipChecks).to.equal(1);
  });

  it('keeps the control-center icon aligned with its summary text', async () => {
    const el = await fixture<EnvControlCenter>(
      html`<env-control-center></env-control-center>`
    );

    const summaryLayout = el.shadowRoot!.querySelector(
      '.control-center-summary'
    ) as HTMLElement | null;

    expect(summaryLayout).to.not.equal(null);
    const summaryStyle = getComputedStyle(summaryLayout!);
    expect(summaryStyle.display).to.equal('inline-flex');
    expect(summaryStyle.alignItems).to.equal('center');
    expect(summaryStyle.whiteSpace).to.equal('nowrap');
  });

  it('shows delete in progress state on delete button', async () => {
    const el = await deletingEnvironment();

    const deleteButton = el.shadowRoot!.querySelector(
      'vaadin-button'
    ) as HTMLElement | null;

    expect(deleteButton).to.not.equal(null);
    if (!deleteButton) {
      throw new Error('Delete button was not rendered');
    }
    expect(deleteButton.hasAttribute('disabled')).to.equal(true);
    expect(deleteButton.textContent).to.include('Deleting Environment...');
  });

  it('shows a spinner while the delete is in flight', async () => {
    const el = await deletingEnvironment();

    const spinner = el.shadowRoot!.querySelector('dorc-spinner');

    expect(spinner).to.not.equal(null);
    expect(spinner!.hasAttribute('hidden')).to.equal(false);
  });

  it('names the environment being deleted and warns the delete is slow', async () => {
    const el = await deletingEnvironment();

    const progress = el.shadowRoot!.querySelector('.delete-progress');

    expect(progress).to.not.equal(null);
    expect(progress!.textContent).to.include('Endur DV 14');
    expect(progress!.textContent).to.include('leave this page open');
  });

  it('hides the in progress state once the delete finishes', async () => {
    const el = await deletingEnvironment();

    (
      el as unknown as { isDeletingEnvironment: boolean }
    ).isDeletingEnvironment = false;
    await el.updateComplete;

    expect(
      el.shadowRoot!.querySelector('dorc-spinner')!.hasAttribute('hidden')
    ).to.equal(true);
    expect(el.shadowRoot!.querySelector('.delete-progress')).to.equal(null);
  });

  it('includes plain-string error-alert results in the error notification message', async () => {
    const el = await fixture<EnvControlCenter>(
      html`<env-control-center></env-control-center>`
    );
    await el.updateComplete;

    const mlpDialog = el.shadowRoot!.querySelector(
      '#make-like-prod-dialog'
    ) as HTMLElement;
    mlpDialog.dispatchEvent(
      new CustomEvent('error-alert', {
        detail: {
          description: 'Unable to queue Bundle Request:',
          result:
            "Only an Owner of environment 'Endur DV 10' (current owner: Jane Doe) or a DOrc Admin can queue a Bundle Request."
        },
        bubbles: true,
        composed: true
      })
    );

    const notification = el.shadowRoot!.querySelector('error-notification');
    expect(notification).to.not.equal(null);
    expect(notification!.getAttribute('errorMessage')).to.equal(
      "Unable to queue Bundle Request: Only an Owner of environment 'Endur DV 10' (current owner: Jane Doe) or a DOrc Admin can queue a Bundle Request."
    );
  });

  it('disables raw Delete Environment button for active ephemeral environments and enables it when TornDown or for Admin on TeardownFailed', async () => {
    const el = await fixture<EnvControlCenter>(
      html`<env-control-center></env-control-center>`
    );
    (el as unknown as { isAdmin: boolean }).isAdmin = true;
    (el as unknown as { isEnvOwner: boolean }).isEnvOwner = true;
    (el as unknown as { environment: unknown }).environment = {
      EnvironmentName: 'traveler-ephemeral-eph-1234',
      IsEphemeral: true,
      EphemeralState: 'Ready'
    };
    await el.updateComplete;

    const deleteButton = el.shadowRoot!.querySelector(
      'vaadin-button'
    ) as HTMLElement | null;
    expect(deleteButton).to.not.equal(null);
    expect(deleteButton!.hasAttribute('disabled')).to.equal(true);
    expect(deleteButton!.getAttribute('title')).to.include('Tear Down Now');
    expect(
      el.shadowRoot!.querySelector('.ephemeral-delete-hint')?.textContent
    ).to.include('Tear Down Now');

    (el as unknown as { environment: unknown }).environment = {
      EnvironmentName: 'traveler-ephemeral-eph-1234',
      IsEphemeral: true,
      EphemeralState: 'TeardownFailed'
    };
    await el.updateComplete;
    expect(deleteButton!.hasAttribute('disabled')).to.equal(true);
    expect(
      el.shadowRoot!.querySelector('.ephemeral-delete-hint')?.textContent
    ).to.include('Tear Down Now');

    (el as unknown as { environment: unknown }).environment = {
      EnvironmentName: 'traveler-ephemeral-eph-1234',
      IsEphemeral: true,
      EphemeralState: 'TornDown'
    };
    await el.updateComplete;
    expect(deleteButton!.hasAttribute('disabled')).to.equal(false);
    expect(deleteButton!.getAttribute('title')).to.equal(
      'Delete Environment & Properties'
    );
  });
});
