//! The `JP1` decoder replayed against the bench's recordings of a real KC-KVM842 (kvm-carrier
//! `probe/logs/`, copied to `tests/bench/`). The Mega sampled every 100 ms: `A3` = `SW`, `A4` = `GPIO1`,
//! `A5` = `GPIO2`, as the `l=` levels 4 to 6. Time is the wall clock, since the ms column restarts with each `m`
//! command. Between samples the lines hold their last level and the decoder steps every 10 ms, as on the device.
//!
//! - `20261208-001859`: the KVM off, power-on (SW high on bits 00, then a strobe to input 2), and input walks.
//! - `20261208-002415`: SW high on input 4 for three minutes with no edge: the "no edge for 3 s" rule only.

use std::path::Path;

use webkvm_protocol::jp1::{Jp1Decoder, Jp1Lines, Jp1State};

struct Sample {
    at: u32,
    lines: Jp1Lines,
}

fn load(name: &str) -> Vec<Sample> {
    let path = Path::new(env!("CARGO_MANIFEST_DIR")).join("tests/bench").join(name);
    let text = std::fs::read_to_string(&path).unwrap();
    text.lines()
        .filter_map(|line| {
            let mut words = line.split_whitespace();
            let clock = words.next()?;
            if words.next()? != "M" {
                return None;
            }
            let levels = line.split_whitespace().find_map(|w| w.strip_prefix("l="))?.as_bytes();
            let (h, rest) = clock.split_once(':')?;
            let (m, s) = rest.split_once(':')?;
            let (s, ms) = s.split_once('.')?;
            let at = ((h.parse::<u32>().ok()? * 60 + m.parse::<u32>().ok()?) * 60 + s.parse::<u32>().ok()?) * 1000
                + ms.parse::<u32>().ok()?;
            let bit = |i: usize| levels[i] == b'1';
            Some(Sample { at, lines: Jp1Lines { sw: bit(3), gpio1: bit(4), gpio2: bit(5) } })
        })
        .collect()
}

/// The changes the decoder reports, with their times; the decoder starts at the first sample.
fn replay(samples: &[Sample]) -> Vec<(u32, Jp1State)> {
    let mut d = Jp1Decoder::new(samples[0].at);
    let mut out = Vec::new();
    for (i, s) in samples.iter().enumerate() {
        let until = samples.get(i + 1).map_or(s.at + 5_000, |n| n.at);
        let mut t = s.at;
        while t < until {
            if let Some(state) = d.step(t, s.lines) {
                out.push((t, state));
            }
            t += 10;
        }
    }
    out
}

/// The times `SW` fell (`falling`) or rose in the trace.
fn edges(samples: &[Sample], falling: bool) -> Vec<u32> {
    samples.windows(2).filter(|w| w[0].lines.sw == falling && w[1].lines.sw != falling).map(|w| w[1].at).collect()
}

use Jp1State::*;

#[test]
fn power_on_and_input_walks() {
    let samples = load("20261208-001859-monitor.txt");
    assert!(samples.len() > 1_000, "{} samples", samples.len());
    let changes = replay(&samples);
    let states: Vec<Jp1State> = changes.iter().map(|c| c.1).collect();
    assert_eq!(
        states,
        vec![
            Off,
            Starting,
            On(2),
            On(1),
            On(2),
            On(3),
            On(4),
            On(1),
            On(2),
            On(3),
            // 00:20:02.352 → 03.454: a strobe to 2, SW high for one 100 ms sample, then a strobe back to 3. Each
            // shows early in its strobe.
            On(2),
            On(3),
            On(4),
            On(1),
            On(2),
            On(3),
            On(4),
            On(1),
            On(2),
            On(3),
            On(2),
            On(1),
            On(2),
            On(3),
            On(4),
        ]
    );

    // Off once SW has been low 2.5 s from the start of the recording (00:19:00.026).
    let start = samples[0].at;
    assert!((2_500..2_600).contains(&(changes[0].0 - start)), "off after {} ms", changes[0].0 - start);

    // A switch from an input to input 2–4 shows 80 to 100 ms after SW falls: 30 ms to settle, then 50 ms still.
    // Input 1, and the first input after Starting, show 100 to 400 ms after SW rises: the 100 ms of stability, then
    // the next 250 ms re-check.
    let rises = edges(&samples, false);
    let falls = edges(&samples, true);
    for (i, (at, state)) in changes.iter().enumerate() {
        if let On(n) = state {
            let after_input = i > 0 && matches!(changes[i - 1].1, On(_));
            if after_input && *n != 1 {
                let fall = falls.iter().rev().find(|&&f| f <= *at).unwrap();
                let lag = at - fall;
                assert!((80..=100).contains(&lag), "input {n} at +{lag} ms after the fall");
            } else {
                let rise = rises.iter().rev().find(|&&r| r <= *at).unwrap();
                let lag = at - rise;
                assert!((100..=400).contains(&lag), "input {n} at +{lag} ms after the rise");
            }
        }
    }
}

#[test]
fn a_steady_input_shows_three_seconds_after_start() {
    let samples = load("20261208-002415-monitor.txt");
    assert!(samples.len() > 1_500);
    assert!(samples.iter().all(|s| s.lines == Jp1Lines { sw: true, gpio1: true, gpio2: true }));
    let changes = replay(&samples);
    assert_eq!(changes.iter().map(|c| c.1).collect::<Vec<_>>(), vec![On(4)]);
    let after = changes[0].0 - samples[0].at;
    assert!((3_000..3_400).contains(&after), "input 4 after {after} ms");
}
