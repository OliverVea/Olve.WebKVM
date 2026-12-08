import type { Page } from 'playwright-core';

/**
 * One screen of the SPA to shoot. Each is taken on a desktop and a phone, light and dark, as
 * `<name>.<viewport>.<theme>.png`: Olve.Regression keys its baselines on that name, so renaming a view starts a new
 * baseline.
 */
export interface View {
  name: string;
  /** Where it opens. */
  path: string;
  /** Whether it is shot signed in (a session the fake OIDC provider in api.ts restores). */
  signedIn: boolean;
  /** What the fake API answers for this view, over `api` in fixtures.ts: `"GET /api/switches"` → the body. */
  api?: Record<string, unknown>;
  /** Resolves once the view shows what it should. */
  ready: (page: Page) => Promise<unknown>;
}

export const views: View[] = [
  {
    name: 'signed-out',
    path: '/',
    signedIn: false,
    ready: (page) => page.locator('#login').waitFor(),
  },
  {
    name: 'signed-in',
    path: '/',
    signedIn: true,
    ready: (page) => page.locator('#logout').waitFor(),
  },
];
