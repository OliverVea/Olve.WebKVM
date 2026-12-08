//! The link's reconnect delay: 1 s, doubling to 60 s, plus up to 20 % jitter; back to 1 s after a socket that
//! lasted 60 s. A refused credential or an unsupported protocol waits the longest delay every time.

pub const INITIAL_MS: u32 = 1_000;
pub const MAX_MS: u32 = 60_000;
/// A socket that lasted this long resets the delay.
pub const STABLE_MS: u32 = 60_000;
/// Jitter, in per mille of the delay.
pub const JITTER_PER_MILLE: u32 = 200;

#[derive(Debug, Clone)]
pub struct Backoff {
    next: u32,
}

impl Default for Backoff {
    fn default() -> Self {
        Self::new()
    }
}

impl Backoff {
    pub fn new() -> Self {
        Self { next: INITIAL_MS }
    }

    /// The delay before the next attempt; `random` is any random number (the jitter's source).
    pub fn next_delay(&mut self, random: u32) -> u32 {
        let base = self.next;
        self.next = (base.saturating_mul(2)).min(MAX_MS);
        base + jitter(base, random)
    }

    /// A socket closed after `lasted_ms`: one that was stable starts the delays over.
    pub fn socket_closed(&mut self, lasted_ms: u32) {
        if lasted_ms >= STABLE_MS {
            self.next = INITIAL_MS;
        }
    }

    /// The service refused us (401, 4001, 4002, 4004): keep trying, at the longest delay.
    pub fn slowest(&mut self) {
        self.next = MAX_MS;
    }
}

fn jitter(base: u32, random: u32) -> u32 {
    let per_mille = random % (JITTER_PER_MILLE + 1);
    (base as u64 * per_mille as u64 / 1000) as u32
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn doubles_from_one_second_to_sixty() {
        let mut b = Backoff::new();
        let delays: Vec<u32> = (0..9).map(|_| b.next_delay(0)).collect();
        assert_eq!(delays, vec![1_000, 2_000, 4_000, 8_000, 16_000, 32_000, 60_000, 60_000, 60_000]);
    }

    #[test]
    fn jitter_adds_at_most_a_fifth() {
        for r in [0u32, 1, 199, 200, 201, 12_345, u32::MAX] {
            let mut b = Backoff::new();
            let d = b.next_delay(r);
            assert!((1_000..=1_200).contains(&d), "{r} gave {d}");
        }
        let mut b = Backoff::new();
        assert_eq!(b.next_delay(200), 1_200);
    }

    #[test]
    fn a_stable_socket_starts_over_and_a_short_one_does_not() {
        let mut b = Backoff::new();
        for _ in 0..5 {
            b.next_delay(0);
        }
        b.socket_closed(59_999);
        assert_eq!(b.next_delay(0), 32_000);
        b.socket_closed(60_000);
        assert_eq!(b.next_delay(0), 1_000);
    }

    #[test]
    fn refused_waits_the_longest() {
        let mut b = Backoff::new();
        b.slowest();
        assert_eq!(b.next_delay(0), 60_000);
        b.socket_closed(10);
        b.slowest();
        assert_eq!(b.next_delay(0), 60_000);
    }
}
