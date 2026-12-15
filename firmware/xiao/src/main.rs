//! WebKVM's firmware for the XIAO ESP32-C3 inside a KCEVE switch (docs/design/device-link.md, "Firmware").
//!
//! Threads: `link` owns the socket to WebKVM; `press`, `jp1` and `serial` work the switch's lines; `setup`, `dns`
//! and the HTTP server run the setup page while the device isn't set up; `console` reads the USB console; the main
//! thread watches the boot: the reset pattern, the BOOT button, the trial image's deadline and the Wi-Fi.

use std::sync::atomic::{AtomicBool, AtomicU32, Ordering};
use std::sync::{mpsc, Arc, Mutex};

use esp_idf_svc::eventloop::EspSystemEventLoop;
use esp_idf_svc::hal::peripherals::Peripherals;
use esp_idf_svc::nvs::EspDefaultNvsPartition;
use webkvm_protocol::boot::{self, BootGuard};
use webkvm_protocol::elapsed;
use webkvm_protocol::jp1::Jp1State;
use webkvm_protocol::link::{Credentials, DeviceInfo};
use webkvm_protocol::press::LineMap;
use webkvm_protocol::serial::SerialLog;
use webkvm_protocol::setup::Progress;

mod console;
mod hw;
mod link;
mod logger;
mod ota;
mod portal;
mod store;
mod sys;
mod tls_lock;
mod wifi;
mod ws;

use link::Target;
use store::Store;
use wifi::Wifi;

const BOOT_HOLD_MS: u32 = 10_000;
const TRIAL_MS: u32 = 10 * 60_000;
const TRIAL_UNPROVISIONED_MS: u32 = 30 * 60_000;
const SETUP_NETWORK_MS: u32 = 30 * 60_000;
const SETUP_NETWORK_AFTER_DONE_MS: u32 = 60_000;
const WIFI_DOWN_RESTART_MS: u32 = 15 * 60_000;
/// The log notes each further 8 KB the heap's low-water mark falls, as a warning under 16 KB.
const HEAP_STEP: u32 = 8 * 1024;
const HEAP_LOW: u32 = 16 * 1024;

/// What the threads tell the link thread.
pub enum Event {
    /// A socket's event, with the socket's generation.
    Ws(u32, ws::WsEvent),
    Jp1(Jp1State),
    Pressed {
        generation: u32,
        reply_to: u32,
        input: u8,
    },
    /// A firmware update's progress, with the socket's generation.
    Ota(u32, webkvm_protocol::ota::Event),
}

impl Shared {
    /// While the image is on trial: the seconds until it rolls back unless WebKVM confirms it.
    pub fn trial_seconds_left(&self) -> Option<u32> {
        if !self.pending_verify.load(Ordering::Relaxed) {
            return None;
        }
        Some(self.trial_ms.saturating_sub(sys::uptime_ms()) / 1000)
    }
}

/// What the threads share.
pub struct Shared {
    pub info: DeviceInfo,
    pub safe_mode: bool,
    pub pending_verify: AtomicBool,
    /// The trial's deadline (uptime, ms), set at boot: setup finishing during the trial doesn't shorten it.
    pub trial_ms: u32,
    pub provisioned: AtomicBool,
    pub store: Store,
    pub wifi: Mutex<Wifi>,
    /// Where the link connects; a bump of `target_version` drops the current socket.
    pub target: Mutex<Option<Target>>,
    pub target_version: AtomicU32,
    /// Setup: the network joined, kept once WebKVM hands over the credential.
    pub pending_wifi: Mutex<Option<(String, String)>>,
    pub progress: Mutex<Progress>,
    /// Uptime (ms) when setup finished; 0 before.
    pub setup_done_at: AtomicU32,
    pub serial: Mutex<SerialLog>,
    pub jp1: Mutex<Jp1State>,
    /// The last `Routing Change` line's input and uptime (ms), for the `JP1` monitor.
    pub routed: Mutex<Option<(u8, u32)>>,
    pub link_up: AtomicBool,
    /// Which line selects each input.
    pub lines: Mutex<LineMap>,
}

