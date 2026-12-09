import type { Page } from 'playwright-core';
import { api, DESK } from './fixtures.ts';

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

// The fixtures with Desk KVM's active input (Laptop) at 4:2:0 over TMDS where Laptop expects 4:4:4 over FRL.
function degraded(): Record<string, unknown> {
  const hint = 'Replug the HDMI cable at the PC.';
  const check = {
    switchId: DESK,
    input: 2,
    machineId: 'a1e0c3d2-0000-4000-8000-000000000001',
    status: 'degraded',
    mismatches: [
      {
        field: 'colorFormat',
        expected: '4:4:4',
        actual: '4:2:0',
        reason: '4:2:0 instead of 4:4:4',
        hint,
      },
      {
        field: 'link',
        expected: 'FRL',
        actual: 'TMDS',
        reason: 'TMDS instead of FRL',
        hint,
      },
      {
        field: 'dsc',
        expected: 'DSC',
        actual: 'no DSC',
        reason: 'no DSC instead of DSC',
        hint,
      },
    ],
  };
  type Signal = Record<string, unknown>;
  type Input = { input: number; signal: Signal };
  type Switch = { id: string; inputs: Input[]; outputSignal: Signal };
  type Machine = { id: string; signalChecks: unknown[] };
  const switches = (api['GET /api/switches'] as Switch[]).map((s) =>
    s.id !== DESK
      ? s
      : {
          ...s,
          inputs: s.inputs.map((i) =>
            i.input === 2
              ? { ...i, signal: { ...i.signal, link: 'tmds', frlRate: null, dsc: false } }
              : i,
          ),
          outputSignal: {
            ...s.outputSignal,
            colorFormat: 'ycbcr420',
            link: 'tmds',
            frlRate: null,
          },
          signalCheck: check,
        },
  );
  const machines = (api['GET /api/machines'] as Machine[]).map((m) =>
    m.id === check.machineId ? { ...m, signalChecks: [check] } : m,
  );
  return { 'GET /api/switches': switches, 'GET /api/machines': machines };
}

// The fixtures with Desk KVM changed by `change`.
function desk(
  change: (s: Record<string, unknown>) => Record<string, unknown>,
): Record<string, unknown> {
  type Switch = { id: string } & Record<string, unknown>;
  return {
    'GET /api/switches': (api['GET /api/switches'] as Switch[]).map((s) =>
      s.id === DESK ? change(s) : s,
    ),
  };
}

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
    // Laptop's signal on Desk KVM fell back, as fortress's did on 2026-12-09: the warning on the switch and the machine.
    name: 'signal-degraded',
    path: '/',
    signedIn: true,
    api: degraded(),
    ready: async (page) => {
      await panel(page);
      await page.locator('switch-list .mis').waitFor();
    },
  },
  {
    // Desk KVM's output can't train its link to the monitor, as test-kvm's couldn't on 2026-12-09.
    name: 'output-failing',
    path: '/',
    signedIn: true,
    api: desk((s) => ({
      ...s,
      output: 'failing',
      outputFailure: {
        reason: "Can't reach the monitor",
        hint: 'Power-cycle the monitor or replug its HDMI.',
      },
    })),
    ready: async (page) => {
      await panel(page);
      await page.locator('switch-list .sig.out').waitFor();
    },
  },
  {
    // Desk KVM's active input (Laptop) sleeps: no video, and Workstation too.
    name: 'no-video',
    path: '/',
    signedIn: true,
    api: desk((s) => ({
      ...s,
      inputs: (s.inputs as Record<string, unknown>[]).map((i) =>
        i.input === 1 || i.input === 2
          ? {
              ...i,
              source: 'noVideo',
              signal: { ...(i.signal as object), link: null, frlRate: null, dsc: null },
            }
          : i,
      ),
      outputSignal: {
        ...(s.outputSignal as object),
        vic: null,
        resolution: null,
        refreshHz: null,
        colorFormat: null,
        colorDepth: null,
        link: null,
        frlRate: null,
      },
    })),
    ready: async (page) => {
      await panel(page);
      await page.locator('switch-list .inbtn.novideo').first().waitFor();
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
