# Olve.WebKVM — Signal check

> Agreed by the owner on 2026-12-09: the contract (`src/spec/signals.tsp`), the CLI scenarios
> (`src/cli/scenarios/features/signal.feature`) and the decisions below.

Why: on 2026-12-09, after two KVM timeouts, the AMD driver on fortress dropped from 4K120 4:4:4 over HDMI 2.1 (FRL
with DSC) to 4K120 4:2:0 over TMDS, silently; only a cable replug brought it back. WebKVM shows the live signal, lets
each machine expect one, and warns when they differ.

## Decisions

| Area | Decision |
| --- | --- |
| Expected signal | Per machine and switch, a list on the machine keyed by switch: a machine can sit on both HDMI KVMs with different monitors. |
| Events | `signal.degraded` only; the end of a degradation shows in `switch.state` and `machine.changed`. |
| Unreported fields | An expected quantization range or HDR value is accepted, but never checked while the log can't report it. The UI and "use current" set only known fields. |
| CLI | `wkvm machine set <machine> --expect-current`, and `--clear-expected` to remove it. |
| Unknown | A field the log hasn't told is null, never guessed; an unknown field is never a mismatch. |

## What the KC-KVM842 log tells

`PortN` is input 4 − N; `Port4` is the output. Read from prod's log on 2026-12-09.

| Field | Line | Side |
| --- | --- | --- |
| VIC, then resolution and refresh by the CTA-861 table | `Get Vic = [76]` (hex: VIC 118, 3840×2160 at 120 Hz) | inputs, output |
| Colour format | `Y1Y0 = a,b`, the first digit: 0 RGB, 1 4:2:2, 2 4:4:4, 3 4:2:0. The second is 2 in every line seen; its meaning is unknown and it isn't read. | output |
| Colour depth | `Tx Pixel Frequency = 593, 24bit, Lane = 600` | output |
| Link and FRL rate | `Rx FRL a->b` (b = 0 is TMDS) | inputs |
| Link and FRL rate | `FRL2 Success`, `Normal TMDS setup`; `Rate a->b` means it retrains | output |
| DSC | `DSC detected` (true); a TMDS link carries none (false) | inputs |
| Quantization range, HDR | Not told: only `Intpt->AvIfValid` and `Intpt->HdrValid`, which fire on every lock, FRL and TMDS alike | — |

The timing line (`118:1,1,0,1920,2160,2200,2250,120, …`) isn't used: with FRL and DSC it reads
`118:1,1,0,1920,0,2200,0,1, …`.

**Settling.** A check is judged once the output transmits (`PlugTxStable`) and its link mode is logged. A
`Routing Change`, an input's `Power Down` or the output's `Rate a->b` unsettles it. The live signal checked is the
active input's: link, FRL rate and DSC from the input's own lines, the picture from the output's.

**An input's link is shown only while it receives.** A port that keeps retraining (no monitor on the output, or a
flaky cable) logs `Rx FRL 0->0` on each power-up, which reads as TMDS; until the input logs `RxReceiving`, its link,
FRL rate and DSC are shown as unknown.
