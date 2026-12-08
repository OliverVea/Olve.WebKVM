import { escapeHtml } from "../base-element.js";
import type {
  ExpectedSignal,
  KvmSwitch,
  Machine,
  SignalCheck,
  SignalMismatch,
  VideoSignal,
} from "./types.js";

const FORMATS = { rgb: "RGB", ycbcr422: "4:2:2", ycbcr444: "4:4:4", ycbcr420: "4:2:0" } as const;
const RANGES = { full: "Full range", limited: "Limited range" } as const;
const NAMED: Record<string, string> = {
  "3840x2160": "4K",
  "2560x1440": "1440p",
  "1920x1080": "1080p",
  "1280x720": "720p",
};

/** What a mismatch row is called: `Colour`, `Link`, … */
export const FIELD_LABELS: Record<SignalMismatch["field"], string> = {
  resolution: "Resolution",
  refreshHz: "Refresh",
  colorFormat: "Colour",
  colorDepth: "Depth",
  link: "Link",
  frlRate: "FRL rate",
  dsc: "DSC",
  quantization: "Range",
  dynamicRange: "HDR",
};

/**
 * `4K120 · 4:4:4 · 24-bit · FRL 2 · DSC`: the fields told, compact; null when none is. No DSC and SDR are left out:
 * they are what a plain signal is.
 */
export function signalLine(signal: Partial<VideoSignal> | ExpectedSignal): string | null {
  const parts: string[] = [];
  const { resolution, refreshHz } = signal;
  if (resolution) {
    const named = NAMED[`${resolution.width}x${resolution.height}`];
    if (named) parts.push(refreshHz != null ? `${named}${refreshHz}` : named);
    else {
      parts.push(`${resolution.width}×${resolution.height}`);
      if (refreshHz != null) parts.push(`${refreshHz} Hz`);
    }
  } else if (refreshHz != null) parts.push(`${refreshHz} Hz`);
  if (signal.colorFormat) parts.push(FORMATS[signal.colorFormat]);
  if (signal.colorDepth != null) parts.push(`${signal.colorDepth}-bit`);
  if (signal.link === "tmds") parts.push("TMDS");
  else if (signal.link === "frl" || signal.frlRate != null)
    parts.push(signal.frlRate != null ? `FRL ${signal.frlRate}` : "FRL");
  if (signal.dsc) parts.push("DSC");
  if (signal.quantization) parts.push(RANGES[signal.quantization]);
  if (signal.dynamicRange === "hdr10") parts.push("HDR10");
  if (signal.dynamicRange === "hlg") parts.push("HLG");
  return parts.length ? parts.join(" · ") : null;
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

/** The mismatches to show: a wrong link implies the FRL rate and DSC, so those rows are left out. */
export function shownMismatches(check: SignalCheck): SignalMismatch[] {
  const linkWrong = check.mismatches.some((m) => m.field === "link");
  return check.mismatches.filter(
    (m) => !(linkWrong && (m.field === "frlRate" || m.field === "dsc")),
  );
}

/** The fixes, each once. */
export function hints(check: SignalCheck): string[] {
  return [...new Set(check.mismatches.map((m) => m.hint))];
}

/** `Colour 4:2:0 (expected 4:4:4), Link TMDS (expected FRL). Replug the HDMI cable at the PC.` */
export function checkSummary(check: SignalCheck): string {
  const items = shownMismatches(check)
    .map((m) => `${FIELD_LABELS[m.field]} ${m.actual} (expected ${m.expected})`)
    .join(", ");
  return `${items}. ${hints(check).join(" ")}`;
}

/** The amber warning triangle, its tooltip `title`. */
export function warnIcon(title: string): string {
  const t = escapeHtml(title);
  return `<svg class="warn-ic" viewBox="0 0 24 24" role="img" aria-label="${t}"><title>${t}</title><path d="M12 3.2 1.8 20.5h20.4L12 3.2Z" fill="currentColor"/><path d="M12 9.5v5" stroke="var(--surface)" stroke-width="2.2" stroke-linecap="round"/><circle cx="12" cy="17.3" r="1.25" fill="var(--surface)"/></svg>`;
}

/**
 * Whether a switch shows the machine's signal now: it is on the machine's input and the link is told. The service
 * decides ("use current" answers 409 when its signal hasn't settled); this only greys the button out.
 */
export function showsSignalOf(machine: Machine, switches: ReadonlyMap<string, KvmSwitch>): boolean {
  return machine.inputs.some((t) => {
    const sw = switches.get(t.switchId);
    return (
      sw !== undefined &&
      sw.state === "on" &&
      sw.activeInput === t.input &&
      activeSignal(sw).link != null
    );
  });
}
