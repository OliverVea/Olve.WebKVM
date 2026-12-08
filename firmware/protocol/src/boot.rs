//! What a boot decides from its reset reason and two counters kept in flash.
//!
//! **Reset to setup by power cycles.** Five power-ups in a row, each under 5 s, the fifth left on. A boot counts
//! only when ESP-IDF reports a power-on reset and the boot has run 0.5 s; staying up 5 s clears the count, and so
//! does any other reset reason (brownout, watchdog, panic, software).
//!
//! **Safe mode.** Three crashes in a row (a panic or watchdog reset within 60 s of start-up) start the firmware in
//! safe mode. A clean minute clears the count.
//!
//! The firmware stores what [`Action`] says and acts on [`Action::ResetToSetup`]; nothing here touches flash.

use crate::Millis;

pub const RESET_PATTERN_POWER_UPS: u8 = 5;
pub const COUNT_AFTER_MS: Millis = 500;
pub const CLEAR_PATTERN_AFTER_MS: Millis = 5_000;
pub const SAFE_MODE_CRASHES: u8 = 3;
pub const CLEAN_RUN_MS: Millis = 60_000;

/// Why the chip last started, as the contract names it.
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum ResetKind {
    PowerOn,
    Brownout,
    Software,
    Watchdog,
    Panic,
    Other,
}

impl ResetKind {
    fn is_crash(self) -> bool {
        matches!(self, Self::Watchdog | Self::Panic)
    }

    pub fn to_message(self) -> crate::messages::ResetReason {
        use crate::messages::ResetReason as R;
        match self {
            Self::PowerOn => R::PowerOn,
            Self::Brownout => R::Brownout,
            Self::Software => R::Software,
            Self::Watchdog => R::Watchdog,
            Self::Panic => R::Panic,
            Self::Other => R::Other,
        }
    }
}

/// The counters as the last boot left them in flash.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Default)]
pub struct Stored {
    /// Counted short power-ups in a row.
    pub power_ups: u8,
    /// Crashes in a row, each within a minute of its start.
    pub crashes: u8,
    /// The last boot started and hadn't yet run a clean minute.
    pub armed: bool,
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum Action {
    StorePowerUps(u8),
    StoreCrashes {
        crashes: u8,
        armed: bool,
    },
    /// The fifth short power-up: wipe the provisioning and start over in setup.
    ResetToSetup,
}

#[derive(Debug, Clone)]
pub struct BootGuard {
    reason: ResetKind,
    stored_power_ups: u8,
    counted: Option<u8>,
    pattern_closed: bool,
    crashes: u8,
    crash_cleared: bool,
}

impl BootGuard {
    /// Called once at start-up, with what flash holds. Returns the guard and what to store right away.
    pub fn start(reason: ResetKind, stored: Stored) -> (Self, Vec<Action>) {
        let crashes = if reason.is_crash() && stored.armed { stored.crashes.saturating_add(1) } else { 0 };
        let mut actions = vec![Action::StoreCrashes { crashes, armed: true }];
        if reason != ResetKind::PowerOn && stored.power_ups != 0 {
            actions.push(Action::StorePowerUps(0));
        }
        let guard = Self {
            reason,
            stored_power_ups: if reason == ResetKind::PowerOn { stored.power_ups } else { 0 },
            counted: None,
            pattern_closed: reason != ResetKind::PowerOn,
            crashes,
            crash_cleared: false,
        };
        (guard, actions)
    }

    /// Whether this boot runs in safe mode.
    pub fn safe_mode(&self) -> bool {
        self.crashes >= SAFE_MODE_CRASHES
    }

    pub fn reason(&self) -> ResetKind {
        self.reason
    }

