/**
 * What the fake API answers, by `"METHOD /path"`; a view's own `api` goes over it. A call nothing answers fails the
 * run, naming it. Written by hand from the contract (src/spec/), like the API tests' wire shapes.
 */
export const api: Record<string, unknown> = {
  'GET /api/switches': [
    {
      id: '0b5c6f1e-2f4a-4c37-9a51-6d1f3c2b8e01',
      key: 'desk',
      name: 'Desk',
      inputCount: 4,
      connection: { kind: 'esphome', address: 'http://desk-kvm.lan' },
      readsState: true,
      state: 'on',
      activeInput: 2,
    },
    {
      id: '7d2e9a40-51c3-4b8e-8f06-2a9b4c7e1d52',
      key: 'media',
      name: 'Media',
      inputCount: 2,
      connection: {
        kind: 'device',
        deviceId: 'c41f0e7a-93b2-4d58-a6e1-5f2d8b3c9a07',
        firmware: '0.1.0',
        needsSetup: false,
      },
      readsState: true,
      state: 'off',
    },
    {
      id: 'e3a17c55-08d9-4f62-b2c4-9e5a1d6f0b83',
      key: 'lab',
      name: 'Lab',
      inputCount: 4,
      connection: { kind: 'esphome', address: 'http://lab-kvm.lan' },
      readsState: false,
      state: 'unavailable',
    },
  ],
};
