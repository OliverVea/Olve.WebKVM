import { fileRef, model, z } from '@olivervea/pipelines';

export const DeployRequest = model(
  'DeployRequest',
  z.object({
    repo: z.string().default('OliverVea/Olve.WebKVM'),
    sha: z.string().regex(/^[0-9a-f]{40}$/),
    deployTo: z.enum(['beta', 'prod']).default('prod'),
  }),
);

/** The SPA's screenshots, one `<view>.<viewport>.<theme>.png` each, for Olve.Regression to compare. */
export const Screenshots = model(
  'Screenshots',
  z.object({ platform: z.string(), files: fileRef() }),
);

/** Olve.Regression's verdict, posted to the visual-review step's callback once the review is finished. */
export const Verdict = model('Verdict', z.object({ accepted: z.boolean() }));
