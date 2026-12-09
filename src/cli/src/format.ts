import type { KvmSwitch, SwitchRequest, SwitchTarget } from '@api/index';
import { UsageError } from './errors';

/** `2026-11-10 14:08:04Z`. */
export function utc(iso: string): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return iso;
  return d
    .toISOString()
    .replace('T', ' ')
    .replace(/\.\d{3}Z$/, 'Z');
}

/** `10s`, `5m`, `1h` or plain seconds, in milliseconds. */
export function duration(text: string, option: string): number {
  const match = /^(\d+(?:\.\d+)?)(ms|s|m|h)?$/.exec(text.trim());
  if (!match)
    throw new UsageError(
      `'--${option}' takes a duration like 30s, 5m or 1h, not '${text}'.`,
    );
  const value = Number(match[1]);
  const unit = { ms: 1, s: 1000, m: 60_000, h: 3_600_000 }[match[2] ?? 's']!;
  return value * unit;
}

/** `2 (Work PC)` or `2`. */
export function inputName(sw: KvmSwitch | undefined, input: number): string {
  const label = sw?.inputs.find((i) => i.input === input)?.label;
  return label ? `${input} (${label})` : String(input);
}

const SOURCES: Record<KvmSwitch['inputs'][number]['source'], string> = {
  unknown: 'unknown',
  none: 'none',
  detected: 'detected',
  noVideo: 'no video',
  receiving: 'receiving',
};

/** Each input as `1 Work PC: receiving`, `*` before the active one. */
export function inputsCell(sw: KvmSwitch): string {
  return sw.inputs
    .map((i) => {
      const mark = sw.activeInput === i.input ? '*' : '';
      const label = i.label ? ` ${i.label}` : '';
      return `${mark}${i.input}${label}: ${SOURCES[i.source]}`;
    })
    .join(', ');
}

/** `desk-kvm=2, desk-switch=1`, keys looked up in `switches`. */
export function targetsCell(
  targets: readonly SwitchTarget[],
  switches: readonly KvmSwitch[],
): string {
  if (!targets.length) return '(no switches)';
  return targets
    .map((t) => {
      const sw = switches.find((s) => s.id === t.switchId);
      return `${sw?.key ?? t.switchId}=${inputName(sw, t.input)}`;
    })
    .join(', ');
}

/** `done`, or `failed: <problem>`. */
export function requestState(request: SwitchRequest): string {
  return request.status === 'failed' && request.problem
    ? `failed: ${request.problem.message}`
    : request.status;
}
