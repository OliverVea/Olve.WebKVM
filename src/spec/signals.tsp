import "@typespec/http";
import "./ids.tsp";
import "./shared/kvm.tsp";

using Http;

namespace Service;

/**
 * How the pixels' colour is sent: the first digit of the output's `Y1Y0 = a,b` line (0 to 3, as in the AVI
 * InfoFrame). The second digit is 2 in every line seen so far and its meaning is unknown; it is not read.
 */
enum ColorFormat {
  rgb,
  ycbcr422,
  ycbcr444,
  ycbcr420,
}

/**
 * How an HDMI link carries the picture.
 *
 * - `tmds`: HDMI 2.0 and older signalling.
 * - `frl`: HDMI 2.1 Fixed Rate Link; `frlRate` says which rate.
 */
enum LinkMode {
  tmds,
  frl,
}

/** Whether RGB uses the full 0–255 range or the limited 16–235 one (the AVI InfoFrame's Q range). */
enum QuantizationRange {
  full,
  limited,
}

/** The picture's transfer function (the DRM InfoFrame's EOTF). */
enum DynamicRange {
  sdr,
  hdr10,
  hlg,
}

model Resolution {
  @minValue(1) width: int32;
  @minValue(1) height: int32;
}

/**
 * An HDMI signal as the switch's serial log last told it. A field is null while the log hasn't said it, or says
 * nothing that settles it: it is never guessed. `vic` is the CTA-861 video code (`Get Vic = [76]` is hex, VIC 118);
 * `resolution` and `refreshHz` come from it by the CTA-861 table, and are null for a code outside the table.
 *
 * On the KC-KVM842 log, for certain: `vic`, `resolution` and `refreshHz` (from `Get Vic`), `colorFormat` (`Y1Y0`),
 * `colorDepth` (`Tx Pixel Frequency = …, 24bit`), `link` and `frlRate` (`Rx FRL a->b` on an input; `FRLn Success` or
 * `Normal TMDS setup` on the output), `dsc` (`DSC detected` on an input). The log never shows the quantization range
 * or the dynamic range (it logs only that an AVI or DRM InfoFrame arrived, not what it holds), so `quantization` and
 * `dynamicRange` are always null with this switch.
 */
model VideoSignal {
  vic: int32 | null;
  resolution: Resolution | null;
  refreshHz: int32 | null;
  colorFormat: ColorFormat | null;

  /** Bits per pixel, as the log gives it: 24 (8 bits per component), 30, 36 or 48. */
  colorDepth: int32 | null;

  link: LinkMode | null;

  /** The FRL rate, 1 to 6, while `link` is `frl`; null otherwise. */
  frlRate: int32 | null;

  /**
   * Whether the source compresses the picture (Display Stream Compression). `true` once the input logs
   * `DSC detected`; `false` on a `tmds` link, which can't carry DSC; null on an `frl` link that hasn't logged it.
   */
  dsc: boolean | null;

  quantization: QuantizationRange | null;
  dynamicRange: DynamicRange | null;
}

/**
 * The signal a machine should send on one switch. Each field is optional: an absent field isn't checked. At least one
 * is present.
 */
model ExpectedSignal {
  resolution?: Resolution;
  @minValue(1) refreshHz?: int32;
  colorFormat?: ColorFormat;
  @minValue(1) colorDepth?: int32;
  link?: LinkMode;
  @minValue(1) @maxValue(6) frlRate?: int32;
  dsc?: boolean;
  quantization?: QuantizationRange;
  dynamicRange?: DynamicRange;
}

/** A machine's expected signal on one of the switches it sits on. */
model MachineExpectedSignal {
  switchId: KvmSwitchId;
  signal: ExpectedSignal;
}

/** A field of a signal, as a mismatch names it. */
enum SignalField {
  resolution,
  refreshHz,
  colorFormat,
  colorDepth,
  link,
  frlRate,
  dsc,
  quantization,
  dynamicRange,
}

/** One field of the live signal that differs from the expected one. */
model SignalMismatch {
  field: SignalField;

  /** What the machine should send and what it sends, for display: e.g. `4:4:4` and `4:2:0`. */
  expected: string;

  actual: string;

  /** One line: e.g. `4:2:0 instead of 4:4:4`, `TMDS instead of FRL`. */
  reason: string;

  /**
   * What usually brings it back: `Replug the HDMI cable at the PC.` for the link, FRL rate, DSC, colour format and
   * depth (the PC's driver fell back after a link drop), `Check the display settings on the PC.` for the others.
   */
  hint: string;
}

/**
 * How the live signal compares with the expected one.
 *
 * - `pending`: the signal hasn't settled since the input became active, the switch powered on or the service
 *   connected, or the log hasn't reported any field the machine expects. Also while the active input is `noVideo`
 *   or the output is `failing`: no picture reaches the monitor to check.
 * - `ok`: settled, and every expected field the log reports matches.
 * - `degraded`: settled, and at least one differs (`mismatches`).
 */
enum SignalCheckStatus {
  pending,
  ok,
  degraded,
}

/**
 * A switch's active input checked against the expected signal of the machine on it. Observed, never stored.
 *
 * The live signal checked is the active input's: `link`, `frlRate` and `dsc` from the input's own lines (the link
 * from the PC), and the picture fields from the output's (the output carries the active input's picture). It has
 * settled once the output transmits (`PlugTxStable`) and its link mode is logged (`FRLn Success` or
 * `Normal TMDS setup`); a `Routing Change`, a `Power Down` of the input or the output's `Rate a->b` unsettles it.
 * Fields the log hasn't reported are not compared.
 */
model SignalCheck {
  switchId: KvmSwitchId;
  input: Shared.KvmInput;
  machineId: MachineId;
  status: SignalCheckStatus;

  /** Empty unless `degraded`. */
  mismatches: SignalMismatch[];
}