    /// Called as uptime passes; returns what to store or do now.
    pub fn tick(&mut self, uptime_ms: Millis) -> Vec<Action> {
        let mut actions = Vec::new();
        if !self.pattern_closed && self.counted.is_none() && uptime_ms >= COUNT_AFTER_MS {
            let n = self.stored_power_ups.saturating_add(1);
            self.counted = Some(n);
            if n >= RESET_PATTERN_POWER_UPS {
                self.pattern_closed = true;
                actions.push(Action::StorePowerUps(0));
                actions.push(Action::ResetToSetup);
            } else {
                actions.push(Action::StorePowerUps(n));
            }
        }
        if !self.pattern_closed && uptime_ms >= CLEAR_PATTERN_AFTER_MS {
            self.pattern_closed = true;
            if self.counted.is_some() {
                actions.push(Action::StorePowerUps(0));
            }
        }
        if !self.crash_cleared && uptime_ms >= CLEAN_RUN_MS {
            self.crash_cleared = true;
            actions.push(Action::StoreCrashes { crashes: 0, armed: false });
        }
        actions
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    /// Runs one boot for `run_ms` and applies its writes to `flash`; returns whether it reset to setup.
    fn boot(flash: &mut Stored, reason: ResetKind, run_ms: Millis) -> (bool, bool) {
        let (mut g, actions) = BootGuard::start(reason, *flash);
        let mut reset = apply(flash, actions);
        let mut t = 0;
        while t <= run_ms {
            reset |= apply(flash, g.tick(t));
            t += 100;
        }
        (reset, g.safe_mode())
    }

    fn apply(flash: &mut Stored, actions: Vec<Action>) -> bool {
        let mut reset = false;
        for a in actions {
            match a {
                Action::StorePowerUps(n) => flash.power_ups = n,
                Action::StoreCrashes { crashes, armed } => {
                    flash.crashes = crashes;
                    flash.armed = armed;
                }
                Action::ResetToSetup => reset = true,
            }
        }
        reset
    }

    #[test]
    fn five_short_power_ups_reset_to_setup() {
        let mut flash = Stored::default();
        for i in 1..=4 {
            let (reset, _) = boot(&mut flash, ResetKind::PowerOn, 2_000);
            assert!(!reset, "power-up {i}");
            assert_eq!(flash.power_ups, i);
        }
        let (reset, _) = boot(&mut flash, ResetKind::PowerOn, 600);
        assert!(reset);
        assert_eq!(flash.power_ups, 0);
    }

    #[test]
    fn staying_up_five_seconds_clears_the_count() {
        let mut flash = Stored::default();
        boot(&mut flash, ResetKind::PowerOn, 2_000);
        boot(&mut flash, ResetKind::PowerOn, 2_000);
        boot(&mut flash, ResetKind::PowerOn, 5_000);
        assert_eq!(flash.power_ups, 0);
        for _ in 0..4 {
            assert!(!boot(&mut flash, ResetKind::PowerOn, 2_000).0);
        }
    }

    #[test]
    fn a_boot_shorter_than_half_a_second_does_not_count() {
        let mut flash = Stored::default();
        boot(&mut flash, ResetKind::PowerOn, 2_000);
        boot(&mut flash, ResetKind::PowerOn, 400);
        assert_eq!(flash.power_ups, 1);
    }

    #[test]
    fn any_other_reset_reason_clears_the_count() {
        for reason in
            [ResetKind::Brownout, ResetKind::Software, ResetKind::Watchdog, ResetKind::Panic, ResetKind::Other]
        {
            let mut flash = Stored::default();
            for _ in 0..4 {
                boot(&mut flash, ResetKind::PowerOn, 2_000);
            }
            let (reset, _) = boot(&mut flash, reason, 2_000);
            assert!(!reset);
            assert_eq!(flash.power_ups, 0, "{reason:?}");
            assert!(!boot(&mut flash, ResetKind::PowerOn, 2_000).0);
        }
    }

    #[test]
    fn three_quick_crashes_start_safe_mode_and_a_clean_minute_ends_it() {
        let mut flash = Stored::default();
        assert!(!boot(&mut flash, ResetKind::PowerOn, 3_000).1);
        assert!(!boot(&mut flash, ResetKind::Panic, 3_000).1);
        assert!(!boot(&mut flash, ResetKind::Watchdog, 3_000).1);
        let (_, safe) = boot(&mut flash, ResetKind::Panic, 61_000);
        assert!(safe);
        assert_eq!(flash, Stored { power_ups: 0, crashes: 0, armed: false });
        assert!(!boot(&mut flash, ResetKind::Software, 1_000).1);
    }

    #[test]
    fn a_crash_after_a_clean_minute_does_not_count() {
        let mut flash = Stored::default();
        boot(&mut flash, ResetKind::PowerOn, 3_000);
        boot(&mut flash, ResetKind::Panic, 3_000);
        boot(&mut flash, ResetKind::Panic, 70_000);
        let (_, safe) = boot(&mut flash, ResetKind::Panic, 3_000);
        assert!(!safe);
        assert_eq!(flash.crashes, 0);
    }

    #[test]
    fn a_power_cycle_between_crashes_clears_them() {
        let mut flash = Stored::default();
        boot(&mut flash, ResetKind::PowerOn, 3_000);
        boot(&mut flash, ResetKind::Panic, 3_000);
        boot(&mut flash, ResetKind::Panic, 3_000);
        boot(&mut flash, ResetKind::PowerOn, 3_000);
        assert!(!boot(&mut flash, ResetKind::Panic, 3_000).1);
    }
}
