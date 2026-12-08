//! The firmware's log: to the USB console (in ESP-IDF's layout), and into a RAM ring of up to 100 lines and 6 KiB
//! that the link sends to WebKVM as `log` messages, including lines from while it was disconnected. The ring takes
//! this firmware's own lines at info and up, and other crates' at warn and up, each cut at 240 bytes.

use std::io::Write as _;
use std::sync::atomic::{AtomicBool, AtomicU8, Ordering};
use std::sync::Mutex;

use log::{Level, LevelFilter, Log, Metadata, Record};
use webkvm_protocol::messages::{LogLevel, LogLine};
use webkvm_protocol::ring::Ring;

pub const RING_LINES: usize = 100;
const RING_BYTES: usize = 6 * 1024;
const MAX_TEXT: usize = 240;

static RING: Mutex<Option<Ring<LogLine>>> = Mutex::new(None);
static CONSOLE_LEVEL: AtomicU8 = AtomicU8::new(Level::Info as u8);
/// A `kvm` line (input changes, presses) waits: the link sends the ring now rather than on its 1 s beat.
static KVM_WAITING: AtomicBool = AtomicBool::new(false);

struct Logger;
static LOGGER: Logger = Logger;

pub fn init() {
    *RING.lock().unwrap() = Some(Ring::new(RING_LINES, RING_BYTES));
    let _ = log::set_logger(&LOGGER);
    log::set_max_level(LevelFilter::Debug);
}

/// `log debug` / `log info` on the console.
pub fn set_console_level(level: Level) {
    CONSOLE_LEVEL.store(level as u8, Ordering::Relaxed);
}

fn console_level() -> u8 {
    CONSOLE_LEVEL.load(Ordering::Relaxed)
}

fn own(target: &str) -> bool {
    target.starts_with("webkvm") || matches!(target, "kvm" | "link" | "jp1" | "setup" | "ota" | "wifi" | "serial")
}

/// `webkvm_xiao::link` → `link`.
fn tag(target: &str) -> String {
    target.rsplit("::").next().unwrap_or(target).to_string()
}

/// Up to `n` of the oldest lines waiting to be sent.
pub fn take(n: usize) -> Vec<LogLine> {
    RING.lock().unwrap().as_mut().map(|r| r.take(n)).unwrap_or_default()
}

/// Whether a `kvm` line has been logged since the last call.
pub fn take_kvm_waiting() -> bool {
    KVM_WAITING.swap(false, Ordering::Relaxed)
}

pub fn waiting() -> usize {
    RING.lock().unwrap().as_ref().map_or(0, |r| r.len())
}

impl Log for Logger {
    fn enabled(&self, m: &Metadata) -> bool {
        (m.level() as u8) <= console_level().max(Level::Info as u8)
    }

    fn log(&self, record: &Record) {
        let level = record.level();
        // Written here rather than through EspIdfLogger, which also filters on ESP-IDF's own level (info), so
        // `log debug` would show nothing.
        if (level as u8) <= console_level() {
            let marker = match level {
                Level::Error => 'E',
                Level::Warn => 'W',
                Level::Info => 'I',
                Level::Debug => 'D',
                Level::Trace => 'V',
            };
            let mut out = std::io::stdout().lock();
            let _ = writeln!(out, "{marker} ({}) {}: {}", crate::sys::uptime_ms(), record.target(), record.args());
        }
        let threshold = if own(record.target()) { Level::Info } else { Level::Warn };
        if level <= threshold {
            let mut text = record.args().to_string();
            if text.len() > MAX_TEXT {
                let mut cut = MAX_TEXT;
                while !text.is_char_boundary(cut) {
                    cut -= 1;
                }
                text.truncate(cut);
            }
            text.shrink_to_fit();
            let line = LogLine {
                uptime_seconds: crate::sys::uptime_s(),
                level: match level {
                    Level::Error => LogLevel::Error,
                    Level::Warn => LogLevel::Warn,
                    Level::Info => LogLevel::Info,
                    _ => LogLevel::Debug,
                },
                tag: tag(record.target()),
                text,
            };
            if let Ok(mut ring) = RING.try_lock() {
                if let Some(ring) = ring.as_mut() {
                    ring.push(line);
                    if record.target() == "kvm" {
                        KVM_WAITING.store(true, Ordering::Relaxed);
                    }
                }
            }
        }
    }

    fn flush(&self) {}
}
