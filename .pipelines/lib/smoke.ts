import {
  checkSpa,
  httpHealthCheck,
  serviceUrl,
  type Ctx,
  type HelmRelease,
  type Infer,
} from '@olivervea/pipelines';

function check(ok: boolean, what: string): asserts ok {
  if (!ok) throw new Error(`smoke test: ${what}`);
}

export const waitHealthy = (ctx: Ctx, url: string) =>
  httpHealthCheck(ctx, `${url}/health`, { attempts: 6, delaySeconds: 5 });

// A switch id no deployment has: the rejected write could never press a button.
const NO_SWITCH = '00000000-0000-0000-0000-000000000000';

// Read-only (plus one rejected write and a refused device link), so it is safe against prod.
export async function smokeTest(ctx: Ctx, release: Infer<typeof HelmRelease>) {
  const url = release.url ?? serviceUrl(release);
  await waitHealthy(ctx, url);

  const auth = await ctx.http.getJson<{ authority?: string; clientId?: string }>(
    `${url}/api/auth-config`,
  );
  check(
    auth.authority?.startsWith('https://') === true && !!auth.clientId,
    '/api/auth-config has no authority or client id',
  );

  await checkSpa(ctx, url);

  // wkvm (and olve) are served by the server they were built with (anonymous).
  for (const [path, start] of [
    ['/install.sh', '#!/bin/sh'],
    ['/install.ps1', '# Installs wkvm'],
  ] as const) {
    const install = await ctx.http.fetch(`${url}${path}`);
    check(
      install.status === 200 && (await install.text()).startsWith(start),
      `${path} answered ${install.status}, not the install script`,
    );
  }
  // olve, the shared sign-in of the Olve CLIs, is served beside it.
  for (const asset of ['wkvm-linux-x64', 'olve-linux-x64']) {
    const binary = await ctx.http.fetch(`${url}/download/${asset}`);
    const size = (await binary.arrayBuffer()).byteLength;
    check(
      binary.status === 200 && size > 1_000_000,
      `/download/${asset} answered ${binary.status} with ${size} bytes`,
    );
  }

  const read = await ctx.http.fetch(`${url}/api/switches`, { method: 'GET' });
  check(
    read.status === 401,
    `an anonymous GET /api/switches answered ${read.status}, expected 401`,
  );

  const write = await ctx.http.fetch(`${url}/api/switches/${NO_SWITCH}/requests`, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify({ input: 1 }),
  });
  check(
    write.status === 401,
    `an anonymous POST /api/switches/{id}/requests answered ${write.status}, expected 401`,
  );

  // The device link checks its own scheme before any upgrade, so it answers an anonymous request too.
  const link = await ctx.http.fetch(`${url}/device/link`, { method: 'GET' });
  check(
    link.status === 401,
    `an anonymous GET /device/link answered ${link.status}, expected 401`,
  );

  ctx.log('smoke test passed', { url, authority: auth.authority });
}

// The Dex answers discovery with the issuer the SPA is given: catches Dex down, or the chart's issuer and
// the API's authority drifting apart. The bundled one is asked in-cluster, so this can't see the edge's
// /dex route or GitHub; an existing one (bundled: false) at its issuer.
export async function checkDex(
  ctx: Ctx,
  release: Infer<typeof HelmRelease>,
  url: string,
  bundled: boolean,
) {
  const auth = await ctx.http.getJson<{ authority?: string }>(`${url}/api/auth-config`);
  check(!!auth.authority, '/api/auth-config has no authority');
  const base = bundled
    ? `http://${release.release}-dex.${release.namespace}.svc.cluster.local:5556/dex`
    : auth.authority.replace(/\/$/, '');
  const discovery = await ctx.http.getJson<{ issuer?: string }>(
    `${base}/.well-known/openid-configuration`,
  );
  check(
    discovery.issuer === auth.authority,
    `Dex's issuer is ${discovery.issuer}, but /api/auth-config gives the SPA ${auth.authority}`,
  );
  ctx.log('Dex answers discovery', { issuer: discovery.issuer, bundled });
}
