import { createServer, type Server } from 'node:http';
import { authConfigGet, switchesList } from '@api/index';
import { apiError, call } from '../api';
import {
  authorizeUrl,
  codeChallenge,
  createCodeVerifier,
  createState,
  discover,
  exchangeCode,
  pollDevice,
  startDevice,
  type Discovery,
  type TokenSet,
} from '../auth/oidc';
import {
  isSharedIssuer,
  normalizeIssuer,
  noteAudience,
  OlveSessionError,
  sessionPath,
} from '@olivervea/olve-session/session';
import { signIn } from '@olivervea/olve-session/signin';
import { renderQr } from '../auth/terminal-qr';
import { CliError, describe, ExitCode } from '../errors';
import { saveProfile, type LoginFlow } from '../profiles';
import type { Command, CommandContext } from '../registry';

const DEFAULT_SCOPES = 'openid profile email offline_access';
/** The loopback redirects WebKVM's Dex client allows (src/deploy/helm/templates/dex-configmap.yaml); pl uses 48650-48654. */
export const LOOPBACK_PORTS = [48670, 48671, 48672, 48673, 48674];
const BROWSER_TIMEOUT_MS = 5 * 60_000;

export const loginCommand: Command = {
  noun: 'login',
  flags: ['device', 'browser', 'check'],
  summary:
    'Log in (browser or device flow) and cache the token; a profile remembers its instance and flow',
  detail: `wkvm login   Log in and cache the token in ~/.wkvm

Discovers the OIDC client from the target server's /api/auth-config (its bundled Dex) and
stores the resulting access/refresh tokens (0600).

By default it runs the browser flow (OIDC auth-code + PKCE) on a loopback redirect. Over
SSH / on a headless box that can't work, so it auto-switches to the device flow (RFC 8628):
scan the printed QR code (or open the URL on your phone) and approve - no local browser or
port-forward needed. Force either flow with --device or --browser.

Use --url (or WKVM_API_URL) to log in to a specific instance, and --profile to keep
several logins side by side (the profile is 'default' unless given), e.g.
  wkvm login --url https://kvm-private.ovea.pro
  wkvm login --profile beta --url https://kvm-beta.ovea.pro
Then \`wkvm switches --profile beta\`; \`wkvm profile list\` shows them.

A profile remembers its instance and the flow its last login forced, so logging in again
needs only \`wkvm login --profile beta\`; a new --url, --device or --browser replaces them.

An instance that signs in through the central Dex (its OIDC authority is that Dex,
e.g. https://auth.ovea.pro/dex) uses the shared Olve session instead: \`wkvm login\` records
the instance in the profile and in ~/.olve and, when that session does not cover the instance
yet, signs in to that Dex itself (as \`olve login\` does). wkvm then takes its tokens from the
Olve session.

wkvm login --check   Whether the login works, without logging in: asks the server (the
token refreshed first if it is expiring), then prints the user and the instance and exits 0,
or says to run \`wkvm login\` and exits 1. --json prints { ok, user, instance }.`,
  async run(ctx) {
    if (ctx.args.flag('check')) return checkLogin(ctx);
    const frontend = await call(authConfigGet({ client: ctx.api }));
    if (!frontend.authority || !frontend.clientId)
      throw new CliError(
        'This server exposes no OIDC config (Auth:Frontend:* unset), so there is nothing to log in to. Use --token instead.',
      );
    const { authority, clientId } = frontend;
    if (isSharedIssuer(authority, ctx.env)) return sharedLogin(ctx, authority, clientId);
    const scope = frontend.scopes || DEFAULT_SCOPES;
    const discovery = await discover(ctx.fetch, authority);

    const forced: LoginFlow | null = ctx.args.flag('device')
      ? 'device'
      : ctx.args.flag('browser')
        ? 'browser'
        : null;
    const flow = forced ?? ctx.profile.loginFlow ?? null;
    const hasDevice = !!discovery.deviceAuthorizationEndpoint;
    if (flow === 'device' && !hasDevice)
      throw new CliError(
        "This server's OIDC provider does not advertise a device-authorization endpoint.",
      );
    const useDevice =
      hasDevice && flow !== 'browser' && (flow === 'device' || ctx.headless);
    const tokens = useDevice
      ? await deviceFlow(ctx, discovery, clientId, scope)
      : await browserFlow(ctx, discovery, clientId, scope);

    ctx.profile.apiUrl = ctx.apiUrl;
    ctx.profile.loginFlow = flow;
    ctx.profile.auth = {
      accessToken: tokens.accessToken,
      refreshToken: tokens.refreshToken ?? null,
      tokenEndpoint: discovery.tokenEndpoint,
      clientId,
      expiresAt: tokens.expiresAt ?? null,
    };
    saveProfile(ctx.configPath, ctx.profile);

    const result = {
      apiUrl: ctx.apiUrl,
      authority,
      expiresAt: tokens.expiresAt ?? null,
      hasRefreshToken: !!tokens.refreshToken,
    };
    ctx.out.emit(result, () => {
      ctx.out.line(`Logged in to ${ctx.apiUrl}.`);
      ctx.out.line(`Token saved to ${ctx.configPath} (profile '${ctx.profile.name}').`);
      if (result.expiresAt) ctx.out.line(`Access token expires ${result.expiresAt}.`);
      if (!result.hasRefreshToken)
        ctx.out.line(
          'Warning: no refresh token issued (offline_access not granted) - re-run `wkvm login` when it expires.',
        );
    });
  },
};

