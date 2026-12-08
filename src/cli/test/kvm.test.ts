import { beforeAll, describe, expect, test } from 'bun:test';
import { waitSettings } from '../src/wait';
import { fakeFetch, wkvm, type Recorded } from './helpers';

const KVM = '00000000-0000-4000-8000-000000000001';
const USB = '00000000-0000-4000-8000-000000000002';
const sw = (
  id: string,
  key: string,
  activeInput: number | null,
  labels: Record<number, string> = {},
) => ({
  id,
  key,
  name: key,
  inputCount: 2,
  readsState: true,
  connection: { kind: 'esphome', address: 'http://kvm.invalid' },
  state: activeInput === null ? 'unavailable' : 'on',
  activeInput,
  inputs: [1, 2].map((input) => ({
    input,
    label: labels[input] ?? null,
    source: 'unknown',
  })),
  output: 'unknown',
});
const SWITCHES = [sw(KVM, 'desk-kvm', 1, { 2: 'Work PC' }), sw(USB, 'desk-switch', 1)];
const request = (
  id: string,
  switchId: string,
  input: number,
  status: string,
  problem?: object,
) => ({
  requestId: id,
  switchId,
  input,
  status,
  ...(problem ? { problem } : {}),
  createdAt: '2026-12-09T10:00:00Z',
  updatedAt: '2026-12-09T10:00:01Z',
});

beforeAll(() => {
  waitSettings.fallbackMs = 5;
  waitSettings.reconnectMs = 5;
});

/** The API: switches, an idle event stream, and `extra` for the rest. */
function api(extra: (r: Recorded) => object | undefined) {
  return fakeFetch((r) => {
    const answer = extra(r);
    if (answer) return answer;
    if (r.path === '/api/switches') return { body: SWITCHES };
    if (r.path === '/api/events')
      return { stream: ['id: e-1\ndata: {"type":"hello","epoch":"e"}\n\n'] };
    return { status: 404, body: [{ message: `unexpected ${r.method} ${r.path}` }] };
  });
}

const T = ['--token', 't'];

