/**
 * What the fake API answers, by `"METHOD /path"`; a view's own `api` goes over it. A call nothing answers fails the
 * run, naming it. Written by hand from the contract (src/spec/), like the API tests' wire shapes: the approved mock's
 * three switches (one of them unavailable), its machines and profiles, and the desk's serial log.
 */
export const DESK = '0b5c6f1e-2f4a-4c37-9a51-6d1f3c2b8e01';
export const RACK = '7d2e9a40-51c3-4b8e-8f06-2a9b4c7e1d52';
export const USB = 'e3a17c55-08d9-4f62-b2c4-9e5a1d6f0b83';

type Source = 'unknown' | 'none' | 'detected' | 'receiving';

const inputs = (labels: (string | null)[], sources: Source[]) =>
  labels.map((label, i) => ({ input: i + 1, label, source: sources[i] ?? 'unknown' }));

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
    inputs: inputs(['Workstation', 'Laptop', 'Mini PC', null], receiving),
    output: 'transmitting',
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
    },
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000002',
      name: 'Mini PC',
      inputs: on([DESK, 3], [USB, 3]),
    },
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000003',
      name: 'Server A',
      inputs: on([RACK, 1]),
    },
    {
      id: 'a1e0c3d2-0000-4000-8000-000000000004',
      name: 'Workstation',
      inputs: on([DESK, 1], [USB, 1]),
    },
  ],
  'GET /api/profiles': [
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
