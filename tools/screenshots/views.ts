import type { Page } from 'playwright-core';
import { DESK } from './fixtures.ts';

/**
 * One screen of the SPA to shoot. Each is taken on a desktop and a phone, light and dark, as
 * `<name>.<viewport>.<theme>.png`.
 */
export interface View {
  name: string;
  /** Where it opens. */
  path: string;
  /** Whether it is shot signed in (a session the fake OIDC provider in api.ts restores); signed out, the API answers 401. */
  signedIn: boolean;
  /** What the fake API answers for this view, over `api` in fixtures.ts: `"GET /api/switches"` → the body. */
  api?: Record<string, unknown>;
  /** Resolves once the view shows what it should. */
  ready: (page: Page) => Promise<unknown>;
}

// The panel once everything is in: the three switch cards, the machines and the desk's log, streaming.
const panel = async (page: Page) => {
  await page.locator('switch-list .card').nth(2).waitFor();
  await page.locator('target-list .prow').first().waitFor();
  await page.locator('log-panel .stream div').first().waitFor();
  await page.locator('log-panel .pill', { hasText: 'streaming' }).waitFor();
};

export const views: View[] = [
  {
    name: 'signed-out',
    path: '/',
    signedIn: false,
    ready: (page) => page.locator('auth-bar [data-login]').waitFor(),
  },
  {
    name: 'panel',
    path: '/',
    signedIn: true,
    ready: panel,
  },
  {
    // Desk KVM asked for input 3 and waiting on its request: no event ends it.
    name: 'switching',
    path: '/',
    signedIn: true,
    api: {
      [`POST /api/switches/${DESK}/requests`]: {
        requestId: 'c3a2e5f4-0000-4000-8000-000000000001',
      },
    },
    ready: async (page) => {
      await panel(page);
      await page
        .locator('switch-list .card', { hasText: 'Desk KVM' })
        .locator('.inbtn')
        .nth(2)
        .click();
      await page.locator('switch-list .inbtn.switching').waitFor();
    },
  },
  {
    name: 'settings',
    path: '/#/settings',
    signedIn: true,
    ready: (page) => page.locator('settings-view .prow').nth(2).waitFor(),
  },
  {
    name: 'add-device',
    path: '/#/add-device',
    signedIn: true,
    ready: (page) => page.locator('add-device form').waitFor(),
  },
  {
    // The setup code and the steps, once the form is sent.
    name: 'add-device-code',
    path: '/#/add-device',
    signedIn: true,
    api: {
      'POST /api/device-setups': {
        id: 'd4c3b2a1-0000-4000-8000-000000000001',
        key: 'office-kvm',
        name: 'Office KVM',
        inputCount: 4,
        readsState: true,
        status: 'waiting',
        expiresAt: '2026-12-08T12:30:00Z',
        device: null,
        attemptsLeft: 3,
        setupCode: 'QA4G9O6K',
        linkHost: 'webkvm-lan.example',
      },
    },
    ready: async (page) => {
      await page.locator('add-device [name="name"]').fill('Office KVM');
      await page.locator('add-device [name="key"]').fill('office-kvm');
      await page.locator('add-device .apply').click();
      await page.locator('add-device .code').waitFor();
    },
  },
];