/**
 * An instance on the central Dex: the profile points at the shared Olve session (`~/.olve`), and the
 * instance is recorded there as seen. When the session does not cover it yet (or there is none), this
 * signs in to that Dex right away, as `olve login` would, so the first sign-in is one command.
 */
async function sharedLogin(
  ctx: CommandContext,
  authority: string,
  clientId: string,
): Promise<void> {
  const issuer = normalizeIssuer(authority);
  ctx.profile.apiUrl = ctx.apiUrl;
  ctx.profile.shared = { issuer, audience: clientId };
  ctx.profile.auth = null;
  saveProfile(ctx.configPath, ctx.profile);
  let { covered, user } = noteAudience(sessionPath(ctx.env), issuer, clientId);
  let signedIn = false;
  if (!covered) {
    const forced: LoginFlow | null = ctx.args.flag('device')
      ? 'device'
      : ctx.args.flag('browser')
        ? 'browser'
        : null;
    ctx.stderr(
      `${ctx.apiUrl} signs in through the Olve session for ${issuer}, which does not cover it yet: signing in.`,
    );
    let result;
    try {
      result = await signIn(issuer, ctx, forced);
    } catch (error) {
      if (error instanceof OlveSessionError) throw new CliError(error.message);
      throw error;
    }
    covered = result.covers.includes(clientId);
    user = result.user;
    signedIn = true;
  }
  ctx.out.emit(
    { apiUrl: ctx.apiUrl, authority: issuer, shared: true, covered, user, signedIn },
    () => {
      if (covered)
        ctx.out.line(
          `${ctx.apiUrl} signs in through the Olve session for ${issuer}; signed in${user ? ` as ${user}` : ''}.`,
        );
    },
  );
  if (covered) return;
  ctx.stderr(
    `${issuer} would not let the Olve session cover ${clientId} (see the warning above), so ${ctx.apiUrl} can't be used with it yet.`,
  );
  ctx.exitCode = ExitCode.Failure;
}

/** `wkvm login --check`: the switch list, a cheap authenticated GET, decides; the user comes from the token's claims. */
async function checkLogin(ctx: CommandContext): Promise<void> {
  const instance = ctx.apiUrl;
  const token = await ctx.token();
  let ok = false;
  let reason = `Not logged in to ${instance}.`;
  if (token) {
    const result = await switchesList({ client: ctx.api });
    if (!result.response)
      throw new CliError(`Could not reach ${instance}: ${describe(result.error)}`, true);
    const { status, statusText } = result.response;
    if (result.response.ok) ok = true;
    else if (status === 401) reason = `${instance} does not accept the login (401).`;
    else if (status === 403)
      reason = `${instance} accepts the login, but the account isn't on its allow list (403).`;
    else throw apiError(status, statusText, result.error);
  }
  const user = ok && token ? userOf(token) : null;
  ctx.out.emit({ ok, user, instance }, () => {
    if (ok)
      ctx.out.line(
        `Logged in to ${instance} as ${user ?? `a machine token (${ctx.tokenSource})`}.`,
      );
  });
  if (ok) return;
  const login =
    ctx.profile.name === 'default'
      ? 'wkvm login'
      : `wkvm login --profile ${ctx.profile.name}`;
  ctx.stderr(`error: ${reason} Run \`${login}\`.`);
  ctx.exitCode = ExitCode.Failure;
}

/** Who a JWT is for, from its claims; null for a machine token (not a JWT) or one without them. */
export function userOf(token: string): string | null {
  const payload = token.split('.')[1];
  if (!payload || token.split('.').length !== 3) return null;
  try {
    const claims = JSON.parse(
      Buffer.from(payload, 'base64url').toString('utf8'),
    ) as Record<string, unknown>;
    for (const key of ['preferred_username', 'name', 'email', 'sub'])
      if (typeof claims[key] === 'string' && claims[key]) return claims[key] as string;
    return null;
  } catch {
    return null;
  }
}

