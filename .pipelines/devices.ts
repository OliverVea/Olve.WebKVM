import {
  HelmRelease,
  implement,
  serviceUrl,
  Source,
  step,
  type Ctx,
} from '@olivervea/pipelines';
import {
  BETA_TOKEN,
  DEVICE_ROLLOUT,
  DEVICE_UPDATES,
  PROD_DEVICE_TOKEN,
  PROD_DEVICES,
} from './config';

/** What GET /api/switches/{id}/device answers (src/spec/switches.tsp, DeviceStatus). */
interface DeviceStatus {
  connected: boolean;
  firmware: string;
  boot: {
    bootId: string;
    resetReason: string;
    onTrial: boolean;
    trialEndsAt: string | null;
    appSha256: string | null;
    bootloaderSha256: string | null;
    minFreeHeapBytes: number | null;
  } | null;
  update: { version: string; phase: string; reason: string | null } | null;
}

interface Switch {
  id: string;
  key: string;
  readsState: boolean;
  activeInput: number | null;
  connection: { kind: string };
}

/** What the device must report on trial for the image to be kept. */
export interface DeviceExpectations {
  /** Bootloader SHA-256s the unit may run; empty = any (it is reported, not checked). */
  bootloaders: string[];
  minFreeHeapBytes: number;
  /** The prod test: the input before and after the restart match, and JP1 agrees with the serial log. */
  switchChecks: boolean;
}

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));

export class WebKvm {
  constructor(
    private readonly base: string,
    private readonly token: string,
  ) {}

  async call<T>(
    method: string,
    path: string,
    ok = [200, 202],
  ): Promise<{ status: number; body: T }> {
    const res = await fetch(this.base + path, {
      method,
      headers: { Authorization: `Bearer ${this.token}`, Accept: 'application/json' },
    });
    const text = await res.text();
    if (!ok.includes(res.status))
      throw new Error(`${method} ${path}: HTTP ${res.status} ${text.slice(0, 300)}`);
    return { status: res.status, body: (text ? JSON.parse(text) : null) as T };
  }

  async waitFor(
    path: string,
    done: (s: DeviceStatus) => boolean,
    seconds: number,
    what: string,
  ) {
    const end = Date.now() + seconds * 1000;
    let last: DeviceStatus | null = null;
    while (Date.now() < end) {
      last = (await this.call<DeviceStatus>('GET', path)).body;
      if (done(last)) return last;
      await sleep(2000);
    }
    throw new Error(`${what}: still ${JSON.stringify(last)}`);
  }
}

// `Routing Change PortN=>TxA` selects input 4 − N on the KCEVE KVM (kvm-carrier README, "Read the active input").
async function serialInput(api: WebKvm, switchId: string): Promise<number | null> {
  const log = (
    await api.call<{ lines: { source: string; text: string }[] }>(
      'GET',
      `/api/switches/${switchId}/log`,
    )
  ).body;
  const routed = log.lines
    .filter((l) => l.source === 'serial' && /^Routing Change Port[0-3]=>TxA/.test(l.text))
    .at(-1);
  return routed ? 4 - Number(routed.text['Routing Change Port'.length]) : null;
}

/**
 * Updates one switch's device to the image this service ships, held on trial: it waits for the device to come
 * back on it, checks what it reports, and confirms it, or rejects it and throws. Returns false when the device runs
 * that image already.
 */
export async function updateDevice(
  ctx: Ctx,
  api: WebKvm,
  key: string,
  shipped: { version: string; sha256: string },
  expect: DeviceExpectations,
): Promise<boolean> {
  const switches = (await api.call<Switch[]>('GET', '/api/switches')).body;
  const sw = switches.find((s) => s.key === key);
  if (!sw || sw.connection.kind !== 'device')
    throw new Error(`no device switch '${key}'`);
  const path = `/api/switches/${sw.id}/device`;
  const before = (await api.call<DeviceStatus>('GET', path)).body;
  if (before.boot?.onTrial)
    throw new Error(`${key}'s image ${before.firmware} is on trial already`);
  if (before.firmware === shipped.version) {
    ctx.log('already on the shipped firmware', { key, version: shipped.version });
    return false;
  }
  if (!before.connected) throw new Error(`${key}'s device is not connected`);
  const inputBefore = sw.activeInput;

  const offered = await api.call<unknown>('POST', `${path}/update?hold=true`, [202, 409]);
  if (offered.status === 409)
    throw new Error(`${key} refused the update: ${JSON.stringify(offered.body)}`);
  ctx.log('update offered, held', { key, from: before.firmware, to: shipped.version });
  const trial = await api.waitFor(
    path,
    (s) =>
      ['trial', 'failed', 'rolledBack', 'confirmed', 'rejected'].includes(
        s.update?.phase ?? '',
      ),
    600,
    `${key}'s update`,
  );
  if (trial.update?.phase !== 'trial')
    throw new Error(
      `${key}'s update ended ${trial.update?.phase}: ${trial.update?.reason}`,
    );
  // firmware-status comes after welcome, health within a minute.
  const status = await api.waitFor(
    path,
    (s) => s.boot?.appSha256 != null && s.boot.minFreeHeapBytes != null,
    90,
    `${key}'s report`,
  );
  const boot = status.boot!;

  const problems: string[] = [];
  if (status.firmware !== shipped.version) problems.push(`runs ${status.firmware}`);
  if (boot.appSha256 !== shipped.sha256)
    problems.push(`app ${boot.appSha256}, shipped ${shipped.sha256}`);
  if (
    expect.bootloaders.length &&
    !expect.bootloaders.includes(boot.bootloaderSha256 ?? '')
  )
    problems.push(
      `bootloader ${boot.bootloaderSha256}, expected one of ${expect.bootloaders.join(', ')}`,
    );
  if ((boot.minFreeHeapBytes ?? 0) < expect.minFreeHeapBytes)
    problems.push(
      `lowest free heap ${boot.minFreeHeapBytes} < ${expect.minFreeHeapBytes}`,
    );
  if (boot.resetReason !== 'software') problems.push(`reset reason ${boot.resetReason}`);
  if (expect.switchChecks && sw.readsState) {
    const after = (await api.call<Switch>('GET', `/api/switches/${sw.id}`)).body;
    if (after.activeInput !== inputBefore)
      problems.push(
        `input ${after.activeInput} after the restart, ${inputBefore} before`,
      );
    const serial = await serialInput(api, sw.id);
    if (serial === null)
      ctx.log(
        'no Routing Change line in the switch log: JP1 against the serial log is inconclusive',
        { key },
      );
    else if (serial !== after.activeInput)
      problems.push(`JP1 says input ${after.activeInput}, the serial log ${serial}`);
  }
  ctx.log('on trial', {
    key,
    bootloaderSha256: boot.bootloaderSha256,
    minFreeHeapBytes: boot.minFreeHeapBytes,
    problems,
  });

  if (problems.length) {
    await api.call('POST', `${path}/reject`, [202, 409, 503]);
    const back = await api.waitFor(
      path,
      (s) => s.connected && s.firmware !== shipped.version,
      300,
      `${key} back on its old image`,
    );
    throw new Error(
      `${key}: rejected the new image, back on ${back.firmware}: ${problems.join('; ')}`,
    );
  }
  await api.call('POST', `${path}/confirm`, [202]);
  await api.waitFor(
    path,
    (s) => s.update?.phase === 'confirmed' && s.boot?.onTrial === false,
    60,
    `${key}'s confirm`,
  );
  ctx.log('confirmed', { key, version: shipped.version });
  return true;
}

