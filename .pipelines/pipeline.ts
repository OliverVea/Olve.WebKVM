// Every push goes beta, then prod. Where they are is the instance's config (config.ts).
import { pipeline, steps, type ConfigRef } from '@olivervea/pipelines';
import {
  AUTH,
  DEX_BETA,
  DEX_GITHUB_SECRET_BETA,
  DEX_GITHUB_SECRET_PROD,
  DEX_PROD,
  IMAGE,
  SSH_PRIVATE_KEY,
  TARGET,
} from './config';
import * as M from './models';
import {
  betaTest,
  firmwareTest,
  imageTest,
  prodTest,
  screenshots,
  source,
  test,
} from './steps';
import { visualReview } from './visual-review';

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
const describeDeploy = (stage: string) =>
  `Deploys this run's image to the ${stage} target with Helm and checks its health.`;

const build = steps.imageBuild({
  name: 'build',
  description: 'Builds the app image (API + SPA) with kaniko and pushes it.',
  repository: IMAGE.repository,
  push: true,
  registryMap: IMAGE.registryMap,
  timeoutSeconds: 1200,
});

let app = pipeline({
  name: 'Olve.WebKVM',
  description:
    'Build with kaniko, run `tools/check.sh --full`, the API test suite against the AOT binary and the firmware host tests, and shoot the SPA; deploy to beta with Helm and run the API test suite against it while Olve.Regression reviews the screenshots; then deploy the same image to prod and smoke-test that read-only. deployTo=beta stops after beta.',
  input: M.DeployRequest,
})
  .onPush((e) => ({ repo: e.repository.full_name, sha: e.after, deployTo: 'prod' }))
  .stage([source, (from) => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(build, test, imageTest, firmwareTest, screenshots)
  .select(TARGET.beta, {
    ssh: (p, beta) =>
      p.stage(
        steps.helmDeployOverSsh({
          ...deploy('beta', beta),
          name: 'deploy-beta',
          description: describeDeploy('beta'),
          target: beta,
          sshKey: SSH_PRIVATE_KEY,
        }),
      ),
    inCluster: (p, beta) =>
      p.stage(
        steps.helmDeployInCluster({
          ...deploy('beta', beta),
          name: 'deploy-beta',
          description: describeDeploy('beta'),
          target: beta,
        }),
      ),
  })
  // The owner reviews the screenshots while beta is tested; prod waits for both.
  .stage(betaTest, visualReview)
  .when({ deployTo: 'prod' }, (p) =>
    p
      .select(TARGET.prod, {
        ssh: (q, prod) =>
          q.stage(
            steps.helmDeployOverSsh({
              ...deploy('prod', prod),
              name: 'deploy-prod',
              description: describeDeploy('prod'),
              target: prod,
              sshKey: SSH_PRIVATE_KEY,
            }),
          ),
        inCluster: (q, prod) =>
          q.stage(
            steps.helmDeployInCluster({
              ...deploy('prod', prod),
              name: 'deploy-prod',
              description: describeDeploy('prod'),
              target: prod,
            }),
          ),
      })
      .stage([prodTest, (from) => ({ release: from['deploy-prod'] })]),
  );

export { ci } from './ci';

export default app;
