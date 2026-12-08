import type { BrowserContext, Route } from 'playwright-core';
import { api } from './fixtures.ts';
import type { View } from './views.ts';

// The SPA's OIDC client (src/frontend/src/auth/oidc.ts) restores a session from these keys with a refresh-token
// grant; the provider it asks is faked below, so a signed-in view needs no Dex and no real token.
const ISSUER = 'https://oidc.screenshots.invalid';
const REFRESH_KEY = 'olve-webkvm.oidc.refresh';
const USER_KEY = 'olve-webkvm.oidc.user';
const USER = { sub: 'screenshots', name: 'Screenshot User' };

const unanswered = new Set<string>();

/** The API calls no fixture answered, as `<view>: METHOD /path`. */
export const unansweredCalls = () => [...unanswered].sort();

const json = (route: Route, body: unknown, status = 200) =>
  route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

const base64Url = (value: unknown) =>
  Buffer.from(JSON.stringify(value)).toString('base64url');

/** Answers the SPA's API and OIDC calls in `context` for `view`: nothing reaches a server but its static files. */
export async function fakeApi(context: BrowserContext, view: View) {
  if (view.signedIn) {
    await context.addInitScript(
      ({ refreshKey, userKey, user }) => {
        localStorage.setItem(refreshKey, 'screenshots');
        localStorage.setItem(userKey, user);
      },
      { refreshKey: REFRESH_KEY, userKey: USER_KEY, user: JSON.stringify(USER) },
    );
  }

  await context.route(`${ISSUER}/**`, (route) => {
    switch (new URL(route.request().url()).pathname) {
      case '/.well-known/openid-configuration':
        return json(route, {
          issuer: ISSUER,
          authorization_endpoint: `${ISSUER}/auth`,
          token_endpoint: `${ISSUER}/token`,
        });
      case '/token':
        return json(route, {
          access_token: 'screenshots',
          token_type: 'Bearer',
          expires_in: 3600,
          refresh_token: 'screenshots',
          id_token: `${base64Url({ alg: 'none' })}.${base64Url(USER)}.`,
        });
      default:
        return json(route, {}, 404);
    }
  });

  const answers: Record<string, unknown> = {
    'GET /api/auth-config': {
      authority: ISSUER,
      clientId: 'olve-webkvm',
      scopes: 'openid profile email offline_access',
    },
    ...api,
    ...view.api,
  };
  await context.route('**/api/**', (route) => {
    const request = route.request();
    const call = `${request.method()} ${new URL(request.url()).pathname}`;
    if (call === 'GET /api/events') {
      // hello, then the stream ends; the retry keeps an EventSource from coming back while the view is shot.
      return route.fulfill({
        status: 200,
        contentType: 'text/event-stream',
        body: `retry: 3600000\nevent: hello\nid: 1-0\ndata: ${JSON.stringify({ type: 'hello', epoch: '1' })}\n\n`,
      });
    }
    if (call in answers) return json(route, answers[call]);
    unanswered.add(`${view.name}: ${call}`);
    return json(
      route,
      [{ message: `The screenshots' fake API has no answer for ${call}.` }],
      404,
    );
  });
}
