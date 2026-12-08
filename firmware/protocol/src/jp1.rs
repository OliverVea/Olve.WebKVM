//! The KVM's state from its `JP1` status header, ported from ESPHome's `common/kvm-jp1-state.yaml`.
//!
//! `GPIO1`/`GPIO2` carry the active input as two bits (input = 2·GPIO1 + GPIO2 + 1); `SW` strobes low for 1.0 s on
//! every input change; the KVM off reads all three low. The state is:
//! - `Starting` after boot or when the KVM comes on, until `JP1` can be trusted: a strobe has completed (`SW` low
//!   for under 2.5 s, then high), or `SW` has been high with no edge for 3 s;
//! - `On(n)` once `SW` is high and all three lines have been stable for 100 ms;
//! - `Off` once `SW` has been low for 2.5 s.
//!
//! The ESPHome pieces map one to one:
//! - the three GPIO binary sensors run `jp1_update` on every change ([`Jp1Decoder::step`] sees the change);
//! - the template binary sensor `kvm_off` (`SW` low, `delayed_on: 2500ms`) runs it when it changes;
//! - the 250 ms interval runs it while the state isn't an input, or within 600 ms of an edge;
//! - `jp1_update` is a `mode: restart` script: 30 ms to settle, then the lambda ([`Jp1Decoder`]'s `update`), which
//!   reads the lines as they are then.
//!
//! The only difference: the "ours" tag (a press of ours for that input within 5 s) moves to the service, which knows
//! its presses. The caller samples the lines as often as it likes (the firmware every 10 ms); the timing above is
//! the same whatever the rate, within one sample.

use crate::{elapsed, Millis};

pub const SETTLE_MS: Millis = 30;
pub const STABLE_MS: Millis = 100;
pub const OFF_AFTER_MS: Millis = 2_500;
pub const STROBE_MAX_MS: Millis = 2_500;
pub const TRUST_AFTER_MS: Millis = 3_000;
pub const INTERVAL_MS: Millis = 250;
pub const RECHECK_AFTER_EDGE_MS: Millis = 600;

/// The three lines as the pins read them (`true` is high).
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct Jp1Lines {
    pub gpio1: bool,
    pub gpio2: bool,
    pub sw: bool,
}

/// What the KVM shows.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Jp1State {
    Starting,
    On(u8),
    Off,
}

impl Jp1State {
    /// The log line ESPHome wrote for a change from `prev` (tag `kvm`).
    pub fn describe_change(prev: Jp1State, next: Jp1State) -> String {
        match (prev, next) {
            (_, Jp1State::Off) => "KVM off".into(),
            (_, Jp1State::Starting) => "KVM starting".into(),
            (Jp1State::On(a), Jp1State::On(b)) => format!("Input {a} -> {b}"),
            (_, Jp1State::On(b)) => format!("KVM on, input {b}"),
        }
    }

    /// The `state` message's `power` and `input`.
    pub fn to_message(self) -> (crate::messages::KvmPower, Option<u8>) {
        use crate::messages::KvmPower;
        match self {
            Jp1State::Starting => (KvmPower::Starting, None),
            Jp1State::On(n) => (KvmPower::On, Some(n)),
            Jp1State::Off => (KvmPower::Off, None),
        }
    }
}

#[derive(Debug, Clone)]
pub struct Jp1Decoder {
    // The ESPHome globals.
    shown: i32,
    prev_sw: i32,
    prev_bits: i32,
    edge_ms: Millis,
    fall_ms: Millis,
    fall_seen: bool,
    high_since: Millis,
    strobe_done: bool,
    // The binary sensors' last states.
    last: Option<Jp1Lines>,
    kvm_off: bool,
    low_since: Option<Millis>,
    // The script's pending run, and the interval's next tick.
    update_at: Option<Millis>,
    next_tick: Millis,
}

