//! The switch's serial log: the line cutter ported from ESPHome's `common/kvm-serial-log.yaml`, and the per-boot
//! numbering, replay ring and send queue that replace its text-sensor publishing.
//!
//! Cutting, as in ESPHome:
//! - at every LF; CR and NUL bytes are dropped (NULs come from a line held low, e.g. the switch off);
//! - printable ASCII is kept, any other byte becomes `\xNN` (upper-case hex);
//! - at 200 bytes, so a stream with no LF still comes through (an escape can take a line to 203);
//! - an unterminated tail only after 1 s with nothing received and nothing waiting in the UART buffer (the KVM
//!   pauses mid-line);
//! - trailing spaces are trimmed and empty lines dropped.
//!
//! Lines are numbered 1, 2, 3 … per boot and held once, in one store: up to 200 wait to be sent, and the last 50
//! stay for `replay-serial`. The store holds at most 16 KiB on the C3, each line's own bytes counted with its text,
//! so a KVM's boot burst (EDID dumps of 80-character lines; more than ESPHome's queue of 100) waits whole while the
//! link comes up. When it overflows anyway, the oldest go first, which leaves a gap in the numbers. Lines go out in
//! batches of up to 20, at most every 250 ms. ESPHome's 150 ms pacing is gone: it existed for its entities.

use std::collections::VecDeque;

use crate::ring::Weight;
use crate::{elapsed, Millis};

pub const MAX_LINE: usize = 200;
pub const IDLE_FLUSH_MS: Millis = 1_000;
pub const REPLAY_LINES: usize = 50;
pub const QUEUE_LINES: usize = 200;
pub const STORE_BYTES: usize = 16 * 1024;
/// A line's RAM on the C3 besides its text: the 16-byte `Line` and the heap's header on the text's block.
const LINE_OVERHEAD: usize = 24;
pub const BATCH_LINES: usize = 20;
pub const BATCH_MS: Millis = 250;

#[derive(Debug, Default, Clone)]
pub struct LineCutter {
    line: String,
    last_rx: Millis,
}

impl LineCutter {
    pub fn new() -> Self {
        Self::default()
    }

    /// Bytes read at `now`; finished lines go to `out`.
    pub fn feed(&mut self, bytes: &[u8], now: Millis, out: &mut Vec<String>) {
        if bytes.is_empty() {
            return;
        }
        self.last_rx = now;
        for &b in bytes {
            match b {
                b'\n' => self.emit(out),
                b'\r' | 0 => continue,
                0x20..=0x7e => self.line.push(b as char),
                _ => self.line.push_str(&format!("\\x{b:02X}")),
            }
            if self.line.len() >= MAX_LINE {
                self.emit(out);
            }
        }
    }

    /// Called when there was nothing to read: flushes a tail after 1 s idle, if nothing waits in the buffer.
    pub fn idle(&mut self, now: Millis, buffer_empty: bool, out: &mut Vec<String>) {
        if !self.line.is_empty() && buffer_empty && elapsed(now, self.last_rx) >= IDLE_FLUSH_MS {
            self.emit(out);
        }
    }

    fn emit(&mut self, out: &mut Vec<String>) {
        // A copy of exactly the line's length: the cutting buffer's spare capacity stays here, not in the store.
        let text = self.line.trim_end_matches(' ');
        if !text.is_empty() {
            out.push(text.to_owned());
        }
        self.line.clear();
    }
}

/// One numbered line.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Line {
    pub seq: u32,
    pub text: String,
}

impl Weight for Line {
    fn weight(&self) -> usize {
        LINE_OVERHEAD + self.text.capacity()
    }
}

/// The numbered lines of one boot: oldest first, those already sent (kept for replay), then those waiting.
#[derive(Debug, Clone)]
pub struct SerialLog {
    seq: u32,
    lines: VecDeque<Line>,
    waiting: usize,
    bytes: usize,
    dropped: u32,
    last_batch: Option<Millis>,
}

impl Default for SerialLog {
    fn default() -> Self {
        Self::new()
    }
}

impl SerialLog {
    pub fn new() -> Self {
        Self {
            seq: 0,
            // One more than the most it keeps: a push lands before the trim, and the deque never grows.
            lines: VecDeque::with_capacity(QUEUE_LINES.max(REPLAY_LINES) + 1),
            waiting: 0,
            bytes: 0,
            dropped: 0,
            last_batch: None,
        }
    }

    /// Numbers a cut line and queues it to send.
    pub fn push(&mut self, text: String) {
        self.seq = self.seq.wrapping_add(1);
        let line = Line { seq: self.seq, text };
        self.bytes += line.weight();
        self.lines.push_back(line);
        self.waiting += 1;
        self.trim();
    }

    /// Drops sent lines no longer among the last 50, then the oldest of any while over the line or byte limit.
    fn trim(&mut self) {
        while let Some(front) = self.lines.front() {
            let sent = self.lines.len() > self.waiting;
            let stale = sent && self.lines.len() > REPLAY_LINES;
            let over = self.waiting > QUEUE_LINES || (self.bytes > STORE_BYTES && self.lines.len() > 1);
            if !stale && !over {
                break;
            }
            self.bytes -= front.weight();
            self.lines.pop_front();
            if !sent {
                self.waiting -= 1;
                self.dropped = self.dropped.wrapping_add(1);
            }
        }
    }

