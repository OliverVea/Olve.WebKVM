/**
 * The world the scenarios run in: a real server (`WKVM_SCENARIO_URL`, with a machine token in `WKVM_TOKEN`) and the
 * real `wkvm` (`WKVM_BIN`, the binary installed from that server; `bun run src/main.ts` when unset). Without a
 * server the scenarios are skipped, so `bun test` stays offline; tools/api-image.sh and beta-test run them.
 *
 * `WKVM_SCENARIO_MAY_PRESS=1` says the server drives no hardware (the InMemory driver): every switch connects and
 * `@presses` scenarios run. Without it, as on beta, the test switches stay unreachable and `@unreachable` scenarios
 * run instead. A scenario only ever touches the switches, machines and presets it made.
 */
import { spawnSync } from 'node:child_process';
import { mkdtempSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

export const server = process.env.WKVM_SCENARIO_URL;
export const hasServer = !!server && !!process.env.WKVM_TOKEN;
export const mayPress = process.env.WKVM_SCENARIO_MAY_PRESS === '1';

const work = mkdtempSync(join(tmpdir(), 'wkvm-scenarios-'));
const cliDir = resolve(import.meta.dir, '..');

export type Result = { code: number; stdout: string; stderr: string };

/** Runs `wkvm <args>` as a user would, against the scenario server. */
export function wkvm(...args: string[]): Result {
  const bin = process.env.WKVM_BIN;
  const [command, prefix] = bin
    ? [bin, []]
    : ['bun', ['run', join(cliDir, 'src/main.ts')]];
  const result = spawnSync(command, [...prefix, ...args], {
    encoding: 'utf8',
    env: { ...process.env, HOME: work, WKVM_API_URL: server, WKVM_PROFILE: 'scenarios' },
  });
  return { code: result.status ?? -1, stdout: result.stdout, stderr: result.stderr };
}

/** `wkvm <args> --json`, parsed; fails the scenario when wkvm fails. */
export function wkvmJson<T = any>(...args: string[]): T {
  const result = wkvm(...args, '--json');
  if (result.code !== 0)
    throw new Error(`wkvm ${args.join(' ')} exited ${result.code}: ${result.stderr}`);
  return JSON.parse(result.stdout) as T;
}

/** A name no other run uses: `apitest-<time>-<random>`, the prefix the API tests' switches have too. */
export const unique = (): string =>
  `apitest-${Date.now().toString(36)}-${Math.random().toString(36).slice(2, 8)}`;

/** What the scenarios made, removed at the end: machines and presets first, then the switches. */
export const made = {
  switches: [] as string[],
  machines: [] as string[],
  presets: [] as string[],
};

export function cleanUp(): void {
  for (const name of made.machines) wkvm('machine', 'remove', name);
  for (const name of made.presets) wkvm('preset', 'remove', name);
  for (const key of made.switches) wkvm('switch', 'remove', key);
}