/// Forgets the provisioning and restarts into setup.
pub fn reset_to_setup(store: &Store, why: &str) -> ! {
    log::warn!(target: "webkvm", "resetting to setup: {why}");
    if let Err(e) = store.wipe_provisioning() {
        log::error!(target: "webkvm", "wiping the provisioning: {e}");
    }
    sys::sleep_ms(200);
    sys::restart()
}

fn main() {
    esp_idf_svc::sys::link_patches();
    logger::init();
    sys::watch_heap();
    tls_lock::init();
    if let Err(e) = run() {
        log::error!(target: "webkvm", "start-up failed: {e:#}");
        sys::sleep_ms(5_000);
        sys::restart();
    }
}

fn store_guard_actions(store: &Store, actions: Vec<boot::Action>) -> bool {
    let mut reset = false;
    for a in actions {
        match a {
            boot::Action::StorePowerUps(n) => store.set_power_ups(n),
            boot::Action::StoreCrashes { crashes, armed } => store.set_crashes(crashes, armed),
            boot::Action::ResetToSetup => reset = true,
        }
    }
    reset
}

fn run() -> anyhow::Result<()> {
    let reason = sys::reset_kind();
    let running = ota::running();
    let nvs = EspDefaultNvsPartition::take()?;
    let store = Store::new(nvs)?;
    let (mut guard, actions) = BootGuard::start(reason, store.counters());
    store_guard_actions(&store, actions);
    // A short power-up counts at about 0.5 s, before Wi-Fi's slower start.
    sys::sleep_ms(boot::COUNT_AFTER_MS.saturating_sub(sys::uptime_ms()) as u64);
    if store_guard_actions(&store, guard.tick(sys::uptime_ms())) {
        reset_to_setup(&store, "five short power-ups in a row");
    }
    let safe_mode = guard.safe_mode();
    let info = DeviceInfo {
        firmware: sys::firmware_version().to_string(),
        boot_id: sys::boot_id(),
        reset_reason: reason,
        ota_slot: running.slot,
        pending_verify: running.pending_verify,
        safe_mode,
    };
    #[cfg(bench_plain_ws)]
    log::warn!(target: "webkvm", "BENCH IMAGE: the link dials plain ws:// without TLS; never ship it");
    log::info!(target: "webkvm", "WebKVM firmware {} on ota_{}{}, reset: {reason:?}, boot {}",
        info.firmware, running.slot, if running.pending_verify { " (on trial)" } else { "" }, info.boot_id);
    if safe_mode {
        log::error!(target: "webkvm", "safe mode: {} crashes in a row; the switch's lines stay off", boot::SAFE_MODE_CRASHES);
    }

    sys::log_memory("boot");
    let peripherals = Peripherals::take()?;
    let sysloop = EspSystemEventLoop::take()?;
    let wifi = Wifi::new(peripherals.modem, sysloop)?;
    let provisioning = store.provisioning();
    let lines = store.lines().unwrap_or_default();
    let shared = Arc::new(Shared {
        info,
        safe_mode,
        pending_verify: AtomicBool::new(running.pending_verify),
        trial_ms: if provisioning.is_some() { TRIAL_MS } else { TRIAL_UNPROVISIONED_MS },
        provisioned: AtomicBool::new(provisioning.is_some()),
        store,
        wifi: Mutex::new(wifi),
        target: Mutex::new(None),
        target_version: AtomicU32::new(0),
        pending_wifi: Mutex::new(None),
        progress: Mutex::new(Progress::Form),
        setup_done_at: AtomicU32::new(0),
        serial: Mutex::new(SerialLog::new()),
        jp1: Mutex::new(Jp1State::Starting),
        routed: Mutex::new(None),
        link_up: AtomicBool::new(false),
        lines: Mutex::new(lines),
    });

    if let Some(left) = shared.trial_seconds_left() {
        log::warn!(target: "webkvm", "on trial: WebKVM has {left} s to confirm this image, or it rolls back");
    }

    let (tx, rx) = mpsc::channel::<Event>();
    let presses = if safe_mode {
        None
    } else {
        let presses = hw::start_presses(shared.clone(), tx.clone())
            .map_err(|e| log::error!(target: "kvm", "presses: {e:#}"))
            .ok();
        if let Err(e) = hw::start_jp1(shared.clone(), tx.clone()) {
            log::error!(target: "kvm", "JP1: {e:#}");
        }
        if let Err(e) = hw::start_serial(shared.clone(), peripherals.uart1, peripherals.pins.gpio8) {
            log::error!(target: "serial", "serial: {e:#}");
        }
        presses
    };

    let portal = match &provisioning {
        Some(p) => {
            log::info!(target: "webkvm", "set up as {}, WebKVM at {}", p.device_id, p.link_host);
            shared.wifi.lock().unwrap().start_station(&p.wifi_ssid, &p.wifi_pass)?;
            *shared.target.lock().unwrap() = Some(Target {
                host: p.link_host.clone(),
                credentials: Credentials::Device { credential: p.credential.clone() },
            });
            None
        }
        None => {
            log::warn!(target: "setup", "not set up: starting the setup network");
            shared.wifi.lock().unwrap().start_setup()?;
            Some(portal::start(shared.clone())?)
        }
    };
    drop(provisioning);
    sys::log_memory(if portal.is_some() { "setup network up" } else { "station started" });

    link::start(shared.clone(), rx, tx, presses)?;
    console::start(shared.clone())?;
    watch(shared, guard, portal)
}