describe('wkvm switch', () => {
  test('lists the switches with their inputs; --json prints the payload', async () => {
    const { fetch } = api(() => undefined);
    const out = await wkvm(['switches', ...T], { fetch });
    expect(out.code).toBe(0);
    expect(out.stdout).toContain('desk-kvm');
    expect(out.stdout).toContain('*1: unknown, 2 Work PC: unknown');
    const json = await wkvm(['switch', 'list', '--json', ...T], { fetch });
    expect(JSON.parse(json.stdout)).toEqual(SWITCHES);
  });

  test('an input by its label; without --wait it prints the request id once accepted', async () => {
    const { fetch, requests } = api((r) =>
      r.method === 'POST' ? { status: 202, body: { requestId: 'r-1' } } : undefined,
    );
    const out = await wkvm(['switch', 'desk-kvm', 'work pc', ...T], { fetch });
    expect(out.code).toBe(0);
    expect(out.stdout).toBe('r-1\n');
    const post = requests.find((r) => r.method === 'POST')!;
    expect(post.path).toBe(`/api/switches/${KVM}/requests`);
    expect(post.body).toEqual({ input: 2 });
    expect(requests.some((r) => r.path === '/api/events')).toBe(false);
  });

  test('`switch to` is the same, and reaches a switch keyed like a verb', async () => {
    const { fetch } = api((r) =>
      r.method === 'POST' ? { status: 202, body: { requestId: 'r-1' } } : undefined,
    );
    expect((await wkvm(['switch', 'to', 'desk-kvm', '1', ...T], { fetch })).stdout).toBe(
      'r-1\n',
    );
  });

  test('an input the switch lacks is a usage error, before any request', async () => {
    const { fetch, requests } = api(() => undefined);
    const out = await wkvm(['switch', 'desk-kvm', '3', ...T], { fetch });
    expect(out.code).toBe(2);
    expect(out.stderr).toContain("'desk-kvm' has inputs 1 to 2, not 3.");
    expect(requests.every((r) => r.method === 'GET')).toBe(true);
  });

  test.each([
    ['done', 0],
    ['superseded', 1],
    ['failed', 1],
  ])('--wait: a request ending %s exits %d', async (status, code) => {
    let polls = 0;
    const { fetch } = api((r) => {
      if (r.method === 'POST') return { status: 202, body: { requestId: 'r-1' } };
      if (r.path === '/api/switch-requests/r-1')
        return {
          body: request(
            'r-1',
            KVM,
            2,
            ++polls < 2 ? 'pressing' : status,
            status === 'failed' ? { message: 'The XIAO did not answer.' } : undefined,
          ),
        };
      return undefined;
    });
    const out = await wkvm(['switch', 'desk-kvm', '2', '--wait', ...T], { fetch });
    expect(out.code).toBe(code);
    expect(out.stdout).toContain(
      status === 'failed' ? 'failed: The XIAO did not answer.' : status,
    );
  });

  test('--wait gives up at --timeout with 124', async () => {
    const { fetch } = api((r) => {
      if (r.method === 'POST') return { status: 202, body: { requestId: 'r-1' } };
      if (r.path === '/api/switch-requests/r-1')
        return { body: request('r-1', KVM, 2, 'pending') };
      return undefined;
    });
    const out = await wkvm(
      ['switch', 'desk-kvm', '2', '--wait', '--timeout', '30ms', ...T],
      { fetch },
    );
    expect(out.code).toBe(124);
  });

  test('a switch that is off is refused at once with its tag (exit 1)', async () => {
    const { fetch } = api((r) =>
      r.method === 'POST'
        ? { status: 503, body: [{ message: 'desk-kvm is off.', tags: ['kvm-off'] }] }
        : undefined,
    );
    const out = await wkvm(['switch', 'desk-kvm', '2', '--wait', ...T], { fetch });
    expect(out.code).toBe(1);
    expect(out.stderr).toBe('error: desk-kvm is off. [kvm-off]');
  });

  test('with --wait a starting switch is tried again; without it, it is refused', async () => {
    let posts = 0;
    const reply = (r: Recorded) => {
      if (r.method === 'POST')
        return ++posts === 1
          ? {
              status: 503,
              headers: { 'Retry-After': '3' },
              body: [{ message: 'Starting.', tags: ['kvm-starting'] }],
            }
          : { status: 202, body: { requestId: 'r-1' } };
      if (r.path === '/api/switch-requests/r-1')
        return { body: request('r-1', KVM, 2, 'done') };
      return undefined;
    };
    const waited = await wkvm(['switch', 'desk-kvm', '2', '--wait', ...T], {
      fetch: api(reply).fetch,
    });
    expect(waited.code).toBe(0);
    expect(posts).toBe(2);
    posts = 0;
    const once = await wkvm(['switch', 'desk-kvm', '2', ...T], {
      fetch: api(reply).fetch,
    });
    expect(once.code).toBe(1);
    expect(once.stderr).toContain('[kvm-starting]');
    expect(once.stderr).toContain('Retry after 3 s.');
  });
});