impl Jp1Decoder {
    /// A decoder started at `now`, showing `Starting` (ESPHome's `on_boot`).
    pub fn new(now: Millis) -> Self {
        Self {
            shown: 0,
            prev_sw: -1,
            prev_bits: 0,
            edge_ms: 0,
            fall_ms: 0,
            fall_seen: false,
            high_since: 0,
            strobe_done: false,
            last: None,
            kvm_off: false,
            low_since: None,
            update_at: Some(now.wrapping_add(SETTLE_MS)),
            next_tick: now.wrapping_add(INTERVAL_MS),
        }
    }

    pub fn state(&self) -> Jp1State {
        match self.shown {
            0 => Jp1State::Starting,
            -1 => Jp1State::Off,
            n => Jp1State::On(n as u8),
        }
    }

    /// Feeds the lines as read at `now`. Returns the new state when it changes.
    pub fn step(&mut self, now: Millis, lines: Jp1Lines) -> Option<Jp1State> {
        if self.last != Some(lines) {
            self.last = Some(lines);
            self.run_script(now);
        }

        // kvm_off: SW low, delayed_on 2500 ms; turning off is immediate.
        if !lines.sw {
            let since = *self.low_since.get_or_insert(now);
            if !self.kvm_off && elapsed(now, since) >= OFF_AFTER_MS {
                self.kvm_off = true;
                self.run_script(now);
            }
        } else {
            self.low_since = None;
            if self.kvm_off {
                self.kvm_off = false;
                self.run_script(now);
            }
        }

        while elapsed(now, self.next_tick) < u32::MAX / 2 {
            self.next_tick = self.next_tick.wrapping_add(INTERVAL_MS);
            if self.shown <= 0 || elapsed(now, self.edge_ms) < RECHECK_AFTER_EDGE_MS {
                self.run_script(now);
            }
        }

        match self.update_at {
            Some(at) if elapsed(now, at) < u32::MAX / 2 => {
                self.update_at = None;
                let before = self.state();
                self.update(now, lines);
                let after = self.state();
                (after != before).then_some(after)
            }
            _ => None,
        }
    }

    /// `script.execute: jp1_update` in `mode: restart`.
    fn run_script(&mut self, now: Millis) {
        self.update_at = Some(now.wrapping_add(SETTLE_MS));
    }

