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
//! Lines are numbered 1, 2, 3 … per boot. The last 50 stay for `replay-serial`; up to 100 wait to be sent (the
//! oldest go first when it overflows, which leaves a gap in the numbers). They go out in batches of up to 20, at
//! most every 250 ms. ESPHome's 150 ms pacing is gone: it existed for its entities.

use crate::ring::Ring;
use crate::{elapsed, Millis};

pub const MAX_LINE: usize = 200;
pub const IDLE_FLUSH_MS: Millis = 1_000;
pub const REPLAY_LINES: usize = 50;
pub const QUEUE_LINES: usize = 100;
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
        let mut text = std::mem::take(&mut self.line);
        let trimmed = text.trim_end_matches(' ').len();
        text.truncate(trimmed);
        if !text.is_empty() {
            out.push(text);
        }
    }
}

/// One numbered line.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Line {
    pub seq: u32,
    pub text: String,
}

#[derive(Debug, Clone)]
pub struct SerialLog {
    seq: u32,
    ring: Ring<Line>,
    queue: Ring<Line>,
    last_batch: Option<Millis>,
}

impl Default for SerialLog {
    fn default() -> Self {
        Self::new()
    }
}

impl SerialLog {
    pub fn new() -> Self {
        Self { seq: 0, ring: Ring::new(REPLAY_LINES), queue: Ring::new(QUEUE_LINES), last_batch: None }
    }

    /// Numbers a cut line, keeps it for replay, and queues it to send.
    pub fn push(&mut self, text: String) {
        self.seq = self.seq.wrapping_add(1);
        let line = Line { seq: self.seq, text };
        self.ring.push(line.clone());
        self.queue.push(line);
    }

    /// The next batch to send, if one is due: 20 lines waiting, or any after 250 ms since the last batch.
    pub fn take_batch(&mut self, now: Millis) -> Option<Vec<Line>> {
        if self.queue.is_empty() {
            return None;
        }
        let due = self.queue.len() >= BATCH_LINES || self.last_batch.is_none_or(|t| elapsed(now, t) >= BATCH_MS);
        if !due {
            return None;
        }
        self.last_batch = Some(now);
        Some(self.queue.take(BATCH_LINES))
    }

    /// The last 50 lines, in batches of up to 20, for `replay-serial`.
    pub fn replay(&self) -> Vec<Vec<Line>> {
        let all: Vec<Line> = self.ring.iter().cloned().collect();
        all.chunks(BATCH_LINES).map(|c| c.to_vec()).collect()
    }

    pub fn queued(&self) -> usize {
        self.queue.len()
    }

    /// Lines dropped from the send queue since boot.
    pub fn dropped(&self) -> u32 {
        self.queue.dropped()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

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
        for i in 0..130 {
            log.push(format!("{i}"));
        }
        assert_eq!(log.queued(), 100);
        assert_eq!(log.dropped(), 30);
        assert_eq!(log.take_batch(0).unwrap()[0].seq, 31);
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
