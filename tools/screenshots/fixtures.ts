/**
 * What the fake API answers, by `"METHOD /path"`; a view's own `api` goes over it. A call nothing answers fails the
 * run, naming it. Written by hand from the contract (src/spec/), like the API tests' wire shapes: the approved mock's
 * three switches (one of them unavailable), its machines and presets, and the desk's serial log.
 */
export const DESK = '0b5c6f1e-2f4a-4c37-9a51-6d1f3c2b8e01';
export const RACK = '7d2e9a40-51c3-4b8e-8f06-2a9b4c7e1d52';
export const USB = 'e3a17c55-08d9-4f62-b2c4-9e5a1d6f0b83';

type Source = 'unknown' | 'none' | 'detected' | 'receiving';

// A signal the log hasn't told anything of; the desk's output and its active input's link, as fortress's at 4K120.
const unknownSignal = {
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
const deskOutput = {
  ...unknownSignal,
  vic: 118,
  resolution: { width: 3840, height: 2160 },
  refreshHz: 120,
  colorFormat: 'ycbcr444',
  colorDepth: 24,
  link: 'frl',
  frlRate: 2,
};
const deskLink = { ...unknownSignal, vic: 118, link: 'frl', frlRate: 2, dsc: true };

const inputs = (
  labels: (string | null)[],
  sources: Source[],
  active: number | null = null,
) =>
  labels.map((label, i) => ({
    input: i + 1,
    label,
    source: sources[i] ?? 'unknown',
    signal: i + 1 === active ? deskLink : unknownSignal,
  }));

const receiving: Source[] = ['receiving', 'receiving', 'receiving', 'none'];

const switches = [
  {
    id: DESK,
    key: 'desk-kvm',
    name: 'Desk KVM',
    inputCount: 4,
    readsState: true,
    connection: { kind: 'esphome', address: 'http://desk-kvm.lan' },
    state: 'on',
    activeInput: 2,
    inputs: inputs(['Workstation', 'Laptop', 'Mini PC', null], receiving, 2),
    output: 'transmitting',
    outputSignal: deskOutput,
    outputFailure: null,
    signalCheck: null,
  },
  {
    id: RACK,
    key: 'rack-kvm',
    name: 'Rack KVM',
    inputCount: 4,
    readsState: true,
    connection: {
      kind: 'device',
      deviceId: 'c41f0e7a-93b2-4d58-a6e1-5f2d8b3c9a07',
      firmware: '0.1.0',
      updateAvailable: null,
      needsSetup: false,
    },
    state: 'unavailable',
    activeInput: null,
    inputs: inputs(
      ['Server A', 'Server B', 'NAS', null],
      ['unknown', 'unknown', 'unknown', 'unknown'],
    ),
    output: 'unknown',
    outputSignal: unknownSignal,
    outputFailure: null,
    signalCheck: null,
  },
  {
    id: USB,
    key: 'usb-switch',
    name: 'USB Switch',
    inputCount: 4,
    readsState: true,
    connection: { kind: 'esphome', address: 'http://usb-switch.lan' },
    state: 'on',
    activeInput: 2,
    inputs: inputs(['Workstation', 'Laptop', 'Mini PC', null], receiving),
    output: 'transmitting',
    outputSignal: unknownSignal,
    outputFailure: null,
    signalCheck: null,
  },
];

const on = (...targets: [string, number][]) =>
  targets.map(([switchId, input]) => ({ switchId, input }));

const log = [
  'KC_KVM8401BA_GSV6705_APMCC_4X1_1L',
  'Port4:PlugTxReset',
  'Port4:PlugTxHpdAntiDither',
  'Port4:PlugTxEdid',
  'Port4:PlugTxTransmitVideo',
  'Port3:PlugRxDetect',
  'Port3:RxReceiving',
  'Port2:PlugRxDetect',
  'Port2:RxReceiving',
  'Port1:PlugRxDetect',
  'Port1:RxReceiving',
  '--------------Port0 Power Down-----------',
  'Routing Change Port2=>TxA',
].map((text, i) => ({
  id: `5e11-${i + 1}`,
  source: 'serial',
  text,
  receivedAt: new Date(Date.UTC(2026, 11, 8, 11, 58, 2 * i)).toISOString(),
}));

export const api: Record<string, unknown> = {
  'GET /api/switches': switches,
  'GET /api/machines': [
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000001',
      name: 'Laptop',
      inputs: on([DESK, 2], [USB, 2]),
      expectedSignals: [
        {
          switchId: DESK,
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
      ],
      signalChecks: [
        {
          switchId: DESK,
          input: 2,
          machineId: 'a1e0c3d2-0000-4000-8000-000000000001',
          status: 'ok',
          mismatches: [],
        },
      ],
    },
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000002',
      name: 'Mini PC',
      inputs: on([DESK, 3], [USB, 3]),
      expectedSignals: [],
      signalChecks: [],
    },
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000003',
      name: 'Server A',
      inputs: on([RACK, 1]),
      expectedSignals: [],
      signalChecks: [],
    },
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000004',
      name: 'Workstation',
      inputs: on([DESK, 1], [USB, 1]),
      expectedSignals: [],
      signalChecks: [],
    },
  ],
  'GET /api/presets': [
    {
      id: 'b2f1d4e3-0000-4000-8000-000000000001',
      name: 'Laptop video, workstation USB',
      inputs: on([DESK, 2], [USB, 1]),
    },
    {
      id: 'b2f1d4e3-0000-4000-8000-000000000002',
      name: 'Rack console',
      inputs: on([DESK, 3], [RACK, 1], [USB, 3]),
    },
    {
      id: 'b2f1d4e3-0000-4000-8000-000000000003',
      name: 'Work',
      inputs: on([DESK, 1], [USB, 1]),
    },
  ],
  [`GET /api/switches/${DESK}/log`]: { lines: log, complete: true },
};