describe('machines and presets', () => {
  const MACHINE = {
    id: 'm-1',
    name: 'Work',
    inputs: [
      { switchId: KVM, input: 2 },
      { switchId: USB, input: 2 },
    ],
  };

  test('wkvm all <machine> --wait: a superseded switch does not fail the batch, a failed one does', async () => {
    for (const [second, code] of [
      ['superseded', 0],
      ['failed', 1],
    ] as const) {
      const { fetch, requests } = api((r) => {
        if (r.path === '/api/machines') return { body: [MACHINE] };
        if (r.method === 'POST')
          return {
            status: 202,
            body: {
              requests: [
                { switchId: KVM, input: 2, requestId: 'a' },
                { switchId: USB, input: 2, requestId: 'b' },
              ],
            },
          };
        if (r.path === '/api/switch-requests/a')
          return { body: request('a', KVM, 2, 'done') };
        if (r.path === '/api/switch-requests/b')
          return { body: request('b', USB, 2, second) };
        return undefined;
      });
      const out = await wkvm(['all', 'work', '--wait', ...T], { fetch });
      expect(out.code).toBe(code);
      expect(requests.find((r) => r.method === 'POST')!.path).toBe(
        '/api/machines/m-1/requests',
      );
    }
  });

  test('wkvm preset add --current saves the inputs the switches show', async () => {
    const { fetch, requests } = api((r) =>
      r.method === 'POST' && r.path === '/api/presets'
        ? { status: 201, body: { id: 'p-1', name: 'Now', inputs: [] } }
        : undefined,
    );
    const out = await wkvm(['preset', 'add', 'Now', '--current', ...T], { fetch });
    expect(out.code).toBe(0);
    const post = requests.find((r) => r.method === 'POST')!;
    expect(post.body).toEqual({
      name: 'Now',
      inputs: [
        { switchId: KVM, input: 1 },
        { switchId: USB, input: 1 },
      ],
    });
    expect(post.headers.get('Idempotency-Key')).toBeTruthy();
  });

  test('wkvm machine add resolves --input <switch>=<label>', async () => {
    const { fetch, requests } = api((r) =>
      r.method === 'POST' ? { status: 201, body: MACHINE } : undefined,
    );
    const out = await wkvm(
      [
        'machine',
        'add',
        'Work',
        '--input',
        'desk-kvm=Work PC',
        '--input',
        'desk-switch=2',
        ...T,
      ],
      {
        fetch,
      },
    );
    expect(out.code).toBe(0);
    expect(requests.find((r) => r.method === 'POST')!.body).toEqual({
      name: 'Work',
      inputs: [
        { switchId: KVM, input: 2 },
        { switchId: USB, input: 2 },
      ],
    });
  });

  test('wkvm apply <preset> finds it by name in any case, and prints a request per switch', async () => {
    const { fetch } = api((r) => {
      if (r.path === '/api/presets')
        return { body: [{ id: 'p-1', name: 'Evening', inputs: [] }] };
      if (r.method === 'POST')
        return {
          status: 202,
          body: { requests: [{ switchId: KVM, input: 1, requestId: 'a' }] },
        };
      return undefined;
    });
    const out = await wkvm(['apply', 'EVENING', ...T], { fetch });
    expect(out.code).toBe(0);
    expect(out.stdout).toContain('desk-kvm');
    expect(out.stdout).toContain('a');
  });
});

describe('the log and devices', () => {
  test('wkvm log prints the lines; --source filters them', async () => {
    const { fetch } = api((r) =>
      r.path.startsWith(`/api/switches/${KVM}/log`)
        ? {
            body: {
              complete: true,
              lines: [
                {
                  id: '1',
                  source: 'serial',
                  text: 'PortN:Lock',
                  receivedAt: '2026-12-09T10:00:00Z',
                },
                {
                  id: '2',
                  source: 'xiao',
                  text: 'pressed 2',
                  receivedAt: '2026-12-09T10:00:01Z',
                },
              ],
            },
          }
        : undefined,
    );
    const all = await wkvm(['log', 'desk-kvm', ...T], { fetch });
    expect(all.stdout).toContain('PortN:Lock');
    expect(all.stdout).toContain('pressed 2');
    const serial = await wkvm(['log', 'desk-kvm', '--source', 'serial', ...T], { fetch });
    expect(serial.stdout).not.toContain('pressed 2');
  });

  test('wkvm device add prints the setup code and link host, and how to confirm', async () => {
    const { fetch, requests } = api((r) =>
      r.path === '/api/device-setups'
        ? {
            status: 201,
            body: {
              id: 's-1',
              key: 'desk-kvm-2',
              name: 'Desk',
              inputCount: 4,
              readsState: true,
              status: 'waiting',
              expiresAt: '2026-12-09T10:30:00Z',
              device: null,
              attemptsLeft: 3,
              setupCode: 'ABCD-EFGH',
              linkHost: 'kvm-link.ovea.pro',
            },
          }
        : undefined,
    );
    const out = await wkvm(
      [
        'device',
        'add',
        'desk-kvm-2',
        '--name',
        'Desk',
        '--inputs',
        '4',
        '--reads-state',
        ...T,
      ],
      {
        fetch,
      },
    );
    expect(out.code).toBe(0);
    expect(out.stdout).toContain('ABCD-EFGH');
    expect(out.stdout).toContain('kvm-link.ovea.pro');
    expect(out.stdout).toContain('wkvm device confirm s-1 <code>');
    expect(requests[0]!.body).toEqual({
      key: 'desk-kvm-2',
      name: 'Desk',
      inputCount: 4,
      readsState: true,
    });
  });
});
