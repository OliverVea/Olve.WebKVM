import { describe, expect, test } from 'bun:test';
import { spawnSync } from 'node:child_process';
import { mkdtempSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';

/** A command that printed its result and set exit 0, then a rejection nobody handles, as `switch --wait` had. */
function finishThenReject(reason: string) {
  const script = join(mkdtempSync(join(tmpdir(), 'wkvm-reject-')), 'script.ts');
  writeFileSync(
    script,
    `import { ignoreAbortRejections } from ${JSON.stringify(resolve(import.meta.dir, '../src/process'))};
ignoreAbortRejections();
console.log('SWITCH    INPUT  STATUS');
process.exitCode = 0;
setTimeout(() => { Promise.reject(${reason}); }, 10);
`,
  );
  const run = spawnSync(process.execPath, [script], { encoding: 'utf8' });
  return { code: run.status, stdout: run.stdout, stderr: run.stderr };
}

describe('a rejection after the command finished', () => {
  test("wkvm's own abort of its event stream prints nothing more and keeps exit 0", () => {
    const run = finishThenReject(
      `new DOMException('The operation was aborted.', 'AbortError')`,
    );
    expect(run).toEqual({ code: 0, stdout: 'SWITCH    INPUT  STATUS\n', stderr: '' });
  });

  test('any other rejection still fails the command', () => {
    const run = finishThenReject(`new TypeError('something broke')`);
    expect(run.code).toBe(1);
    expect(run.stderr).toContain('something broke');
  });
});