    /// The next batch to send, if one is due: 20 lines waiting, or any after 250 ms since the last batch.
    pub fn take_batch(&mut self, now: Millis) -> Option<Vec<Line>> {
        if self.waiting == 0 {
            return None;
        }
        let due = self.waiting >= BATCH_LINES || self.last_batch.is_none_or(|t| elapsed(now, t) >= BATCH_MS);
        if !due {
            return None;
        }
        self.last_batch = Some(now);
        let first = self.lines.len() - self.waiting;
        let n = self.waiting.min(BATCH_LINES);
        let batch: Vec<Line> = self.lines.range(first..first + n).cloned().collect();
        self.waiting -= n;
        self.trim();
        Some(batch)
    }

    /// The last 50 lines, sent or not, in batches of up to 20, for `replay-serial`.
    pub fn replay(&self) -> Vec<Vec<Line>> {
        let skip = self.lines.len().saturating_sub(REPLAY_LINES);
        let all: Vec<Line> = self.lines.iter().skip(skip).cloned().collect();
        all.chunks(BATCH_LINES).map(|c| c.to_vec()).collect()
    }

    pub fn queued(&self) -> usize {
        self.waiting
    }

    /// The RAM the lines hold, by [`Weight`].
    pub fn bytes(&self) -> usize {
        self.bytes
    }

    /// Lines dropped from the send queue since boot.
    pub fn dropped(&self) -> u32 {
        self.dropped
    }
}

