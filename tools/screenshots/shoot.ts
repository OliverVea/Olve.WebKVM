// Screenshots of the SPA for Olve.Regression: each view in views.ts on a desktop and a phone, light and dark, as
// <view>.<viewport>.<theme>.png. The built SPA is served here and its API and sign-in are faked (api.ts), at a fixed
// time, with no service worker and no animation, so the pixels depend only on the build and the browser.
//
//   bun shoot.ts <dist> <out>      (tools/screenshots.sh builds the SPA and runs it)
import { mkdirSync, realpathSync } from 'node:fs';
import { join } from 'node:path';
import { chromium } from 'playwright-core';
import { fakeApi, unansweredCalls } from './api.ts';
import { serve } from './serve.ts';
import { views } from './views.ts';

const [dist, out] = process.argv.slice(2);
if (!dist || !out) {
  console.error('usage: bun shoot.ts <dist> <out>');
  process.exit(2);
}

const VIEWPORTS = {
  desktop: { viewport: { width: 1280, height: 800 } },
  phone: { viewport: { width: 390, height: 844 }, isMobile: true, hasTouch: true },
};
const THEMES = ['light', 'dark'] as const;
const NOW = new Date('2026-12-08T12:00:00Z');

mkdirSync(out, { recursive: true });
const server = await serve(realpathSync(dist));
const browser = await chromium.launch();
try {
  for (const view of views) {
    for (const [viewport, device] of Object.entries(VIEWPORTS)) {
      for (const theme of THEMES) {
        const context = await browser.newContext({
          ...device,
          deviceScaleFactor: 1,
          colorScheme: theme,
          reducedMotion: 'reduce',
          serviceWorkers: 'block',
          locale: 'en-GB',
          timezoneId: 'UTC',
        });
        await context.clock.setFixedTime(NOW);
        await fakeApi(context, view);
        const page = await context.newPage();
        await page.goto(new URL(view.path, server.url).href);
        await view.ready(page);
        await page.evaluate(() => document.fonts.ready);
        const file = join(out, `${view.name}.${viewport}.${theme}.png`);
        await page.screenshot({
          path: file,
          fullPage: true,
          animations: 'disabled',
          caret: 'hide',
        });
        console.log(file);
        await context.close();
      }
    }
  }
} finally {
  await browser.close();
  server.close();
}

const unanswered = unansweredCalls();
if (unanswered.length > 0) {
  console.error(
    `The fake API has no answer for these calls; add them to tools/screenshots/fixtures.ts or the view's api:\n  ${unanswered.join('\n  ')}`,
  );
  process.exit(1);
}
