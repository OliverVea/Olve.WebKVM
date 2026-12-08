/**
 * Runs the Gherkin features in features/*.feature: each scenario is a test, its Background first, each step run by
 * its definition in steps.ts. They need a server (world.ts) and skip without one. `@presses` scenarios run only where
 * the server drives no hardware (WKVM_SCENARIO_MAY_PRESS=1), `@unreachable` ones only where it does.
 */
import { afterAll, describe, test } from 'bun:test';
import { readdirSync, readFileSync } from 'node:fs';
import { join } from 'node:path';
import { AstBuilder, GherkinClassicTokenMatcher, Parser } from '@cucumber/gherkin';
import { IdGenerator, type Step } from '@cucumber/messages';
import { runStep, World } from './steps';
import { cleanUp, hasServer, mayPress } from './world';

const dir = join(import.meta.dir, 'features');
// One `wkvm … remove` per thing made, in turn: well past bun's 5 s default for a hook.
afterAll(() => cleanUp(), 60_000);

for (const file of readdirSync(dir)
  .filter((f) => f.endsWith('.feature'))
  .sort()) {
  const parser = new Parser(
    new AstBuilder(IdGenerator.uuid()),
    new GherkinClassicTokenMatcher(),
  );
  const feature = parser.parse(readFileSync(join(dir, file), 'utf8')).feature;
  if (!feature) continue;
  const background: readonly Step[] =
    feature.children.find((c) => c.background)?.background?.steps ?? [];

  describe.skipIf(!hasServer)(`Feature: ${feature.name}`, () => {
    for (const { scenario } of feature.children) {
      if (!scenario) continue;
      const tags = scenario.tags.map((t) => t.name);
      const skip =
        (tags.includes('@presses') && !mayPress) ||
        (tags.includes('@unreachable') && mayPress);
      test.skipIf(skip)(
        `Scenario: ${scenario.name}`,
        async () => {
          const world = new World();
          for (const step of [...background, ...scenario.steps])
            await runStep(world, step.text);
        },
        120_000,
      );
    }
  });
}
