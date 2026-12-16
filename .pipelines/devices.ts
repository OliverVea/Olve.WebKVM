import {
  HelmRelease,
  implement,
  serviceUrl,
  Source,
  step,
  type Ctx,
} from '@olivervea/pipelines';
import {
  BETA_DEVICES,
  BETA_TOKEN,
  DEVICE_ROLLOUT,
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
  update: {
    version: string;
    phase: string;
    reason: string | null;
    startedAt: string;
  } | null;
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
  /** Held updates to the trial and rejected back before the one it keeps, each timed (see `transfers`). */
  transfers?: number;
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
    body?: unknown,
  ): Promise<{ status: number; body: T }> {
    const res = await fetch(this.base + path, {
      method,
      headers: {
        Authorization: `Bearer ${this.token}`,
        Accept: 'application/json',
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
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

const CRASHES = ['panic', 'watchdog'];

/**
 * `n` held updates in a row, each to its trial and rejected back to the old image, as tools/firmware-emu.py's
 * downloads case did on a fresh emulator: the TLS link reads and writes all through a transfer, so a race in it shows
 * up here. Each transfer's time (`sending` to `rebooting`) is logged. Returns what went wrong: a transfer that didn't
 * reach its trial, and every boot seen after a crash (WebKVM shows the reset reason of each boot), counted, not
 * stopped at, so it gives a rate.
 */
async function transfers(
  ctx: Ctx,
  api: WebKvm,
  key: string,
  path: string,
  old: string,
  n: number,
): Promise<string[]> {
  const problems: string[] = [];
  const crashes = new Map<string, string>();
  const seconds: number[] = [];
  const watch = (s: DeviceStatus) => {
    if (s.boot && CRASHES.includes(s.boot.resetReason))
      crashes.set(s.boot.bootId, s.boot.resetReason);
  };
  for (let i = 1; i <= n; i++) {
    const before = (await api.call<DeviceStatus>('GET', path)).body;
    watch(before);
    const offered = await api.call<unknown>(
      'POST',
      `${path}/update?hold=true`,
      [202, 409, 503],
    );
    if (offered.status !== 202) {
      problems.push(
        `transfer ${i}: the offer got HTTP ${offered.status} ${JSON.stringify(offered.body)}`,
      );
      await api.waitFor(
        path,
        (s) => {
          watch(s);
          return s.connected && !s.boot?.onTrial;
        },
        300,
        `${key} back`,
      );
      continue;
    }
    let sending: number | null = null;
    let rebooting: number | null = null;
    const end = Date.now() + 600_000;
    let st = before;
    for (;;) {
      st = (await api.call<DeviceStatus>('GET', path)).body;
      watch(st);
      const u = st.update;
      if (u && u.startedAt !== before.update?.startedAt) {
        if (u.phase === 'sending') sending ??= Date.now();
        if (u.phase === 'rebooting') rebooting ??= Date.now();
        if (['trial', 'failed', 'rolledBack', 'rejected', 'confirmed'].includes(u.phase))
          break;
      }
      if (Date.now() > end)
        throw new Error(`${key}'s transfer ${i}: still ${JSON.stringify(st)}`);
      await sleep(1000);
    }
    const u = st.update!;
    if (u.phase !== 'trial') {
      problems.push(`transfer ${i} ended ${u.phase}: ${u.reason}`);
      ctx.log('transfer failed', {
        key,
        transfer: i,
        phase: u.phase,
        reason: u.reason,
        boot: st.boot,
      });
    } else {
      const s =
        sending && rebooting ? Math.round((rebooting - sending) / 100) / 10 : null;
      if (s !== null) seconds.push(s);
      ctx.log('transfer', { key, transfer: `${i}/${n}`, seconds: s });
      await api.call('POST', `${path}/reject`, [202]);
    }
    await api.waitFor(
      path,
      (x) => {
        watch(x);
        return x.connected && x.firmware === old && !x.boot?.onTrial;
      },
      300,
      `${key} back on ${old} after transfer ${i}`,
    );
  }
  const mean = seconds.length
    ? Math.round((seconds.reduce((a, b) => a + b, 0) / seconds.length) * 10) / 10
    : null;
  ctx.log('transfers', {
    key,
    transfers: n,
    reachedTrial: n - problems.length,
    crashes: crashes.size,
    meanSeconds: mean,
    maxSeconds: seconds.length ? Math.max(...seconds) : null,
  });
  if (crashes.size)
    problems.push(
      `${crashes.size} crash(es) in ${n} transfers: ${[...crashes].map(([id, r]) => `boot ${id} after a ${r} reset`).join(', ')}`,
    );
  return problems;
}

/**
 * Presses every input of a switch that reads its state through WebKVM, ending on the one it showed, and checks
 * that JP1 (the switch's active input) and the serial log's last `Routing Change` follow each press.
 */
export async function pressEveryInput(
  ctx: Ctx,
  api: WebKvm,
  sw: Switch,
): Promise<string[]> {
  const problems: string[] = [];
  const start = (await api.call<Switch>('GET', `/api/switches/${sw.id}`)).body
    .activeInput;
  const order = start ? [1, 2, 3, 4].map((k) => ((start - 1 + k) % 4) + 1) : [1, 2, 3, 4];
  for (const input of order) {
    await api.call('POST', `/api/switches/${sw.id}/requests`, [202], { input });
    const end = Date.now() + 30_000;
    let shown: number | null = null;
    while (Date.now() < end) {
      shown = (await api.call<Switch>('GET', `/api/switches/${sw.id}`)).body.activeInput;
      if (shown === input) break;
      await sleep(500);
    }
    // The strobe ends 1 s after the change; the serial line comes with it.
    await sleep(1500);
    const serial = await serialInput(api, sw.id);
    ctx.log('pressed', { key: sw.key, input, jp1: shown, serial });
    if (shown !== input) problems.push(`pressed input ${input}, JP1 shows ${shown}`);
    if (serial !== input)
      problems.push(`pressed input ${input}, the serial log says ${serial}`);
  }
  return problems;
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

  if (expect.transfers) {
    const failed = await transfers(
      ctx,
      api,
      key,
      path,
      before.firmware,
      expect.transfers,
    );
    if (failed.length) throw new Error(`${key}: ${failed.join('; ')}`);
  }

  // The update before (a transfer's, or the last run's) has ended in one of the phases waited on below: wait for this one's.
  const prior = (await api.call<DeviceStatus>('GET', path)).body.update?.startedAt;
  const offered = await api.call<unknown>('POST', `${path}/update?hold=true`, [202, 409]);
  if (offered.status === 409)
    throw new Error(`${key} refused the update: ${JSON.stringify(offered.body)}`);
  ctx.log('update offered, held', { key, from: before.firmware, to: shipped.version });
  const trial = await api.waitFor(
    path,
    (s) =>
      s.update?.startedAt !== prior &&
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
 * Beta's devices, in order (betaDevices.units): first the virtual XIAO (an emulated XIAO that stays set up on beta,
 * its flash on a volume, src/deploy/helm/files/virtual-xiao), then the real test XIAO, reached over Wi-Fi only. Beta
 * updates each to the image this run ships, held, checks the version, the app and bootloader hashes, the heap and
 * the reset reason, then confirms it or rejects it (and fails, leaving the rest alone). Each push's run updates them
 * again from the image the last one left. Before that, a unit with `transfers` takes that many held updates, rejected
 * back, counting crashes; on a unit with `kvm`, every input is pressed on every run, firmware changed or not.
 */
export const betaDevice = implement(
  step({
    name: 'beta-device',
    env: 'beta-devices',
    description:
      "Updates beta's device switches (betaDevices.units: the virtual XIAO, then the real test XIAO) in order to the shipped firmware, held on trial: checks the version, the app and bootloader SHA-256, the lowest free heap and the reset reason, then confirms it, or rejects it and fails, leaving the rest. Before that, `transfers` held updates rejected back, with no crash allowed; on a unit with `kvm`, every input pressed and read back on JP1 and the serial log. Skipped while betaDevices is unset.",
    image: 'alpine:3.22',
    input: { firmware: Source, release: HelmRelease },
    secrets: [BETA_TOKEN],
    config: [BETA_DEVICES],
    timeoutSeconds: 3600,
  }),
  async ({ firmware, release }, ctx) => {
    const beta = ctx.config.betaDevices;
    if (!beta?.units.length) return ctx.skip('betaDevices is unset');
    const tree = await ctx.files.fetch(firmware.tree);
    const shipped = await ctx.readJson<{ version: string; sha256: string }>(
      `${tree}/firmware/dist/firmware.json`,
    );
    const api = new WebKvm(release.url ?? serviceUrl(release), ctx.secrets.BETA_TOKEN);
    for (const unit of beta.units) {
      await updateDevice(ctx, api, unit.switch, shipped, {
        bootloaders: unit.bootloaders,
        minFreeHeapBytes: unit.minFreeHeapBytes,
        switchChecks: unit.kvm,
        transfers: unit.transfers,
      });
      if (unit.kvm) {
        const sw = (await api.call<Switch[]>('GET', '/api/switches')).body.find(
          (s) => s.key === unit.switch,
        )!;
        const problems = await pressEveryInput(ctx, api, sw);
        if (problems.length) throw new Error(`${unit.switch}: ${problems.join('; ')}`);
      }
    }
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
    env: 'prod-devices',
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
