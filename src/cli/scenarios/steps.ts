/**
 * The step definitions behind the .feature files: each sentence a feature may use, and what it does with the real
 * wkvm against the scenario server (world.ts). A step no definition matches fails its scenario with the sentence,
 * so a feature can't silently skip a step.
 */
import { expect } from 'bun:test';
import { made, type Result, unique, wkvm, wkvmJson } from './world';

/** One scenario's state: its switch, machine and preset, and wkvm's last answer. */
export class World {
  switchKey = '';
  machine = '';
  preset = '';
  request = '';
  last: Result = { code: -1, stdout: '', stderr: '' };

  /** wkvm's answer, checked: a step that needs wkvm to succeed fails with what it printed. */
  ok(result: Result): Result {
    this.last = result;
    if (result.code !== 0)
      throw new Error(`wkvm exited ${result.code}:\n${result.stderr}${result.stdout}`);
    return result;
  }
}

type Step = { pattern: RegExp; run: (world: World, match: string[]) => unknown };
const steps: Step[] = [];
const step = (pattern: RegExp, run: Step['run']) => steps.push({ pattern, run });

export async function runStep(world: World, text: string): Promise<void> {
  for (const { pattern, run } of steps) {
    const match = pattern.exec(text);
    if (match) {
      await run(world, [...match]);
      return;
    }
  }
  throw new Error(`No step definition for: ${text}`);
}

// ---- Given ----

step(
  /^a new switch with (\d) inputs, input (\d) labelled "([^"]+)"$/,
  (w, [, inputs, input, label]) => {
    w.switchKey = unique();
    w.ok(
      wkvm(
        'switch',
        'add',
        w.switchKey,
        '--name',
        'wkvm scenario',
        '--inputs',
        inputs!,
        // A host that never resolves: on a server that drives XIAOs the switch stays unavailable.
        '--address',
        `http://${w.switchKey}.invalid`,
        '--reads-state',
        '--label',
        `${input}=${label}`,
      ),
    );
    made.switches.push(w.switchKey);
  },
);

step(/^the switch is connected$/, async (w) => {
  for (let i = 0; i < 40; i++) {
    const sw = wkvmJson('switch', 'get', w.switchKey);
    if (sw.state === 'on') return;
    await Bun.sleep(250);
  }
  throw new Error(`${w.switchKey} did not come on within 10 s`);
});

step(/^a machine on input (\d) of the switch$/, (w, [, input]) => {
  w.machine = unique();
  w.ok(wkvm('machine', 'add', w.machine, '--input', `${w.switchKey}=${input}`));
  made.machines.push(w.machine);
});

step(/^a preset of input (\d) of the switch$/, (w, [, input]) => {
  w.preset = unique();
  w.ok(wkvm('preset', 'add', w.preset, '--input', `${w.switchKey}=${input}`));
  made.presets.push(w.preset);
});

// ---- When ----

step(/^wkvm lists the switches$/, (w) => {
  w.ok(wkvm('switches'));
});

step(/^wkvm lists the (machines|presets)$/, (w, [, noun]) => {
  w.ok(wkvm(noun!));
});

step(/^wkvm switches it to "([^"]+)"( and waits)?$/, (w, [, input, waits]) => {
  w.last = wkvm('switch', w.switchKey, input!, ...(waits ? ['--wait'] : []));
});

step(/^wkvm switches all to the machine( and waits)?$/, (w, [, waits]) => {
  w.last = wkvm('all', w.machine, ...(waits ? ['--wait'] : []));
});

step(/^wkvm applies the preset( and waits)?$/, (w, [, waits]) => {
  w.last = wkvm('apply', w.preset, ...(waits ? ['--wait'] : []));
});

step(
  /^wkvm checks its login( with a token the server doesn't know)?$/,
  (w, [, unknown]) => {
    w.last = unknown
      ? wkvm('login', '--check', '--token', `olve-webkvm_${'0'.repeat(32)}`)
      : wkvm('login', '--check');
  },
);

step(/^wkvm waits for that request$/, (w) => {
  w.last = wkvm('wait', w.request);
});

step(/^wkvm gets the (switch|machine)$/, (w, [, noun]) => {
  w.last = wkvm(noun!, 'get', noun === 'switch' ? w.switchKey : w.machine);
});

step(/^wkvm sets the machine's expected signal from the current one$/, (w) => {
  w.last = wkvm('machine', 'set', w.machine, '--expect-current');
});

step(/^wkvm clears the machine's expected signal$/, (w) => {
  w.ok(wkvm('machine', 'set', w.machine, '--clear-expected'));
});

step(/^wkvm moves the machine to input (\d) of the switch$/, (w, [, input]) => {
  w.ok(wkvm('machine', 'set', w.machine, '--input', `${w.switchKey}=${input}`));
});

// ---- Then ----

step(/^wkvm exits (\d+)$/, (w, [, code]) => {
  expect({ code: w.last.code, out: w.last.stdout + w.last.stderr }).toMatchObject({
    code: Number(code),
  });
});

step(/^wkvm says "([^"]+)"$/, (w, [, text]) => {
  expect(w.last.stdout + w.last.stderr).toContain(text!.replace('<switch>', w.switchKey));
});

step(/^wkvm doesn't say "([^"]+)"$/, (w, [, text]) => {
  expect(w.last.stdout + w.last.stderr).not.toContain(
    text!.replace('<switch>', w.switchKey),
  );
});

step(/^the list shows the switch with "([^"]+)"$/, (w, [, text]) => {
  const line = w.last.stdout.split('\n').find((l) => l.startsWith(w.switchKey));
  expect(line).toBeDefined();
  expect(line!).toContain(text!);
});

step(/^the list shows the (machine|preset) with "([^"]+)"$/, (w, [, kind, text]) => {
  const name = kind === 'machine' ? w.machine : w.preset;
  const line = w.last.stdout.split('\n').find((l) => l.startsWith(name));
  expect(line).toBeDefined();
  expect(line!).toContain(text!.replace('<switch>', w.switchKey));
});

step(/^wkvm exits (\d+) and says "([^"]+)"$/, (w, [, code, text]) => {
  expect({ code: w.last.code, out: w.last.stdout + w.last.stderr }).toMatchObject({
    code: Number(code),
  });
  expect(w.last.stdout + w.last.stderr).toContain(text!);
});

step(/^wkvm exits 0 and prints a request id$/, (w) => {
  expect(w.last.code).toBe(0);
  w.request = w.last.stdout.trim();
  expect(w.request).toMatch(/^[0-9a-f-]{36}$/);
});

step(/^the switch shows input (\d)$/, (w, [, input]) => {
  expect(wkvmJson('switch', 'get', w.switchKey).activeInput).toBe(Number(input));
});
