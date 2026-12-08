import {
  checkSpa,
  HelmRelease,
  implement,
  serviceUrl,
  Source,
  step,
  steps,
} from '@olivervea/pipelines';
import { AUTH, BETA_TOKEN, GITHUB_TOKEN, TARGET } from './config';
import { checkDex, smokeTest, waitHealthy } from './lib/smoke';
import {
  AOT_PACKAGES,
  DOTNET_ENV,
  DOTNET_SDK_IMAGE,
  installBun,
  PLAYWRIGHT_IMAGE,
  RUST_IMAGE,
} from './lib/toolchain';
import * as M from './models';

export const source = steps.gitHubSource({
  name: 'source',
  description: 'Fetches the pushed commit from GitHub.',
  token: GITHUB_TOKEN,
});

export const test = implement(
  step({
    name: 'test',
    description:
      "Runs `tools/check.sh --full`: the contract and TS client, formatting, the frontend's lint and build, the pipeline's types, the .NET build, then the unit and in-process API tests and the frontend's tests.",
    image: DOTNET_SDK_IMAGE,
    input: { source: Source },
    timeoutSeconds: 1800,
  }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    await installBun(ctx);
    await ctx.exec(['bash', 'tools/check.sh', '--full'], { cwd: tree, env: DOTNET_ENV });
    ctx.log('checks passed');
  },
);

// The AOT check before beta: a step pod has no Docker, so the script publishes the binary as the Dockerfile does and
// runs it here. It doesn't run the chiseled image itself; beta-test does.
export const imageTest = implement(
  step({
    name: 'image-test',
    description:
      'Publishes the Native AOT binary as the Dockerfile does, with the SPA in its wwwroot, and runs the whole API suite against it (`tools/api-image.sh --native`): presses on the InMemory driver, fake devices on the device link, and the ESPHome driver against fake XIAOs.',
    image: DOTNET_SDK_IMAGE,
    input: { source: Source },
    timeoutSeconds: 1800,
  }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    await installBun(ctx, ...AOT_PACKAGES);
    await ctx.exec(['bash', 'tools/api-image.sh', '--native'], {
      cwd: tree,
      env: DOTNET_ENV,
    });
    ctx.log('API tests passed against the AOT binary');
  },
);

// For visual-review. The SPA is shot against a fake API, so the pixels depend only on this commit and the image.
export const screenshots = implement(
  step({
    name: 'screenshots',
    description:
      "Shoots the SPA's views (tools/screenshots/views.ts) on a desktop and a phone, light and dark, with a fake API (`tools/screenshots.sh`), for visual-review.",
    image: PLAYWRIGHT_IMAGE,
    input: { source: Source },
    output: M.Screenshots,
    timeoutSeconds: 900,
  }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    await installBun(ctx);
    const out = `${ctx.tmpDir}/screenshots`;
    await ctx.exec(['bash', 'tools/screenshots.sh', out], { cwd: tree });
    return {
      platform: 'chromium',
      files: await ctx.output.dir(out, { name: 'screenshots' }),
    };
  },
);

// The firmware joins main from its own branch; until it has, a tree has nothing for this step.
export const firmwareTest = implement(
  step({
    name: 'firmware-test',
    description:
      "The firmware's host tests (`tools/firmware-test.sh`): the protocol crate's formatting and `cargo test` on its pinned nightly, against the device contract compiled from this commit. Skipped while the tree has no firmware/protocol.",
    image: RUST_IMAGE,
    input: { source: Source },
    timeoutSeconds: 1200,
  }),
  async ({ source }, ctx) => {
    const tree = await ctx.files.fetch(source.tree);
    const hasFirmware = await ctx.readText(`${tree}/firmware/protocol/Cargo.toml`).then(
      () => true,
      () => false,
    );
    if (!hasFirmware) return ctx.skip('no firmware/protocol in this commit');
    await installBun(ctx, 'curl');
    await ctx.exec(['bash', 'tools/firmware-test.sh'], { cwd: tree });
  },
);

const API_TESTS = 'src/backend/Olve.WebKVM.ApiTests';

// The whole API suite runs against beta; prod gets the read-only smoke test (prodTest).
export const betaTest = implement(
  step({
    name: 'beta-test',
    description:
      "Runs the whole API test suite against beta in-cluster, with a machine token and fake devices on the device link, and checks the SPA is served and beta's Dex answers discovery with the SPA's issuer.",
    image: DOTNET_SDK_IMAGE,
    input: { source: Source, release: HelmRelease },
    secrets: [BETA_TOKEN],
    config: [AUTH, TARGET],
    timeoutSeconds: 900,
  }),
  async ({ source, release }, ctx) => {
    const url = release.url ?? serviceUrl(release);
    const tree = await ctx.files.fetch(source.tree);
    await installBun(ctx);
    await waitHealthy(ctx, url);
    await checkSpa(ctx, url);
    const auth = ctx.config.target.beta.auth ?? ctx.config.auth;
    if (auth.mode === 'dex') await checkDex(ctx, release, url, auth.bundled);
    await ctx.exec(['dotnet', 'test', '--project', API_TESTS], {
      cwd: tree,
      // Fake devices reach the device link on the in-cluster Service and press only themselves. Never API_MAY_PRESS:
      // beta's ESPHome switches are real.
      env: {
        ...DOTNET_ENV,
        API_BASE_URL: url,
        API_TOKEN: ctx.secrets.BETA_TOKEN,
        API_FAKE_DEVICES: '1',
      },
    });
    ctx.log('API tests passed against beta', { url });
  },
);

export const prodTest = implement(
  step({
    name: 'prod-test',
    description:
      'Read-only smoke test of prod: health, the auth config, the SPA, that the switch API needs a token and that the device link needs a device credential.',
    image: 'alpine:3.22',
    input: { release: HelmRelease },
    timeoutSeconds: 180,
  }),
  ({ release }, ctx) => smokeTest(ctx, release),
);
