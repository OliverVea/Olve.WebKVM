import { describe, expect, test } from 'bun:test';
import { fakeFetch, wkvm, type Recorded } from './helpers';

const KVM = '00000000-0000-4000-8000-000000000001';
const FORTRESS = '00000000-0000-4000-8000-0000000000f1';
const T = ['--token', 't'];

const unknown = {
  vic: null,
  resolution: null,
  refreshHz: null,
  colorFormat: null,
  colorDepth: null,
  link: null,
  frlRate: null,
  dsc: null,
  quantization: null,
  dynamicRange: null,
};
const picture = (colorFormat: string, link: string) => ({
  ...unknown,
  vic: 118,
  resolution: { width: 3840, height: 2160 },
  refreshHz: 120,
  colorFormat,
  colorDepth: 24,
  link,
  frlRate: link === 'frl' ? 2 : null,
});
const FRL = { ...unknown, vic: 118, link: 'frl', frlRate: 2, dsc: true };
const TMDS = { ...unknown, vic: 118, link: 'tmds', dsc: false };
const DEGRADED = {
  switchId: KVM,
  input: 1,
  machineId: FORTRESS,
  status: 'degraded',
  mismatches: [
    {
      field: 'colorFormat',
      expected: '4:4:4',
      actual: '4:2:0',
      reason: '4:2:0 instead of 4:4:4',
      hint: 'Replug the HDMI cable at the PC.',
    },
    {
      field: 'link',
      expected: 'FRL',
      actual: 'TMDS',
      reason: 'TMDS instead of FRL',
      hint: 'Replug the HDMI cable at the PC.',
    },
  ],
};

function kvm(input1: object, output: object, signalCheck: object | null = null) {
  return {
    id: KVM,
    key: 'desk-kvm',
    name: 'Desk KVM',
    inputCount: 2,
    readsState: true,
    connection: { kind: 'esphome', address: 'http://kvm.invalid' },
    state: 'on',
    activeInput: 1,
    inputs: [
      { input: 1, label: 'fortress', source: 'receiving', signal: input1 },
      { input: 2, label: null, source: 'none', signal: unknown },
    ],
    output: 'transmitting',
    outputSignal: output,
    signalCheck,
  };
}

function fortress(expectedSignals: object[], signalChecks: object[]) {
  return {
    id: FORTRESS,
    name: 'fortress',
    inputs: [{ switchId: KVM, input: 1 }],
    expectedSignals,
    signalChecks,
  };
}
const EXPECTED = [
  {
    switchId: KVM,
    signal: {
      resolution: { width: 3840, height: 2160 },
      refreshHz: 120,
      colorFormat: 'ycbcr444',
      colorDepth: 24,
      link: 'frl',
      frlRate: 2,
      dsc: true,
    },
  },
];

function api(
  sw: object,
  machine: object,
  extra: (r: Recorded) => object | undefined = () => undefined,
) {
  return fakeFetch((r) => {
    const answer = extra(r);
    if (answer) return answer;
    if (r.path === '/api/switches') return { body: [sw] };
    if (r.path === '/api/machines') return { body: [machine] };
    return { status: 404, body: [{ message: `unexpected ${r.method} ${r.path}` }] };
  });
}

