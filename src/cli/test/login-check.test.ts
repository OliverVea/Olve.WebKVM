import { describe, expect, test } from 'bun:test';
import { mkdtempSync, readFileSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { userOf } from '../src/commands/login';
import { fakeFetch, wkvm } from './helpers';

const API = 'https://wkvm.example';
const ID = 'https://id.example';

const jwt = (claims: Record<string, unknown>) =>
  ['{"alg":"none"}', JSON.stringify(claims), 'sig']
    .map((part, i) => (i < 2 ? Buffer.from(part).toString('base64url') : part))
    .join('.');

/** The instance: the switch list answers `status` to the tokens in `accepted`, 401 to any other. */
function server(accepted: string[], status = 200) {
  return fakeFetch((req) => {
    if (req.path === '/api/switches') {
      const bearer = req.headers.get('authorization')?.replace('Bearer ', '');
      return bearer && accepted.includes(bearer)
        ? { status, body: [] }
        : { status: 401, body: {} };
    }
    if (req.url === `${ID}/token`)
      return {
        body: { access_token: accepted[0], refresh_token: 'refresh-2', expires_in: 3600 },
      };
    return { status: 404, body: {} };
  });
}

describe('wkvm login --check', () => {
  test('a working login prints the user from its claims and the instance, exit 0', async () => {
    const token = jwt({
      sub: 'Cg1',
      preferred_username: 'octocat',
      email: 'o@example.com',
    });
    const { fetch, requests } = server([token]);
    const out = await wkvm(['login', '--check', '--url', API], {
      fetch,
      env: { WKVM_TOKEN: token },
    });
    expect(out.code).toBe(0);
    expect(out.stdout).toBe(`Logged in to ${API} as octocat.\n`);
    expect(requests.map((r) => `${r.method} ${r.path}`)).toEqual(['GET /api/switches']);
  });

  test('--json prints { ok, user, instance }', async () => {
    const token = jwt({ sub: 'Cg1', name: 'Octo Cat' });
    const ok = await wkvm(['login', '--check', '--url', API, '--json'], {
      fetch: server([token]).fetch,
      env: { WKVM_TOKEN: token },
    });
    expect(ok.code).toBe(0);
    expect(JSON.parse(ok.stdout)).toEqual({ ok: true, user: 'Octo Cat', instance: API });

    const refused = await wkvm(['login', '--check', '--url', API, '--json'], {
      fetch: server([]).fetch,
      env: { WKVM_TOKEN: token },
    });
    expect(refused.code).toBe(1);
    expect(JSON.parse(refused.stdout)).toEqual({ ok: false, user: null, instance: API });
  });

  test('a machine token has no claims: it is named by where it came from', async () => {
    const token = 'olve-webkvm_abc';
    const out = await wkvm(['login', '--check', '--url', API], {
      fetch: server([token]).fetch,
      env: { WKVM_TOKEN: token },
    });
    expect(out.code).toBe(0);
    expect(out.stdout).toBe(`Logged in to ${API} as a machine token (WKVM_TOKEN).\n`);
  });

  test('a token the server refuses exits 1 and says to run wkvm login, for the profile', async () => {
    const out = await wkvm(['login', '--check', '--url', API, '--profile', 'beta'], {
      fetch: server([]).fetch,
      env: { WKVM_TOKEN: 'olve-webkvm_old' },
    });
    expect(out.code).toBe(1);
    expect(out.stdout).toBe('');
    expect(out.stderr).toContain(
      `${API} does not accept the login (401). Run \`wkvm login --profile beta\`.`,
    );
  });

  test('an account off the allow list is not logged in either (403)', async () => {
    const out = await wkvm(['login', '--check', '--url', API], {
      fetch: server(['t'], 403).fetch,
      env: { WKVM_TOKEN: 't' },
    });
    expect(out.code).toBe(1);
    expect(out.stderr).toContain("isn't on its allow list (403). Run `wkvm login`.");
  });

  test('without any login it asks nothing and exits 1', async () => {
    const { fetch, requests } = server([]);
    const out = await wkvm(['login', '--check', '--url', API], { fetch });
    expect(out.code).toBe(1);
    expect(out.stderr).toContain(`Not logged in to ${API}. Run \`wkvm login\`.`);
    expect(requests).toEqual([]);
  });

  test('an expiring profile login is refreshed first, and the check uses the new token', async () => {
    const fresh = jwt({ preferred_username: 'octocat' });
    const home = mkdtempSync(join(tmpdir(), 'wkvm-check-'));
    writeFileSync(
      join(home, '.wkvm'),
      JSON.stringify({
        profiles: {
          beta: {
            apiUrl: API,
            auth: {
              accessToken: 'stale',
              refreshToken: 'refresh-1',
              tokenEndpoint: `${ID}/token`,
              clientId: 'wkvm-cli',
              expiresAt: '2026-10-28T11:00:00Z',
            },
          },
        },
      }),
    );
    const { fetch, requests } = server([fresh]);
    const out = await wkvm(['login', '--check', '--profile', 'beta'], { fetch, home });
    expect(out.code).toBe(0);
    expect(out.stdout).toBe(`Logged in to ${API} as octocat.\n`);
    expect(requests.map((r) => r.url)).toEqual([`${ID}/token`, `${API}/api/switches`]);
    const saved = JSON.parse(readFileSync(join(home, '.wkvm'), 'utf8'));
    expect(saved.profiles.beta.auth.accessToken).toBe(fresh);
  });

  test('a server that cannot be reached is an error, not a verdict', async () => {
    const out = await wkvm(['login', '--check', '--url', API], {
      fetch: fakeFetch(() => new Error('connect ECONNREFUSED')).fetch,
      env: { WKVM_TOKEN: 't' },
    });
    expect(out.code).toBe(1);
    expect(out.stderr).toContain(`Could not reach ${API}`);
  });
});

describe('userOf', () => {
  test('preferred_username, then name, email and sub; nothing for a non-JWT', () => {
    expect(userOf(jwt({ preferred_username: 'a', name: 'b' }))).toBe('a');
    expect(userOf(jwt({ email: 'c@example.com', sub: 'd' }))).toBe('c@example.com');
    expect(userOf(jwt({ sub: 'd' }))).toBe('d');
    expect(userOf('olve-webkvm_abc')).toBeNull();
    expect(userOf('a.%%%.c')).toBeNull();
  });
});
