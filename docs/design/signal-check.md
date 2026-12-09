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

## Link health

> Agreed by the owner on 2026-12-09: the contract (`OutputSink.failing`, `outputFailure`, `InputSource.noVideo`,
> `output.failing`), the CLI scenarios (`src/cli/scenarios/features/link-health.feature`) and the UI.

Why: on 2026-12-09 test-kvms output couldnt train its HDMI 2.1 link to the monitor from 09:29 (`FRL2 Fail` every
~0.6 s) while WebKVM showed it transmitting; overnight, input 1 retried every 5 s while fortresss display slept.
## Link health

> Agreed by the owner on 2026-12-09: the contract (`OutputSink.failing`, `outputFailure`, `InputSource.noVideo`,
> `output.failing`), the CLI scenarios (`src/cli/scenarios/features/link-health.feature`) and the UI.

Why: on 2026-12-09 test-kvm's output couldn't train its HDMI 2.1 link to the monitor from 09:29 (`FRL2 Fail` every
~0.6 s) while WebKVM showed it transmitting; overnight, input 1 retried every 5 s while fortress's display slept.

| Area | Decision |
| --- | --- |
| Output failing | 3 `Port4:FRLn Fail` with no `FRLn Success` or `Normal TMDS setup` between; a normal retrain logs one. Ends on `FRLn Success`, `Normal TMDS setup` or `PlugTxReset`; the retry's own lines and a `Routing Change` don't end it. Reason `Can't reach the monitor`, hint `Power-cycle the monitor or replug its HDMI.` |
| TMDS output | Not checked: no stored log has a TMDS training failure line. |
| No video | 3 `PortN:RxHpd Toggled` with no `PlugRxInputLock`, `RxReceiving` or `Routing Change` between; an awake PC logged 1, at most 2. Ends on a lock or `PlugRxReset`. Not a fault: no event, no warning. |
| Signal check | `pending` while the active input has no video or the output is failing. |
| Events | `output.failing` when an output starts failing; its end shows in `switch.state`. |
| UI | Failing: the warning icon, the reason in place of the signal, the hint under it. No video: the input's label faint, `No video · PC asleep?` in place of the active input's signal. |
| CLI | `OUTPUT  failing: <reason>. <hint>` under the table; an input with no video reads `no video`, without the hint. |
