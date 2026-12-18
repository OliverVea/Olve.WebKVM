// Every push goes beta, then prod. Where they are is the instance's config (config.ts).
import { pipeline, steps, type ConfigRef } from '@olivervea/pipelines';
import {
  AUTH,
  BETA_TEST,
  BETA_TOKEN,
  BUTTON_BOX_KEY,
  BUTTON_LISTENER,
  BUTTON_LISTENER_TOKEN,
  DEX_BETA,
  DEX_GITHUB_SECRET_BETA,
  DEX_GITHUB_SECRET_PROD,
  DEVICE_ROLLOUT,
  DEX_PROD,
  IMAGE,
  PROD_DEVICE_TOKEN,
  SSH_PRIVATE_KEY,
  TARGET,
} from './config';
import * as M from './models';
import { betaDevice, prodDevices } from './devices';
import { firmwareBuild, firmwareEmu } from './firmware';
import { betaTest, firmwareTest, imageTest, prodTest, source, test } from './steps';

// The chart's `auth` value: the pipeline's `auth`, replaced by the target's own when it sets one, and
// the stage's GitHub OAuth app for the bundled Dex (dex.github). Each deploy reads only its own stage's.
const DEX = {
  beta: { app: DEX_BETA, secret: DEX_GITHUB_SECRET_BETA },
  prod: { app: DEX_PROD, secret: DEX_GITHUB_SECRET_PROD },
} as const;
const deploy = (stage: keyof typeof DEX, target: { auth: ConfigRef }) =>
  ({
    chart: 'src/deploy/helm',
    inlineValues: [
      { auth: AUTH },
      { auth: target.auth },
      { dex: { github: DEX[stage].app } },
    ],
    secrets: [DEX[stage].secret],
    healthPath: '/health',
    timeoutSeconds: 900,
  }) as const;
// Beta also gets beta-test's machine token (betaTest: the chart hashes it into Auth:Tokens:beta-test).
const deployBeta = (target: { auth: ConfigRef }) => {
  const base = deploy('beta', target);
  return {
    ...base,
    inlineValues: [
      ...base.inlineValues,
      { machineTokens: { 'beta-test': BETA_TEST.token } },
    ],
    secrets: [...base.secrets, BETA_TOKEN],
  } as const;
};
// Prod also gets prod-devices' machine token (deviceRollout.token), and the button listener with its machine token
// (buttonListener), each when set.
const deployProd = (target: { auth: ConfigRef }) => {
  const base = deploy('prod', target);
  return {
    ...base,
    inlineValues: [
      ...base.inlineValues,
      {
        machineTokens: {
          'device-rollout': DEVICE_ROLLOUT.token,
          'button-listener': BUTTON_LISTENER.token,
        },
      },
      { buttonListener: BUTTON_LISTENER },
    ],
    secrets: [...base.secrets, PROD_DEVICE_TOKEN, BUTTON_BOX_KEY, BUTTON_LISTENER_TOKEN],
  } as const;
};
const describeDeploy = (stage: string) =>
  `Deploys this run's image to the ${stage} target with Helm and checks its health.`;

const build = steps.imageBuild({
  name: 'build',
  description: 'Builds the app image (API + SPA) with kaniko and pushes it.',
  repository: IMAGE.repository,
  push: true,
  registryMap: IMAGE.registryMap,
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
          ...deployBeta(beta),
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
          ...deployBeta(beta),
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