describe('the HDMI signal', () => {
  test('switch get shows the active input: the picture from the output, the link and DSC from the input', async () => {
    const { fetch } = api(kvm(FRL, picture('ycbcr444', 'frl')), fortress([], []));
    const out = await wkvm(['switch', 'get', 'desk-kvm', ...T], { fetch });
    expect(out.code).toBe(0);
    expect(out.stdout).toContain('SIGNAL  3840x2160 120 Hz 4:4:4 24-bit FRL 2 DSC\n');
    expect(out.stdout).not.toContain('CHECK');
  });

  test('switch get says unknown when the log told nothing', async () => {
    const { fetch } = api(kvm(unknown, unknown), fortress([], []));
    expect((await wkvm(['switch', 'get', 'desk-kvm', ...T], { fetch })).stdout).toContain(
      'SIGNAL  unknown\n',
    );
  });

  test('switch get names the degraded machine, the reasons and the hint', async () => {
    const { fetch } = api(
      kvm(TMDS, picture('ycbcr420', 'tmds'), DEGRADED),
      fortress(EXPECTED, [DEGRADED]),
    );
    const out = await wkvm(['switch', 'get', 'desk-kvm', ...T], { fetch });
    expect(out.stdout).toContain('SIGNAL  3840x2160 120 Hz 4:2:0 24-bit TMDS no DSC\n');
    expect(out.stdout).toContain(
      'CHECK   fortress: degraded: 4:2:0 instead of 4:4:4; TMDS instead of FRL. Replug the HDMI cable at the PC.\n',
    );
  });

  test('machine get shows what it expects and its check', async () => {
    const { fetch } = api(
      kvm(TMDS, picture('ycbcr420', 'tmds'), DEGRADED),
      fortress(EXPECTED, [DEGRADED]),
    );
    const out = await wkvm(['machine', 'get', 'fortress', ...T], { fetch });
    expect(out.code).toBe(0);
    expect(out.stdout).toContain(
      'EXPECTED  desk-kvm: 3840x2160 120 Hz 4:4:4 24-bit FRL 2 DSC\n',
    );
    expect(out.stdout).toContain(
      'SIGNAL    desk-kvm: degraded: 4:2:0 instead of 4:4:4; TMDS instead of FRL. Replug the HDMI cable at the PC.\n',
    );
  });

  test('machine get without an expected signal', async () => {
    const { fetch } = api(kvm(FRL, picture('ycbcr444', 'frl')), fortress([], []));
    const out = await wkvm(['machine', 'get', 'fortress', ...T], { fetch });
    expect(out.stdout).toContain('EXPECTED  -\nSIGNAL    -\n');
  });

  test('machine set --expect-current asks the server, which takes the live signal; nothing else is sent', async () => {
    const { fetch, requests } = api(
      kvm(FRL, picture('ycbcr444', 'frl')),
      fortress([], []),
      (r) =>
        r.method === 'POST' &&
        r.path === `/api/machines/${FORTRESS}/expected-signals/current`
          ? { body: fortress(EXPECTED, []) }
          : undefined,
    );
    const out = await wkvm(['machine', 'set', 'fortress', '--expect-current', ...T], {
      fetch,
    });
    expect(out.code).toBe(0);
    expect(out.stdout).toBe('Saved fortress.\n');
    expect(
      requests.filter((r) => r.method !== 'GET').map((r) => `${r.method} ${r.path}`),
    ).toEqual([`POST /api/machines/${FORTRESS}/expected-signals/current`]);
  });

  test("machine set --expect-current exits 1 with the server's problem when no switch shows the signal", async () => {
    const { fetch } = api(kvm(unknown, unknown), fortress([], []), (r) =>
      r.method === 'POST'
        ? {
            status: 409,
            body: [
              {
                message:
                  "Machine 'fortress': no switch the machine sits on shows its signal now; switch to it and let its signal settle first.",
              },
            ],
          }
        : undefined,
    );
    const out = await wkvm(['machine', 'set', 'fortress', '--expect-current', ...T], {
      fetch,
    });
    expect(out.code).toBe(1);
    expect(out.stderr).toContain('no switch the machine sits on shows its signal');
  });

  test('machine set --clear-expected replaces the expected signals with none', async () => {
    const { fetch, requests } = api(
      kvm(FRL, picture('ycbcr444', 'frl')),
      fortress(EXPECTED, []),
      (r) => (r.method === 'PUT' ? { body: fortress([], []) } : undefined),
    );
    const out = await wkvm(['machine', 'set', 'fortress', '--clear-expected', ...T], {
      fetch,
    });
    expect(out.code).toBe(0);
    expect(requests.find((r) => r.method === 'PUT')!.body).toEqual({
      name: 'fortress',
      inputs: [{ switchId: KVM, input: 1 }],
      expectedSignals: [],
    });
  });

  test('a rename keeps the expected signals: the body leaves them out', async () => {
    const { fetch, requests } = api(
      kvm(FRL, picture('ycbcr444', 'frl')),
      fortress(EXPECTED, []),
      (r) => (r.method === 'PUT' ? { body: fortress(EXPECTED, []) } : undefined),
    );
    await wkvm(['machine', 'set', 'fortress', '--name', 'Fortress', ...T], { fetch });
    expect(requests.find((r) => r.method === 'PUT')!.body).toEqual({
      name: 'Fortress',
      inputs: [{ switchId: KVM, input: 1 }],
    });
  });

  test('--expect-current and --clear-expected together are a usage error', async () => {
    const { fetch, requests } = api(
      kvm(FRL, picture('ycbcr444', 'frl')),
      fortress([], []),
    );
    const out = await wkvm(
      ['machine', 'set', 'fortress', '--expect-current', '--clear-expected', ...T],
      { fetch },
    );
    expect(out.code).toBe(2);
    expect(requests.every((r) => r.method === 'GET')).toBe(true);
  });
});
