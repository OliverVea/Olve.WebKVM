import { checks } from '@olivervea/pipelines';
import { GITHUB_TOKEN } from './config';
import { firmwareBuild } from './firmware';
import { firmwareTest, imageTest, source, test } from './steps';

// A pull request gets the checks a push gets before it deploys; nothing is built into an image or deployed.
export const ci = checks({
  description:
    'Checks a pull request like a push: the firmware image builds, `tools/check.sh --full`, the API test suite against the AOT binary and the firmware host tests. Deploys nothing.',
  secrets: [GITHUB_TOKEN],
})
  .stage([source, (from) => ({ repo: from.input.repo, sha: from.input.sha })])
  .stage(firmwareBuild, test, imageTest, firmwareTest);
