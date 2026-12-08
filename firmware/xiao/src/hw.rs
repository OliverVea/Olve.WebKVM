//! The switch's lines (kvm-carrier README "Firmware for this board", ESPHome's `common/` packages):
//! - presses: K1–K4 on D1–D4 (GPIO3–6), open-drain, low for 150 ms, one at a time; which line selects which input
//!   is the press map (`protocol::press`, `lines` on the console);
//! - `JP1`: `GPIO1` → D5 (GPIO7), `GPIO2` → D10 (GPIO10), `SW` → D7 (GPIO20), inputs without pulls;
//! - the serial log: UART1 RX on D8 (GPIO8), 115200 8N1, pull-up, a 4 KB buffer, no TX pin.
//! In safe mode none of these are set up: the pins stay as reset left them, high-Z.

use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::mpsc::{sync_channel, Sender, SyncSender, TrySendError};
use std::sync::Arc;
use std::time::Duration;

use esp_idf_svc::hal::gpio::{AnyIOPin, Gpio8};
use esp_idf_svc::hal::uart::{config::Config, UartRxDriver, UART1};
use esp_idf_svc::hal::units::Hertz;
use esp_idf_svc::sys::TickType_t;
use webkvm_protocol::jp1::{Jp1Decoder, Jp1Lines, Jp1State};
use webkvm_protocol::serial::{routed_input, LineCutter};
use webkvm_protocol::KvmInput;

use crate::sys::{self, gpio};
use crate::{Event, Shared};

pub const BUTTON_PINS: [i32; 4] = [3, 4, 5, 6];
pub const PRESS_MS: u64 = 150;
pub const JP1_GPIO1: i32 = 7;
pub const JP1_GPIO2: i32 = 10;
pub const JP1_SW: i32 = 20;
pub const BOOT_BUTTON: i32 = 9;
const PRESS_QUEUE: usize = 4;

pub struct PressRequest {
    pub generation: u32,
    pub reply_to: u32,
    pub input: u8,
}

#[derive(Clone)]
pub struct Presses {
    tx: SyncSender<PressRequest>,
    busy: Arc<AtomicBool>,
}

impl Presses {
    /// Queues a press; `Err` is the `ack`'s reason.
    pub fn request(&self, req: PressRequest) -> Result<(), &'static str> {
        match self.tx.try_send(req) {
            Ok(()) => Ok(()),
            Err(TrySendError::Full(_)) => Err("too many presses waiting"),
            Err(TrySendError::Disconnected(_)) => Err("presses are not running"),
        }
    }

    pub fn busy(&self) -> bool {
        self.busy.load(Ordering::Relaxed)
    }
}

/// The press task: one press at a time, each answered once its line is released.
pub fn start_presses(shared: Arc<Shared>, events: Sender<Event>) -> anyhow::Result<Presses> {
    for pin in BUTTON_PINS {
        gpio::button_line(pin);
    }
    let (tx, rx) = sync_channel::<PressRequest>(PRESS_QUEUE);
    let busy = Arc::new(AtomicBool::new(false));
    let busy_task = busy.clone();
    std::thread::Builder::new().name("press".into()).stack_size(3 * 1024).spawn(move || {
        let _task = sys::name_this_task("press");
        sys::watch_this_thread();
        loop {
            sys::feed_watchdog();
            let Ok(req) = rx.recv_timeout(Duration::from_secs(1)) else { continue };
            let Some(input) = KvmInput::new(req.input.into()) else { continue };
            let line = shared.lines.lock().unwrap().line(input);
            let pin = BUTTON_PINS[usize::from(line - 1)];
            busy_task.store(true, Ordering::Relaxed);
            log::info!(target: "kvm", "Pressing K{line} for input {input}");
            gpio::set(pin, false);
            sys::sleep_ms(PRESS_MS);
            gpio::set(pin, true);
            busy_task.store(false, Ordering::Relaxed);
            let _ =
                events.send(Event::Pressed { generation: req.generation, reply_to: req.reply_to, input: req.input });
        }
    })?;
    Ok(Presses { tx, busy })
}

/// The `JP1` monitor: samples the three lines every 10 ms through the decoder.
pub fn start_jp1(shared: Arc<Shared>, events: Sender<Event>) -> anyhow::Result<()> {
    for pin in [JP1_GPIO1, JP1_GPIO2, JP1_SW] {
        gpio::input(pin);
    }
    std::thread::Builder::new().name("jp1".into()).stack_size(3 * 1024).spawn(move || {
        let _task = sys::name_this_task("jp1");
        let mut decoder = Jp1Decoder::new(sys::uptime_ms());
        let mut shown = decoder.state();
        let mut raw = None;
        log::info!(target: "kvm", "KVM starting");
        loop {
            let lines = Jp1Lines { gpio1: gpio::high(JP1_GPIO1), gpio2: gpio::high(JP1_GPIO2), sw: gpio::high(JP1_SW) };
            if raw != Some(lines) {
                raw = Some(lines);
                log::debug!(
                    target: "jp1",
                    "SW {} GPIO1 {} GPIO2 {}",
                    u8::from(lines.sw),
                    u8::from(lines.gpio1),
                    u8::from(lines.gpio2)
                );
            }
            if let Some((input, at)) = shared.routed.lock().unwrap().take() {
                decoder.routed(at, input);
            }
            if let Some(state) = decoder.step(sys::uptime_ms(), lines) {
                log::info!(target: "kvm", "{}", Jp1State::describe_change(shown, state));
                shown = state;
                *shared.jp1.lock().unwrap() = state;
                let _ = events.send(Event::Jp1(state));
            }
            sys::sleep_ms(10);
        }
    })?;
    Ok(())
}

/// The serial reader: drains UART1 and cuts lines into the shared serial log.
pub fn start_serial(shared: Arc<Shared>, uart: UART1<'static>, rx: Gpio8<'static>) -> anyhow::Result<()> {
    let config = Config::default().baudrate(Hertz(115_200)).rx_fifo_size(4096);
    let uart = UartRxDriver::new(uart, rx, None::<AnyIOPin>, None::<AnyIOPin>, &config)?;
    std::thread::Builder::new().name("serial".into()).stack_size(3 * 1024).spawn(move || {
        let _task = sys::name_this_task("serial");
        let mut cutter = LineCutter::new();
        let mut buf = [0u8; 128];
        let mut lines = Vec::new();
        let ten_ms: TickType_t = (10 * esp_idf_svc::sys::configTICK_RATE_HZ / 1000).max(1) as TickType_t;
        loop {
            match uart.read(&mut buf, ten_ms) {
                Ok(n) if n > 0 => cutter.feed(&buf[..n], sys::uptime_ms(), &mut lines),
                _ => cutter.idle(sys::uptime_ms(), uart.count().unwrap_or(0) == 0, &mut lines),
            }
            if !lines.is_empty() {
                for line in lines.iter() {
                    if let Some(input) = routed_input(line) {
                        log::debug!(target: "serial", "{line}");
                        *shared.routed.lock().unwrap() = Some((input, sys::uptime_ms()));
                    }
                }
                let mut log = shared.serial.lock().unwrap();
                for line in lines.drain(..) {
                    log.push(line);
                }
            }
        }
    })?;
    Ok(())
}
