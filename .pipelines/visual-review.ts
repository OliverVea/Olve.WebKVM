import { callback, external, implement, Source, step } from '@olivervea/pipelines';
import { REG_TOKEN } from './config';
import * as M from './models';
import submitReview from './scripts/submit-review.sh' with { type: 'file' };

/** Olve.Regression, where the screenshots are compared and reviewed. */
const REG_URL = 'https://reg-private.ovea.pro';
const REG_PROJECT = 'webkvm';
/** This instance's UI, for linking the run from the review. */
const PIPELINES_URL = 'https://pipelines-private.ovea.pro';

const review = step({
  name: 'visual-review',
  description:
    "Olve.Regression reviews the SPA's screenshots: the preflight submits them with reg (superseding an older build's run) and links the review; the step then waits for the verdict. Approved goes on to prod, rejected fails with the reviewer's comments.",
  image: 'debian:stable-slim',
  input: {
    source: Source,
    screenshots: M.Screenshots,
    verdict: external(M.Verdict, {
      title: 'Screenshots approved in Olve.Regression?',
      description:
        'Regression compares the screenshots with its baselines and answers when the review is finished; nothing changed answers at once.',
      from: [callback()],
    }),
  },
  secrets: [REG_TOKEN],
  timeoutSeconds: 600,
});

/** A rejection arrives as a decline, which fails this step with the reviewer's comments, so prod isn't deployed. */
export const visualReview = implement(
  review,
  async ({ verdict }, ctx) => {
    if (!verdict.accepted)
      throw new Error('The screenshots were not accepted in Olve.Regression');
    ctx.log('screenshots approved');
  },
  {
    preflight: async ({ source, screenshots }, ctx) => {
      const out = `${ctx.tmpDir}/submitted.json`;
      await ctx.sh(submitReview, {
        env: {
          REG_URL,
          REG_PROJECT,
          REG_TOKEN: ctx.secrets.REG_TOKEN,
          SCREENSHOTS: await ctx.files.fetch(screenshots.files),
          PLATFORM: screenshots.platform,
          SHA: source.sha,
          SOURCE_URL: `${PIPELINES_URL}/pipeline/${ctx.run.pipeline}/run/${ctx.run.number}`,
          CALLBACK_URL: ctx.inputUrl(review, 'verdict'),
          OUT: out,
        },
      });
      const submitted = await ctx.readJson<{
        id: string;
        result: string;
        reviewUrl?: string;
      }>(out);
      const url = submitted.reviewUrl ?? `${REG_URL}/runs/${submitted.id}`;
      ctx.link(
        url,
        submitted.result === 'passed'
          ? 'Passed in Olve.Regression'
          : 'Review in Olve.Regression',
      );
    },
  },
);
