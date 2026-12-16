// Every push goes beta, then prod. Where they are is the instance's config (config.ts).
import { pipeline, steps, type ConfigRef } from '@olivervea/pipelines';
import {
  BUTTON_BOX_KEY,
  BUTTON_LISTENER,
  BUTTON_LISTENER_TOKEN,
  DEX,
  DEX_GITHUB_OAUTH_CLIENT_SECRET_BETA,
  DEX_GITHUB_OAUTH_CLIENT_SECRET_PROD,
  IMAGE,
  PIPELINE_TOKEN,
  PIPELINE_TOKEN_BETA,
  PIPELINE_TOKEN_PROD,
  SSH_PRIVATE_KEY,
  TARGET,
} from './config';
import * as M from './models';
import { betaDevice, prodDevices } from './devices';
import { firmwareBuild, firmwareEmu } from './firmware';
import { betaTest, firmwareTest, imageTest, prodTest, source, test } from './steps';

// What each stage's deploy gives the chart: the target's `auth`, the bundled Dex's GitHub OAuth app and the
// pipeline's own machine token (the chart hashes it into Auth:Tokens:pipeline). Each reads only its own stage's.
const SECRETS = {
  beta: [DEX_GITHUB_OAUTH_CLIENT_SECRET_BETA, PIPELINE_TOKEN_BETA],
  prod: [DEX_GITHUB_OAUTH_CLIENT_SECRET_PROD, PIPELINE_TOKEN_PROD],
} as const;
const deploy = (stage: keyof typeof SECRETS, target: { auth: ConfigRef }) =>
  ({
    chart: 'src/deploy/helm',
    inlineValues: [
      { auth: target.auth },
      { dex: { githubOAuthApp: DEX[stage].githubOAuthApp } },
      { machineTokens: { pipeline: PIPELINE_TOKEN[stage] } },
    ],
    secrets: SECRETS[stage],
    healthPath: '/health',
    timeoutSeconds: 900,
  }) as const;
// Prod also gets the button listener with its machine token (buttonListener), when set.
const deployProd = (target: { auth: ConfigRef }) => {
  const base = deploy('prod', target);
  return {
    ...base,
    inlineValues: [
      ...base.inlineValues,
      { machineTokens: { 'button-listener': BUTTON_LISTENER.token } },
      { buttonListener: BUTTON_LISTENER },
    ],
    secrets: [...base.secrets, BUTTON_BOX_KEY, BUTTON_LISTENER_TOKEN],
  } as const;
};
const describeDeploy = (stage: string) =>
  `Deploys this run's image to the ${stage} target with Helm and checks its health.`;

const build = steps.imageBuild({
  name: 'build',
  description: 'Builds the app image (API + SPA) with kaniko and pushes it.',
  repository: IMAGE.repository,
  push: true,
  registryMap: IMAGE.baseImageMirrors,
  versionArg: 'VERSION',
  timeoutSeconds: 1200,
});

let app = pipeline({
  name: 'Olve.WebKVM',
  description:
    'Build the XIAO firmware, then the app image (with the firmware in it) with kaniko; run `tools/check.sh --full`, the API test suite against the AOT binary and the firmware host tests; deploy to beta with Helm and run the API test suite against it; then deploy the same image to prod and smoke-test that read-only. deployTo=beta stops after beta.',
  input: M.DeployRequest,
})
  .onPush((e) => ({ repo: e.repository.full_name, sha: e.after, deployTo: 'prod' }))
  .stage({ systemName: 'source', displayName: 'Source' }, [
    source,
    (from) => ({ repo: from.input.repo, sha: from.input.sha }),
  ])
  .stage(
    { systemName: 'checks', displayName: 'Firmware and checks' },
    firmwareBuild,
    test,
    imageTest,
    firmwareTest,
  )
  // Two steps make a Source: source, and firmware-build (the same tree with the firmware in it). The image is built
  // from the second, so it ships the firmware; the deploys and tests take the first.
  .stage({ systemName: 'build', displayName: 'Build' }, [
    build,
    (from) => ({ source: from['firmware-build'] }),
  ])
  .select(TARGET.beta, {
    ssh: (p, beta) =>
      p.stage({ systemName: 'beta', displayName: 'Beta' }, [
        steps.helmDeployOverSsh({
          ...deploy('beta', beta),
          name: 'deploy-beta',
          description: describeDeploy('beta'),
          target: beta,
          sshKey: SSH_PRIVATE_KEY,
        }),
        (from) => ({ source: from.source, image: from.build }),
      ]),
    inCluster: (p, beta) =>
      p.stage({ systemName: 'beta', displayName: 'Beta' }, [
        steps.helmDeployInCluster({
          ...deploy('beta', beta),
          name: 'deploy-beta',
          description: describeDeploy('beta'),
          target: beta,
        }),
        (from) => ({ source: from.source, image: from.build }),
      ]),
  })
  // firmware-emu needs the new beta (it is what offers the emulated device the image this run ships), so it runs
  // beside beta-test rather than before it; beta's devices come after both, the real one only once the OTA passed in
  // the emulator (or passed before on the same images).
  .stage(
    { systemName: 'beta-test', displayName: 'Beta tests' },
    [
      betaTest,
      (from) => ({
        source: from.source,
        release: from['deploy-beta'],
        firmware: from['firmware-build'],
      }),
    ],
    [
      firmwareEmu,
      (from) => ({ firmware: from['firmware-build'], release: from['deploy-beta'] }),
    ],
  )
  .stage({ systemName: 'beta-devices', displayName: 'Beta devices' }, [
    betaDevice,
    (from) => ({ firmware: from['firmware-build'], release: from['deploy-beta'] }),
  ])
  .when({ deployTo: 'prod' }, (p) =>
    p
      .select(TARGET.prod, {
        ssh: (q, prod) =>
          q.stage({ systemName: 'prod', displayName: 'Production' }, [
            steps.helmDeployOverSsh({
              ...deployProd(prod),
              name: 'deploy-prod',
              description: describeDeploy('prod'),
              target: prod,
              sshKey: SSH_PRIVATE_KEY,
            }),
            (from) => ({ source: from.source, image: from.build }),
          ]),
        inCluster: (q, prod) =>
          q.stage({ systemName: 'prod', displayName: 'Production' }, [
            steps.helmDeployInCluster({
              ...deployProd(prod),
              name: 'deploy-prod',
              description: describeDeploy('prod'),
              target: prod,
            }),
            (from) => ({ source: from.source, image: from.build }),
          ]),
      })
      .stage({ systemName: 'prod-test', displayName: 'Production smoke test' }, [
        prodTest,
        (from) => ({ release: from['deploy-prod'] }),
      ])
      .stage({ systemName: 'prod-devices', displayName: 'Production devices' }, [
        prodDevices,
        (from) => ({ firmware: from['firmware-build'], release: from['deploy-prod'] }),
      ]),
  );

export { ci } from './ci';

export default app;
