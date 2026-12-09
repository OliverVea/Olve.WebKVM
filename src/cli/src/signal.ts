import type {
  ExpectedSignal,
  KvmSwitch,
  Machine,
  SignalCheck,
  VideoSignal,
} from '@api/index';

const FORMATS = {
  rgb: 'RGB',
  ycbcr422: '4:2:2',
  ycbcr444: '4:4:4',
  ycbcr420: '4:2:0',
} as const;
const RANGES = { full: 'full range', limited: 'limited range' } as const;
const DYNAMIC = { sdr: 'SDR', hdr10: 'HDR10', hlg: 'HLG' } as const;

/** `3840x2160 120 Hz 4:4:4 24-bit FRL 2 DSC`: the fields told, in order; `unknown` when none is. */
export function signalText(signal: Partial<VideoSignal> | ExpectedSignal): string {
  const parts: string[] = [];
  if (signal.resolution)
    parts.push(`${signal.resolution.width}x${signal.resolution.height}`);
  if (signal.refreshHz != null) parts.push(`${signal.refreshHz} Hz`);
  if (signal.colorFormat) parts.push(FORMATS[signal.colorFormat]);
  if (signal.colorDepth != null) parts.push(`${signal.colorDepth}-bit`);
  if (signal.link === 'tmds') parts.push('TMDS');
  if (signal.link === 'frl')
    parts.push(signal.frlRate != null ? `FRL ${signal.frlRate}` : 'FRL');
  if (signal.link == null && signal.frlRate != null) parts.push(`FRL ${signal.frlRate}`);
  if (signal.dsc != null) parts.push(signal.dsc ? 'DSC' : 'no DSC');
  if (signal.quantization) parts.push(RANGES[signal.quantization]);
  if (signal.dynamicRange) parts.push(DYNAMIC[signal.dynamicRange]);
  return parts.length ? parts.join(' ') : 'unknown';
}

/**
 * The active input's signal, as the service checks it: the picture from the output, the link and DSC from the
 * input. The output alone while the switch shows no input.
 */
export function activeSignal(sw: KvmSwitch): Partial<VideoSignal> {
  const output: Partial<VideoSignal> = sw.outputSignal ?? {};
  const input = sw.inputs.find((i) => i.input === sw.activeInput)?.signal;
  if (!input) return output;
  return {
    ...output,
    vic: output.vic ?? input.vic,
    resolution: output.resolution ?? input.resolution,
    refreshHz: output.refreshHz ?? input.refreshHz,
    link: input.link,
    frlRate: input.frlRate,
    dsc: input.dsc,
  };
}

/** `ok`, `pending`, or `degraded: 4:2:0 instead of 4:4:4; TMDS instead of FRL. Replug the HDMI cable at the PC.` */
export function checkText(check: SignalCheck): string {
  if (check.status !== 'degraded') return check.status;
  const reasons = check.mismatches.map((m) => m.reason).join('; ');
  const hints = [...new Set(check.mismatches.map((m) => m.hint))].join(' ');
  return `degraded: ${reasons}. ${hints}`;
}

/** `switch get`'s lines under the table: the signal, a failing output, and the check when a machine expects one. */
export function switchSignalLines(sw: KvmSwitch, machines: readonly Machine[]): string[] {
  const lines = [`SIGNAL  ${signalText(activeSignal(sw))}`];
  if (sw.outputFailure) {
    lines.push(`OUTPUT  failing: ${sw.outputFailure.reason}. ${sw.outputFailure.hint}`);
  }
  const check = sw.signalCheck;
  if (check) {
    const machine =
      machines.find((m) => m.id === check.machineId)?.name ?? check.machineId;
    lines.push(`CHECK   ${machine}: ${checkText(check)}`);
  }
  return lines;
}

/** `machine get`'s lines under the table: what it expects on each switch, and each check. */
export function machineSignalLines(
  machine: Machine,
  switches: readonly KvmSwitch[],
): string[] {
  const key = (id: string) => switches.find((s) => s.id === id)?.key ?? id;
  const block = (label: string, rows: string[]) =>
    rows.length
      ? rows.map((row, i) => `${i === 0 ? label.padEnd(10) : ' '.repeat(10)}${row}`)
      : [`${label.padEnd(10)}-`];
  return [
    ...block(
      'EXPECTED',
      machine.expectedSignals.map((e) => `${key(e.switchId)}: ${signalText(e.signal)}`),
    ),
    ...block(
      'SIGNAL',
      machine.signalChecks.map((c) => `${key(c.switchId)}: ${checkText(c)}`),
    ),
  ];
}