    /// The `jp1_update` lambda.
    fn update(&mut self, now: Millis, lines: Jp1Lines) {
        let (g1, g2, low) = (lines.gpio1, lines.gpio2, !lines.sw);
        let bits = (if g1 { 2 } else { 0 }) + (if g2 { 1 } else { 0 }) + 1;

        if self.prev_sw < 0 {
            self.prev_sw = low as i32;
            self.prev_bits = bits;
            self.edge_ms = now;
            self.high_since = now;
        }
        let was_low = self.prev_sw == 1;
        if low != was_low || bits != self.prev_bits {
            self.edge_ms = now;
        }
        if low && !was_low {
            self.fall_ms = now;
            self.fall_seen = true;
        }
        if !low && was_low {
            if self.fall_seen && elapsed(now, self.fall_ms) < STROBE_MAX_MS {
                self.strobe_done = true;
            }
            self.fall_seen = false;
            self.high_since = now;
        }
        self.prev_sw = low as i32;
        self.prev_bits = bits;

        if self.kvm_off {
            self.shown = -1;
            self.strobe_done = false;
            return;
        }
        if low {
            return;
        }
        if elapsed(now, self.edge_ms) < STABLE_MS {
            return;
        }
        if self.shown <= 0 {
            if !self.strobe_done && elapsed(now, self.high_since) < TRUST_AFTER_MS {
                self.shown = 0;
                return;
            }
            self.shown = bits;
            return;
        }
        if bits != self.shown {
            self.shown = bits;
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const fn l(sw: bool, g1: bool, g2: bool) -> Jp1Lines {
        Jp1Lines { gpio1: g1, gpio2: g2, sw }
    }

    /// Holds each `(at_ms, lines)` until the next and steps every 10 ms; returns the changes with their times.
    fn run(start: Millis, script: &[(Millis, Jp1Lines)], until: Millis) -> Vec<(Millis, Jp1State)> {
        let mut d = Jp1Decoder::new(start);
        let mut out = Vec::new();
        let mut i = 0;
        let mut t = start;
        let mut lines = script[0].1;
        while t <= until {
            while i < script.len() && script[i].0 <= t {
                lines = script[i].1;
                i += 1;
            }
            if let Some(s) = d.step(t, lines) {
                out.push((t, s));
            }
            t += 10;
        }
        out
    }

    fn states(changes: &[(Millis, Jp1State)]) -> Vec<Jp1State> {
        changes.iter().map(|c| c.1).collect()
    }

    use Jp1State::*;

    #[test]
    fn steady_input_after_boot_shows_once_sw_has_been_high_three_seconds() {
        let c = run(0, &[(0, l(true, true, false))], 10_000);
        assert_eq!(states(&c), vec![On(3)]);
        assert!((3_000..3_400).contains(&c[0].0), "{c:?}");
    }

    #[test]
    fn a_completed_strobe_shows_the_input_without_waiting() {
        let c =
            run(0, &[(0, l(true, false, false)), (500, l(false, false, true)), (1_500, l(true, false, true))], 5_000);
        assert_eq!(states(&c), vec![On(2)]);
        assert!((1_600..1_900).contains(&c[0].0), "{c:?}");
    }

    #[test]
    fn sw_low_for_two_and_a_half_seconds_is_off() {
        let c = run(0, &[(0, l(true, true, true)), (4_000, l(false, false, false))], 10_000);
        assert_eq!(states(&c), vec![On(4), Off]);
        assert!((6_500..6_600).contains(&c[1].0), "{c:?}");
    }

    #[test]
    fn a_switch_never_shows_the_bits_while_sw_is_low() {
        let c =
            run(0, &[(0, l(true, false, false)), (4_000, l(false, true, true)), (5_000, l(true, true, true))], 8_000);
        assert_eq!(states(&c), vec![On(1), On(4)]);
        assert!(c[1].0 >= 5_100);
    }

    #[test]
    fn power_on_starts_then_follows_the_first_strobe() {
        let c = run(
            0,
            &[
                (0, l(false, false, false)),
                (5_000, l(true, false, false)),
                (5_500, l(false, false, true)),
                (6_600, l(true, false, true)),
            ],
            9_000,
        );
        assert_eq!(states(&c), vec![Off, Starting, On(2)]);
    }

    #[test]
    fn a_short_high_between_strobes_is_not_shown() {
        let c = run(
            0,
            &[
                (0, l(true, true, false)),
                (4_000, l(false, false, true)),
                (5_000, l(true, false, true)),
                (5_090, l(false, true, false)),
                (6_100, l(true, true, false)),
            ],
            8_000,
        );
        assert_eq!(states(&c), vec![On(3)]);
    }

    #[test]
    fn describes_changes_like_esphome() {
        assert_eq!(Jp1State::describe_change(Starting, On(4)), "KVM on, input 4");
        assert_eq!(Jp1State::describe_change(On(2), On(3)), "Input 2 -> 3");
        assert_eq!(Jp1State::describe_change(On(2), Off), "KVM off");
        assert_eq!(Jp1State::describe_change(Off, Starting), "KVM starting");
    }

    #[test]
    fn survives_the_millis_wrap() {
        let start = u32::MAX - 1_000;
        let mut d = Jp1Decoder::new(start);
        let mut t = start;
        let mut seen = None;
        for _ in 0..500 {
            if let Some(s) = d.step(t, l(true, false, true)) {
                seen = Some(s);
            }
            t = t.wrapping_add(10);
        }
        assert_eq!(seen, Some(On(2)));
    }
}