/// The input a `Routing Change PortN=>TxA` line names: on the KCEVE KVM, input 4 − N.
pub fn routed_input(line: &str) -> Option<u8> {
    let rest = line.strip_prefix("Routing Change Port")?;
    let port = rest.as_bytes().first()?.checked_sub(b'0')?;
    (port <= 3 && rest[1..].starts_with("=>")).then(|| 4 - port)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn routing_lines_name_input_4_minus_the_port() {
        assert_eq!(routed_input("Routing Change Port3=>TxA"), Some(1));
        assert_eq!(routed_input("Routing Change Port2=>TxA"), Some(2));
        assert_eq!(routed_input("Routing Change Port0=>TxA"), Some(4));
        assert_eq!(routed_input("Routing Change Port4=>TxA"), None);
        assert_eq!(routed_input("Port3:Set BCaps/Status REC mode"), None);
        assert_eq!(routed_input("Routing Change Port"), None);
    }

    fn cut(chunks: &[(&[u8], Millis)]) -> Vec<String> {
        let mut c = LineCutter::new();
        let mut out = Vec::new();
        for (bytes, at) in chunks {
            c.feed(bytes, *at, &mut out);
        }
        out
    }

    #[test]
    fn cuts_at_lf_and_drops_cr_and_nul() {
        assert_eq!(
            cut(&[(b"Routing Change Port2=>TxA\r\n\0\0Port4:Set\r\n", 0)]),
            vec!["Routing Change Port2=>TxA", "Port4:Set"]
        );
    }

    #[test]
    fn escapes_other_bytes_in_upper_case() {
        assert_eq!(cut(&[(b"EDID \x00\xff\x01\x7f!\n", 0)]), vec!["EDID \\xFF\\x01\\x7F!"]);
    }

    #[test]
    fn trims_trailing_spaces_and_drops_empty_lines() {
        assert_eq!(cut(&[(b"a  \n   \n\n b\n", 0)]), vec!["a", " b"]);
    }

    #[test]
    fn cuts_a_long_line_at_200_bytes() {
        let long = vec![b'x'; 450];
        let out = cut(&[(&long, 0)]);
        assert_eq!(out.iter().map(String::len).collect::<Vec<_>>(), vec![200, 200]);
        let mut c = LineCutter::new();
        let mut out = Vec::new();
        let mut bytes = vec![b'y'; 199];
        bytes.push(0xAB);
        c.feed(&bytes, 0, &mut out);
        assert_eq!(out[0].len(), 203);
        assert!(out[0].ends_with("\\xAB"));
    }

    #[test]
    fn keeps_a_line_across_a_pause_and_flushes_a_tail_after_a_second_idle() {
        let mut c = LineCutter::new();
        let mut out = Vec::new();
        c.feed(b"Port4:Set TMDS t", 0, &mut out);
        c.idle(900, true, &mut out);
        assert!(out.is_empty());
        c.feed(b"o 0\nlast", 950, &mut out);
        assert_eq!(out, vec!["Port4:Set TMDS to 0"]);
        c.idle(1_949, true, &mut out);
        assert_eq!(out.len(), 1);
        c.idle(1_950, false, &mut out);
        assert_eq!(out.len(), 1);
        c.idle(1_950, true, &mut out);
        assert_eq!(out, vec!["Port4:Set TMDS to 0", "last"]);
    }

    #[test]
    fn numbers_lines_per_boot_and_batches_them() {
        let mut log = SerialLog::new();
        for i in 0..25 {
            log.push(format!("line {i}"));
        }
        let first = log.take_batch(0).unwrap();
        assert_eq!(first.len(), 20);
        assert_eq!(first[0], Line { seq: 1, text: "line 0".into() });
        assert_eq!(log.take_batch(100), None);
        let second = log.take_batch(250).unwrap();
        assert_eq!(second.iter().map(|l| l.seq).collect::<Vec<_>>(), vec![21, 22, 23, 24, 25]);
        assert_eq!(log.take_batch(1_000), None);
    }

    #[test]
    fn a_full_batch_goes_at_once() {
        let mut log = SerialLog::new();
        log.push("a".into());
        log.take_batch(0).unwrap();
        for _ in 0..20 {
            log.push("b".into());
        }
        assert_eq!(log.take_batch(10).unwrap().len(), 20);
    }

    #[test]
    fn the_queue_drops_its_oldest_and_leaves_a_gap() {
        let mut log = SerialLog::new();
        for i in 0..230 {
            log.push(format!("{i}"));
        }
        assert_eq!(log.queued(), 200);
        assert_eq!(log.dropped(), 30);
        assert_eq!(log.take_batch(0).unwrap()[0].seq, 31);
    }

    /// A KVM's power-up, as on the bench: four ports' EDID dumps (16 rows of 80 characters each) among status lines.
    fn boot_burst() -> Vec<String> {
        let row = "0x00,0xFF,0xFF,0xFF,0xFF,0xFF,0xFF,0x00,0x1E,0x76,0x00,0x01,0x01,0x00,0x00,0x00,";
        let mut lines = Vec::new();
        for pass in 0..2 {
            for port in 1..=4 {
                lines.push(format!("Port{port}:PlugRxDetect"));
                lines.push(format!("Rx {port} Generated Edid Start:"));
                lines.extend(std::iter::repeat_n(row.to_string(), 16));
                lines.push(format!("Port{port} Writes EDID RAM{pass}, [255]=0xe4 ."));
                lines.push(format!("Port{port}:RxFreerun"));
            }
        }
        lines
    }

    #[test]
    fn a_kvm_boot_burst_waits_whole_while_the_link_comes_up() {
        let burst = boot_burst();
        assert!(burst.len() > 118, "ESPHome's queue of 100 dropped 18 of a burst");
        let mut log = SerialLog::new();
        for line in &burst {
            log.push(line.clone());
        }
        assert_eq!(log.dropped(), 0);
        assert_eq!(log.queued(), burst.len());
        let mut seqs = Vec::new();
        let mut now = 0;
        while let Some(batch) = log.take_batch(now) {
            seqs.extend(batch.iter().map(|l| l.seq));
            now += BATCH_MS;
        }
        assert_eq!(seqs, (1..=burst.len() as u32).collect::<Vec<_>>());
    }

    /// The store fills while the link is down (setup, reconnects): its RAM must stay capped whatever the switch
    /// sends (2026-12-08: the heap ran out on the bench in setup mode).
    #[test]
    fn stays_within_its_ram_budget_whatever_the_switch_sends() {
        let mut log = SerialLog::new();
        let mut cutter = LineCutter::new();
        let noise: Vec<u8> = (0..20_000u32).map(|i| (i * 7919 % 251) as u8).collect();
        let mut cut = Vec::new();
        for (i, chunk) in noise.chunks(97).enumerate() {
            cutter.feed(chunk, i as Millis, &mut cut);
            for text in cut.drain(..) {
                log.push(text);
                assert!(log.bytes() <= STORE_BYTES, "{} bytes", log.bytes());
            }
        }
        let held: usize = log.lines.iter().map(Weight::weight).sum();
        assert_eq!(held, log.bytes());
        assert_eq!(log.dropped() as usize + log.queued(), log.seq as usize);
        assert!(log.dropped() > 0);
    }

    #[test]
    fn sent_lines_stay_for_replay_and_no_longer() {
        let mut log = SerialLog::new();
        for i in 0..70 {
            log.push(format!("{i}"));
        }
        let mut now = 0;
        while log.take_batch(now).is_some() {
            now += BATCH_MS;
        }
        assert_eq!(log.queued(), 0);
        assert_eq!(log.lines.len(), 50);
        let replay: Vec<u32> = log.replay().concat().iter().map(|l| l.seq).collect();
        assert_eq!(replay, (21..=70).collect::<Vec<_>>());
        log.push("next".into());
        assert_eq!(log.lines.len(), 50);
        assert_eq!(log.take_batch(now).unwrap()[0].seq, 71);
    }

    #[test]
    fn replays_the_last_fifty_in_order() {
        let mut log = SerialLog::new();
        for i in 0..70 {
            log.push(format!("{i}"));
        }
        let batches = log.replay();
        assert_eq!(batches.iter().map(Vec::len).collect::<Vec<_>>(), vec![20, 20, 10]);
        assert_eq!(batches[0][0].seq, 21);
        assert_eq!(batches[2][9].seq, 70);
    }
}
