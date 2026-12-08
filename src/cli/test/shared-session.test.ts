import { describe, expect, test } from 'bun:test';
import { mkdirSync, mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { fakeFetch, wkvm } from './helpers';

const API = 'https://kvm-beta.example';
const CENTRAL = 'https://auth-beta.ovea.pro/dex';
const jwt = (claims: Record<string, unknown>) =>
  `e30.${Buffer.from(JSON.stringify(claims)).toString('base64url')}.sig`;

/** An instance on the central Dex, and that Dex's token endpoint. */
function central() {
  return fakeFetch((req) => {
    if (req.url === `${API}/api/auth-config`)
      return { body: { authority: CENTRAL, clientId: 'olve-webkvm', scopes: 'openid' } };
    if (req.url === `${CENTRAL}/token`)
      return {
        body: {
          access_token: jwt({
            aud: ['olve-webkvm', 'olve-cli'],
            preferred_username: 'OliverVea',
          }),
          refresh_token: 'rt-2',
          expires_in: 3600,
        },
      };
    if (req.path === '/api/switches') return { body: { items: [] } };
    return { status: 404, body: {} };
  });
}

const session = (home: string) =>
  JSON.parse(readFileSync(join(home, '.olve', 'session.json'), 'utf8'));

function signIn(home: string, audiences: string[]) {
  mkdirSync(join(home, '.olve'), { recursive: true });
  writeFileSync(
    join(home, '.olve', 'session.json'),
    JSON.stringify({
      schema: 1,
      issuers: {
        [CENTRAL]: {
          clientId: 'olve-cli',
          tokenEndpoint: `${CENTRAL}/token`,
          seen: audiences,
          login: {
            refreshToken: 'rt-1',
            scope: `openid profile email groups offline_access ${audiences.map((a) => `audience:server:client_id:${a}`).join(' ')}`,
            audiences,
            user: 'OliverVea',
            flow: 'browser',
            at: '2026-10-28T11:00:00Z',
          },
          tokens: {},
        },
      },
    }),
  );
}

describe('an instance on the central Dex', () => {
  test('wkvm login records it in the profile and the Olve session, and says to run olve login', async () => {
    const home = mkdtempSync(join(tmpdir(), 'wkvm-shared-'));
    const { fetch, requests } = central();

    const out = await wkvm(['login', '--url', API, '--profile', 'beta'], { fetch, home });

    expect(out.code).toBe(1);
    expect(out.stderr).toContain(
      `signs in through the Olve session for ${CENTRAL}, which does not cover it yet. Run \`olve login --issuer ${CENTRAL}\`.`,
    );
    expect(requests.map((r) => r.url)).toEqual([`${API}/api/auth-config`]);
    const profile = JSON.parse(readFileSync(join(home, '.wkvm'), 'utf8')).profiles.beta;
    expect(profile).toEqual({
      apiUrl: API,
      auth: null,
      shared: { issuer: CENTRAL, audience: 'olve-webkvm' },
    });
    expect(session(home).issuers[CENTRAL].seen).toEqual(['olve-webkvm']);
  });

  test('once olve login covers it, commands use a token narrowed to its audience', async () => {
    const home = mkdtempSync(join(tmpdir(), 'wkvm-shared-'));
    const { fetch, requests } = central();
    await wkvm(['login', '--url', API], { fetch, home });
    signIn(home, ['olve-webkvm']);

    const login = await wkvm(['login'], { fetch, home });
    expect(login.code).toBe(0);
    expect(login.stdout).toContain('signed in as OliverVea');

    const check = await wkvm(['login', '--check'], { fetch, home });
    expect(check.code).toBe(0);
    const token = requests.find((r) => r.url === `${CENTRAL}/token`)!;
    expect(new URLSearchParams(String(token.body)).get('scope')).toBe(
      'openid profile email groups offline_access audience:server:client_id:olve-webkvm',
    );
    const call = requests.find((r) => r.path === '/api/switches')!;
    expect(call.headers.get('authorization')).toStartWith('Bearer e30.');
    expect(session(home).issuers[CENTRAL].login.refreshToken).toBe('rt-2');
  });

  test('without a session, a command says to run olve login', async () => {
    const home = mkdtempSync(join(tmpdir(), 'wkvm-shared-'));
    const { fetch } = central();
    await wkvm(['login', '--url', API], { fetch, home });

    const out = await wkvm(['login', '--check'], { fetch, home });

    expect(out.code).toBe(1);
    expect(out.stderr).toContain(
      `Not signed in to ${CENTRAL}. Run \`olve login --issuer ${CENTRAL}\`.`,
    );
  });
});
