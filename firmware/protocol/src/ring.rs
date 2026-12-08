//! A bounded FIFO that drops its oldest items when full: past a number of items, or past a budget of RAM.

use std::collections::VecDeque;

/// What an item holds in RAM on the C3: its own bytes and its heap blocks, headers included.
pub trait Weight {
    fn weight(&self) -> usize;
}

/// A log line's RAM on the C3 besides its text and tag: the 32-byte `LogLine` and the heap's headers on two blocks.
const LOG_LINE_OVERHEAD: usize = 48;

impl Weight for crate::messages::LogLine {
    fn weight(&self) -> usize {
        LOG_LINE_OVERHEAD + self.tag.capacity() + self.text.capacity()
    }
}

#[derive(Debug, Clone)]
pub struct Ring<T> {
    items: VecDeque<T>,
    capacity: usize,
    max_bytes: usize,
    bytes: usize,
    dropped: u32,
}

impl<T: Weight> Ring<T> {
    /// Room for `capacity` items, allocated now, holding at most `max_bytes` (the newest item alone may hold more).
    pub fn new(capacity: usize, max_bytes: usize) -> Self {
        // One more than it keeps: a push lands before the oldest goes, and the deque never grows.
        Self { items: VecDeque::with_capacity(capacity + 1), capacity, max_bytes, bytes: 0, dropped: 0 }
    }

    /// Adds an item, dropping the oldest while the ring is over either limit.
    pub fn push(&mut self, item: T) {
        self.bytes += item.weight();
        self.items.push_back(item);
        while self.items.len() > self.capacity || (self.bytes > self.max_bytes && self.items.len() > 1) {
            if let Some(old) = self.items.pop_front() {
                self.bytes -= old.weight();
                self.dropped = self.dropped.wrapping_add(1);
            }
        }
    }

    /// Takes up to `n` of the oldest items.
    pub fn take(&mut self, n: usize) -> Vec<T> {
        let n = n.min(self.items.len());
        let taken: Vec<T> = self.items.drain(..n).collect();
        self.bytes -= taken.iter().map(Weight::weight).sum::<usize>();
        taken
    }

    pub fn iter(&self) -> impl Iterator<Item = &T> {
        self.items.iter()
    }

    pub fn len(&self) -> usize {
        self.items.len()
    }

    pub fn is_empty(&self) -> bool {
        self.items.is_empty()
    }

    /// The RAM the items hold, by [`Weight`].
    pub fn bytes(&self) -> usize {
        self.bytes
    }

    /// How many items were dropped because the ring was full.
    pub fn dropped(&self) -> u32 {
        self.dropped
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use crate::messages::{LogLevel, LogLine};

    impl Weight for u32 {
        fn weight(&self) -> usize {
            *self as usize
        }
    }

    #[test]
    fn drops_the_oldest_when_full() {
        let mut r = Ring::new(3, usize::MAX);
        for i in 1..=5u32 {
            r.push(i);
        }
        assert_eq!(r.iter().copied().collect::<Vec<_>>(), vec![3, 4, 5]);
        assert_eq!(r.dropped(), 2);
        assert_eq!(r.take(2), vec![3, 4]);
        assert_eq!(r.len(), 1);
        assert_eq!(r.bytes(), 5);
    }

    #[test]
    fn drops_the_oldest_past_its_byte_budget() {
        let mut r = Ring::new(100, 10);
        for w in [4u32, 4, 4] {
            r.push(w);
        }
        assert_eq!(r.len(), 2);
        assert_eq!(r.bytes(), 8);
        r.push(30);
        assert_eq!(r.iter().copied().collect::<Vec<_>>(), vec![30], "the newest stays even when it is over");
        assert_eq!(r.dropped(), 3);
    }

    /// The firmware's log ring fills while the link is down (setup, reconnects): its RAM must stay capped, whatever
    /// the lines are like (2026-12-08: the heap ran out on the bench in setup mode).
    #[test]
    fn a_ring_of_long_log_lines_stays_within_its_budget() {
        let budget = 6 * 1024;
        let mut r = Ring::new(100, budget);
        for i in 0..10_000u32 {
            r.push(LogLine {
                uptime_seconds: i,
                level: LogLevel::Warn,
                tag: "link".into(),
                text: "x".repeat((i as usize * 37) % 300),
            });
            assert!(r.bytes() <= budget, "{} bytes after {} lines", r.bytes(), i + 1);
        }
        let held: usize = r.iter().map(Weight::weight).sum();
        assert_eq!(held, r.bytes());
        assert_eq!(r.dropped() as usize + r.len(), 10_000);
    }
}