/**
 * The beta device: a real XIAO on beta, reached over Wi-Fi only. Beta updates it to the image this run ships, held,
 * checks the version, the app and bootloader hashes, the heap and the reset reason, then confirms it or rejects it
 * (and fails). Each push's run updates it again from the image the last one left, so every run is also a second
 * update from a new image. Skipped while `deviceUpdates.beta` is unset.
 */
export const betaDevice = implement(
  step({
    name: 'beta-device',
    description:
      "Updates beta's real device switch (deviceUpdates.beta.switch) to the shipped firmware, held on trial: checks the version, the app and bootloader SHA-256, the lowest free heap and the reset reason, then confirms it, or rejects it and fails. Skipped while deviceUpdates.beta is unset.",
    image: 'alpine:3.22',
    input: { firmware: Source, release: HelmRelease },
    secrets: [BETA_TOKEN],
    config: [DEVICE_UPDATES],
    timeoutSeconds: 1200,
  }),
  async ({ firmware, release }, ctx) => {
    const beta = ctx.config.deviceUpdates?.beta;
    if (!beta) return ctx.skip('deviceUpdates.beta is unset');
    const tree = await ctx.files.fetch(firmware.tree);
    const shipped = await ctx.readJson<{ version: string; sha256: string }>(
      `${tree}/firmware/dist/firmware.json`,
    );
    const api = new WebKvm(release.url ?? serviceUrl(release), ctx.secrets.BETA_TOKEN);
    await updateDevice(ctx, api, beta.switch, shipped, {
      bootloaders: beta.bootloaders,
      minFreeHeapBytes: beta.minFreeHeapBytes,
      switchChecks: false,
    });
  },
);

/**
 * Prod's devices, after prod-test: each unit in `prodDevices.units` in turn, the first being the canary (never the
 * USB switch), updated held and checked as on beta, plus the prod test without presses: the input before and after
 * the restart match, and JP1 agrees with the serial log's last `Routing Change`. A unit that fails is rejected
 * (back on its old image) and the rest are left alone. Every update restarts that switch's controller-side XIAO.
 */
export const prodDevices = implement(
  step({
    name: 'prod-devices',
    description:
      "Updates prod's device switches (prodDevices.units) in order, canary first and never the USB switch first: each held on trial, checked as beta-device does plus the input across the restart and JP1 against the serial log, then confirmed; the first failure is rejected and stops the rest. Skipped while prodDevices is unset.",
    image: 'alpine:3.22',
    input: { firmware: Source, release: HelmRelease },
    secrets: [PROD_DEVICE_TOKEN],
    config: [PROD_DEVICES, DEVICE_ROLLOUT],
    timeoutSeconds: 3600,
  }),
  async ({ firmware, release }, ctx) => {
    const prod = ctx.config.prodDevices;
    if (!prod) return ctx.skip('prodDevices is unset');
    if (!ctx.config.deviceRollout)
      throw new Error(
        'prodDevices is set but deviceRollout is not: prod has no token for it',
      );
    if (prod.units[0] === prod.usbSwitch)
      throw new Error('the USB switch is never the canary');
    const tree = await ctx.files.fetch(firmware.tree);
    const shipped = await ctx.readJson<{ version: string; sha256: string }>(
      `${tree}/firmware/dist/firmware.json`,
    );
    const api = new WebKvm(
      release.url ?? serviceUrl(release),
      ctx.secrets.PROD_DEVICE_TOKEN,
    );
    for (const key of prod.units) {
      await updateDevice(ctx, api, key, shipped, {
        bootloaders: prod.bootloaders[key] ?? [],
        minFreeHeapBytes: prod.minFreeHeapBytes,
        switchChecks: true,
      });
    }
  },
);