/** Authorization code + PKCE with the redirect to a loopback listener on one of the allowed ports. */
async function browserFlow(
  ctx: CommandContext,
  discovery: Discovery,
  clientId: string,
  scope: string,
): Promise<TokenSet> {
  const verifier = createCodeVerifier();
  const state = createState();

  let resolveCode!: (code: string) => void;
  let rejectCode!: (error: Error) => void;
  const code = new Promise<string>((resolve, reject) => {
    resolveCode = resolve;
    rejectCode = reject;
  });

  const server = createServer((request, response) => {
    const url = new URL(request.url ?? '/', 'http://127.0.0.1');
    const page = (status: number, message: string) => {
      response.writeHead(status, { 'Content-Type': 'text/html; charset=utf-8' });
      response.end(
        `<!doctype html><meta charset="utf-8"><title>wkvm login</title>` +
          `<body style="font-family:system-ui;max-width:32rem;margin:4rem auto;text-align:center"><h2>${message}</h2>`,
      );
    };
    if (url.pathname !== '/callback') return page(404, 'Not found.');
    const error = url.searchParams.get('error');
    if (error) {
      page(200, 'Login failed. You can close this tab and return to the terminal.');
      return rejectCode(
        new CliError(
          `Authorization failed: ${error} - ${url.searchParams.get('error_description') ?? error}`,
        ),
      );
    }
    if (url.searchParams.get('state') !== state) {
      page(400, 'State mismatch. You can close this tab.');
      return rejectCode(
        new CliError(
          'OAuth state mismatch - aborting (possible CSRF or a stale redirect).',
        ),
      );
    }
    const received = url.searchParams.get('code');
    if (!received) {
      page(400, 'Missing authorization code. You can close this tab.');
      return rejectCode(new CliError('Authorization redirect carried no code.'));
    }
    page(200, 'Login successful. You can close this tab and return to the terminal.');
    resolveCode(received);
  });

  const port = await listen(server);
  const timer = setTimeout(
    () =>
      rejectCode(
        new CliError(
          `No browser redirect within ${BROWSER_TIMEOUT_MS / 60_000} minutes. Run \`wkvm login --device\` to log in without a local browser.`,
        ),
      ),
    BROWSER_TIMEOUT_MS,
  );
  const onAbort = () =>
    rejectCode(new CliError('Login cancelled before the browser redirect arrived.'));
  ctx.signal.addEventListener('abort', onAbort, { once: true });
  try {
    const redirectUri = `http://127.0.0.1:${port}/callback`;
    const url = authorizeUrl(
      discovery,
      clientId,
      scope,
      redirectUri,
      codeChallenge(verifier),
      state,
    );
    ctx.stderr("Opening your browser to log in. If it doesn't open, visit:");
    ctx.stderr('');
    ctx.stderr(`  ${url}`);
    ctx.stderr('');
    ctx.openBrowser(url);
    ctx.stderr('Waiting for the authentication redirect...');
    return await exchangeCode(
      ctx.fetch,
      discovery.tokenEndpoint,
      clientId,
      await code,
      redirectUri,
      verifier,
      ctx.now,
    );
  } finally {
    clearTimeout(timer);
    ctx.signal.removeEventListener('abort', onAbort);
    server.close();
  }
}

async function listen(server: Server): Promise<number> {
  for (const port of LOOPBACK_PORTS) {
    const ok = await new Promise<boolean>((resolve) => {
      const onError = () => resolve(false);
      server.once('error', onError);
      server.listen(port, '127.0.0.1', () => {
        server.removeListener('error', onError);
        resolve(true);
      });
    });
    if (ok) return port;
  }
  throw new CliError(
    `Could not start a loopback listener on any of the ports ${LOOPBACK_PORTS.join(', ')}; use --device.`,
  );
}

/** RFC 8628, for SSH and headless machines: open a URL anywhere, approve, done. */
async function deviceFlow(
  ctx: CommandContext,
  discovery: Discovery,
  clientId: string,
  scope: string,
): Promise<TokenSet> {
  const device = await startDevice(
    ctx.fetch,
    discovery.deviceAuthorizationEndpoint!,
    clientId,
    scope,
  );
  const link = device.verificationUriComplete ?? device.verificationUri;
  ctx.stderr(
    'To log in, scan this QR code or open the URL below, then approve the request:',
  );
  ctx.stderr('');
  const qr = ctx.interactive ? renderQr(link) : undefined;
  if (qr) ctx.stderr(qr);
  ctx.stderr(`  URL:  ${device.verificationUri}`);
  if (device.verificationUriComplete)
    ctx.stderr(`  Link: ${device.verificationUriComplete}`);
  ctx.stderr(`  Code: ${device.userCode}`);
  ctx.stderr('');
  ctx.stderr('Waiting for approval...');
  return pollDevice(ctx.fetch, discovery.tokenEndpoint, clientId, device, {
    now: ctx.now,
    sleep: ctx.sleep,
    signal: ctx.signal,
  });
}

export const logoutCommand: Command = {
  noun: 'logout',
  usesApi: false,
  summary: "Forget the profile's login (its instance is kept)",
  async run(ctx) {
    if (ctx.profile.shared) {
      ctx.out.emit({ profile: ctx.profile.name, loggedOut: false, shared: true }, () =>
        ctx.out.line(
          `Profile '${ctx.profile.name}' uses the shared Olve session for ${ctx.profile.shared!.issuer}; \`olve logout\` signs out of it.`,
        ),
      );
      return;
    }
    const had = !!ctx.profile.auth?.accessToken;
    ctx.profile.auth = null;
    saveProfile(ctx.configPath, ctx.profile);
    ctx.out.emit({ profile: ctx.profile.name, loggedOut: had }, () =>
      ctx.out.line(
        had
          ? `Logged out of profile '${ctx.profile.name}'.`
          : `Profile '${ctx.profile.name}' was not logged in.`,
      ),
    );
  },
};