/// The main thread from here on: the boot guard, the BOOT button, the trial deadline, the Wi-Fi and the setup network.
fn watch(shared: Arc<Shared>, mut guard: BootGuard, mut portal: Option<portal::Portal>) -> ! {
    sys::watch_this_thread();
    sys::gpio::input_with_pullup(hw::BOOT_BUTTON, true);
    let mut boot_down_since: Option<u32> = None;
    let mut wifi_was_up = false;
    let mut reported_low = sys::heap_low_water();
    let mut reported_failed = 0;
    loop {
        sys::feed_watchdog();
        let now = sys::uptime_ms();
        if wifi::is_up() != wifi_was_up {
            wifi_was_up = !wifi_was_up;
            if wifi_was_up {
                sys::log_memory("Wi-Fi up");
            }
        }
        let low = sys::heap_low_water();
        if low.saturating_add(HEAP_STEP) <= reported_low {
            reported_low = low;
            if low < HEAP_LOW {
                log::warn!(target: "webkvm", "heap low-water {low} B");
            } else {
                log::info!(target: "webkvm", "heap low-water {low} B");
            }
        }
        if sys::failed_allocs() != reported_failed {
            reported_failed = sys::failed_allocs();
            log::error!(target: "webkvm", "{reported_failed} allocations failed since boot");
        }
        if store_guard_actions(&shared.store, guard.tick(now)) {
            reset_to_setup(&shared.store, "five short power-ups in a row");
        }

        if sys::gpio::high(hw::BOOT_BUTTON) {
            boot_down_since = None;
        } else if elapsed(now, *boot_down_since.get_or_insert(now)) >= BOOT_HOLD_MS {
            reset_to_setup(&shared.store, "BOOT held for 10 s");
        }

        if let Ok(mut wifi) = shared.wifi.try_lock() {
            wifi.tick();
        }

        let provisioned = shared.provisioned.load(Ordering::Relaxed);
        if shared.trial_seconds_left() == Some(0) {
            ota::roll_back("WebKVM never confirmed this image");
        }

        if provisioned && !wifi::is_up() && elapsed(now, wifi::changed_at()) >= WIFI_DOWN_RESTART_MS {
            log::error!(target: "wifi", "no Wi-Fi for 15 minutes: restarting");
            sys::restart();
        }

        if portal.is_some() {
            let done_at = shared.setup_done_at.load(Ordering::Relaxed);
            let idle = matches!(
                *shared.progress.lock().unwrap(),
                Progress::Form | Progress::WifiFailed { .. } | Progress::LinkFailed { .. } | Progress::Cancelled
            );
            let close = if done_at != 0 {
                elapsed(now, done_at) >= SETUP_NETWORK_AFTER_DONE_MS
            } else {
                now >= SETUP_NETWORK_MS && idle
            };
            if close {
                portal = None;
                if let Err(e) = shared.wifi.lock().unwrap().stop_setup_network() {
                    log::error!(target: "setup", "stopping the setup network: {e}");
                }
                sys::log_memory("setup network off");
                if done_at == 0 {
                    log::warn!(target: "setup", "no setup in 30 minutes: the setup network is off until the next power-up");
                }
            }
        }

        sys::sleep_ms(100);
    }
}
