//! The link to WebKVM: one socket at a time to `wss://<host>/device/link`, a new session for each, and reconnects
//! with backoff. The link thread owns the socket; the press, `JP1` and firmware work reaches it as [`Event`]s.

use std::sync::atomic::Ordering;
use std::sync::mpsc::{Receiver, Sender};
use std::sync::{Arc, Mutex};
use std::time::Duration;

use webkvm_protocol::backoff::Backoff;
use webkvm_protocol::link::{Action, Credentials, DeviceInfo, Session};
use webkvm_protocol::messages::{DeviceMessage, FirmwarePhase};
use webkvm_protocol::ota::{self as image, check_offer, Receiver as ImageReceiver};
use webkvm_protocol::setup::{link_url, Progress};
use webkvm_protocol::{close_code, elapsed, link::to_text, SUBPROTOCOL};

use crate::hw::{PressRequest, Presses};
use crate::ota::{self, SlotWriter};
use crate::store::Provisioning;
use crate::ws::{BinaryHandler, Options, WsClient, WsEvent};
use crate::{logger, sys, wifi, Event, Shared};

/// Where the link connects, and as what.
#[derive(Clone, Debug)]
pub struct Target {
    pub host: String,
    pub credentials: Credentials,
}

const CONNECT_TIMEOUT_MS: u32 = 30_000;
const LOG_EVERY_MS: u32 = 1_000;
const LOG_LINES: usize = 20;
const HEALTH_EVERY_MS: u32 = 60_000;

struct OtaJob {
    reply_to: u32,
    image: ImageReceiver<SlotWriter>,
}

/// How a socket ended.
#[derive(Default)]
struct Ended {
    lasted_ms: u32,
    refused: bool,
    close_code: Option<u16>,
    detail: String,
    superseded: bool,
}

struct Socket {
    client: WsClient,
    generation: u32,
    session: Option<Session>,
    connected_at: Option<u32>,
    adopted: bool,
    /// Why this side closed the socket.
    closed: Option<String>,
    last_log: u32,
    last_health: u32,
}

struct Link {
    shared: Arc<Shared>,
    events: Receiver<Event>,
    tx: Sender<Event>,
    presses: Option<Presses>,
    generation: u32,
    backoff: Backoff,
    ota: Arc<Mutex<Option<OtaJob>>>,
}

pub fn start(
    shared: Arc<Shared>,
    events: Receiver<Event>,
    tx: Sender<Event>,
    presses: Option<Presses>,
) -> anyhow::Result<()> {
    let link =
        Link { shared, events, tx, presses, generation: 0, backoff: Backoff::new(), ota: Arc::new(Mutex::new(None)) };
    std::thread::Builder::new().name("link".into()).stack_size(12 * 1024).spawn(move || link.run())?;
    Ok(())
}

/// A send can wait up to 5 s on a stalled socket, and some actions send several: each one feeds the watchdog.
fn send(socket: &Socket, msg: &DeviceMessage) {
    sys::feed_watchdog();
    if let Err(e) = socket.client.send_text(&to_text(msg)) {
        log::warn!(target: "link", "{e}");
    }
}

impl Link {
    fn run(mut self) -> ! {
        let _task = sys::name_this_task("link");
        sys::watch_this_thread();
        loop {
            let (target, version) = self.wait_for_target();
            let ended = self.run_socket(&target, version);
            let delay = self.after_socket(&target, &ended);
            self.wait(delay, version);
        }
    }

    fn target_version(&self) -> u32 {
        self.shared.target_version.load(Ordering::Relaxed)
    }

    /// Events that arrive with no socket to act on are dropped: `state` goes out fresh on adoption.
    fn idle(&self, ms: u64) {
        sys::feed_watchdog();
        let _ = self.events.recv_timeout(Duration::from_millis(ms));
    }

    fn wait_for_target(&self) -> (Target, u32) {
        loop {
            if wifi::is_up() {
                let version = self.target_version();
                if let Some(target) = self.shared.target.lock().unwrap().clone() {
                    return (target, version);
                }
            }
            self.idle(200);
        }
    }

    fn wait(&self, delay_ms: u32, version: u32) {
        let start = sys::uptime_ms();
        while elapsed(sys::uptime_ms(), start) < delay_ms && self.target_version() == version {
            self.idle(100);
        }
    }

    fn device_info(&self) -> DeviceInfo {
        DeviceInfo { pending_verify: self.shared.pending_verify.load(Ordering::Relaxed), ..self.shared.info.clone() }
    }

    fn binary_handler(&self, generation: u32) -> BinaryHandler {
        let job = self.ota.clone();
        let tx = self.tx.clone();
        Arc::new(move |frame: &[u8]| {
            let events = match job.lock().unwrap().as_mut() {
                Some(job) => job.image.frame(frame),
                None => {
                    log::warn!(target: "ota", "a firmware frame with no update running");
                    return;
                }
            };
            for e in events {
                let _ = tx.send(Event::Ota(generation, e));
            }
        })
    }

    fn run_socket(&mut self, target: &Target, version: u32) -> Ended {
        self.generation = self.generation.wrapping_add(1);
        let generation = self.generation;
        let url = link_url(&target.host);
        #[cfg(bench_plain_ws)]
        let url = url.replacen("wss://", "ws://", 1);
        let setup = target.credentials.is_setup();
        log::info!(target: "link", "connecting to {url}{}", if setup { " to be set up" } else { "" });
        let user_agent = format!("webkvm-xiao/{}", self.shared.info.firmware);
        let authorization = target.credentials.authorization();
        let options = Options {
            url: &url,
            subprotocol: SUBPROTOCOL,
            authorization: &authorization,
            user_agent: &user_agent,
            generation,
        };
        let client = match WsClient::connect(&options, self.tx.clone(), self.binary_handler(generation)) {
            Ok(c) => c,
            Err(e) => {
                sys::log_memory("link start failed");
                return Ended { detail: e.to_string(), ..Default::default() };
            }
        };
        let started = sys::uptime_ms();
        let mut socket = Socket {
            client,
            generation,
            session: None,
            connected_at: None,
            adopted: false,
            closed: None,
            last_log: started,
            last_health: started,
        };
        let mut ended = Ended::default();
        loop {
            sys::feed_watchdog();
            if self.target_version() != version {
                ended.superseded = true;
                socket.client.close();
                break;
            }
            if socket.session.is_none() && elapsed(sys::uptime_ms(), started) > CONNECT_TIMEOUT_MS {
                ended.detail = "no answer in 30 s".into();
                break;
            }
            match self.events.recv_timeout(Duration::from_millis(50)) {
                Ok(Event::Ws(g, ev)) if g == generation => match ev {
                    WsEvent::Connected => {
                        socket.connected_at = Some(sys::uptime_ms());
                        let (session, hello) = Session::new(&self.device_info(), sys::uptime_s(), setup);
                        send(&socket, &hello);
                        socket.session = Some(session);
                    }
                    WsEvent::Text(text) => {
                        let actions = match socket.session.as_mut() {
                            Some(s) => s.on_text(&text, &mut sys::fill_random),
                            None => Vec::new(),
                        };
                        self.perform(&mut socket, target, actions);
                    }
                    WsEvent::CloseFrame(code) => ended.close_code = code,
                    WsEvent::Failed { status, detail } => {
                        ended.refused = status == Some(401);
                        ended.detail = match status {
                            Some(s) => format!("the upgrade was answered {s}"),
                            None => detail,
                        };
                        break;
                    }
                    WsEvent::Gone => break,
                },
                Ok(Event::Jp1(state)) => {
                    if socket.adopted && !self.shared.safe_mode {
                        if let Some(s) = socket.session.as_mut() {
                            let msg = s.state(state);
                            send(&socket, &msg);
                        }
                    }
                }
                Ok(Event::Pressed { generation: g, reply_to, input }) if g == generation => {
                    if let Some(s) = socket.session.as_mut() {
                        let msg = s.pressed(reply_to, input);
                        send(&socket, &msg);
                    }
                }
                Ok(Event::Ota(g, ev)) if g == generation => self.on_ota(&mut socket, ev),
                _ => {}
            }
            if let Some(why) = socket.closed.take() {
                ended.detail = why;
                break;
            }
            if socket.adopted {
                self.periodic(&mut socket);
            }
        }
        ended.lasted_ms = socket.connected_at.map_or(0, |c| elapsed(sys::uptime_ms(), c));
        if let Some(mut job) = self.ota.lock().unwrap().take() {
            log::warn!(target: "ota", "the socket ended during an update: dropping it");
            job.image.abort();
        }
        self.shared.link_up.store(false, Ordering::Relaxed);
        sys::unwatched(|| drop(socket));
        ended
    }

    fn periodic(&self, socket: &mut Socket) {
        let now = sys::uptime_ms();
        let Some(session) = socket.session.as_mut() else { return };
        let mut out = Vec::new();
        if !self.shared.safe_mode {
            if let Some(lines) = self.shared.serial.lock().unwrap().take_batch(now) {
                out.push(session.serial(&self.shared.info.boot_id, lines, false));
            }
        }
        if logger::take_kvm_waiting() || elapsed(now, socket.last_log) >= LOG_EVERY_MS {
            socket.last_log = now;
            let lines = logger::take(LOG_LINES);
            if !lines.is_empty() {
                out.push(session.log(lines));
            }
        }
        if elapsed(now, socket.last_health) >= HEALTH_EVERY_MS {
            socket.last_health = now;
            let t = sys::chip_temperature();
            out.push(session.health(
                sys::rssi(),
                sys::free_heap(),
                sys::heap_low_water(),
                if t.is_finite() { t as f64 } else { 0.0 },
                sys::uptime_s(),
            ));
        }
        for msg in &out {
            send(socket, msg);
        }
    }

    fn perform(&mut self, socket: &mut Socket, target: &Target, actions: Vec<Action>) {
        let mut queue: std::collections::VecDeque<Action> = actions.into();
        while let Some(action) = queue.pop_front() {
            match action {
                Action::Send(msg) => send(socket, &msg),
                Action::Close(why) => {
                    log::warn!(target: "link", "closing the socket: {why}");
                    socket.client.close();
                    socket.closed = Some(why);
                    return;
                }
                Action::Welcomed { setup } => {
                    log::info!(target: "link", "welcomed{}", if setup { " for setup" } else { "" });
                }
                Action::Adopted => {
                    sys::log_memory("adopted");
                    socket.adopted = true;
                    self.shared.link_up.store(true, Ordering::Relaxed);
                    socket.last_health = sys::uptime_ms().wrapping_sub(HEALTH_EVERY_MS);
                    if !self.shared.safe_mode {
                        let state = *self.shared.jp1.lock().unwrap();
                        if let Some(s) = socket.session.as_mut() {
                            let msg = s.state(state);
                            send(socket, &msg);
                        }
                    }
                    self.send_firmware_status(socket);
                }
                Action::FirmwareConfirm { reply_to } => {
                    let on_trial = self.shared.pending_verify.swap(false, Ordering::Relaxed);
                    if on_trial {
                        ota::mark_valid();
                    }
                    if let Some(s) = socket.session.as_mut() {
                        let msg = s.trial_answer(reply_to, on_trial);
                        send(socket, &msg);
                    }
                    self.send_firmware_status(socket);
                }
                Action::FirmwareReject { reply_to } => {
                    let on_trial = self.shared.pending_verify.load(Ordering::Relaxed);
                    if let Some(s) = socket.session.as_mut() {
                        let msg = s.trial_answer(reply_to, on_trial);
                        send(socket, &msg);
                    }
                    if on_trial {
                        sys::sleep_ms(300);
                        socket.client.close();
                        ota::roll_back("WebKVM rejected this image");
                    }
                }
                Action::Press { reply_to, input } => {
                    let refused = match &self.presses {
                        Some(p) => p.request(PressRequest { generation: socket.generation, reply_to, input }).err(),
                        None => Some("presses are not running"),
                    };
                    if let (Some(why), Some(s)) = (refused, socket.session.as_mut()) {
                        let msg = s.ack_msg(reply_to, false, Some(why));
                        send(socket, &msg);
                    }
                }
                Action::ReplaySerial => {
                    let batches = self.shared.serial.lock().unwrap().replay();
                    let msgs: Vec<DeviceMessage> = match socket.session.as_mut() {
                        Some(s) => {
                            batches.into_iter().map(|lines| s.serial(&self.shared.info.boot_id, lines, true)).collect()
                        }
                        None => Vec::new(),
                    };
                    for msg in &msgs {
                        send(socket, msg);
                    }
                }
                Action::Firmware { reply_to, version, size, sha256 } => {
                    let answer = self.offer(reply_to, &version, size, &sha256);
                    if let Some(s) = socket.session.as_mut() {
                        let msg = s.ack_msg(reply_to, answer.is_ok(), answer.as_ref().err().map(String::as_str));
                        send(socket, &msg);
                    }
                }
                Action::ResetToSetup => {
                    sys::sleep_ms(300);
                    socket.client.close();
                    crate::reset_to_setup(&self.shared.store, "WebKVM asked for it");
                }
                Action::Restart => {
                    log::warn!(target: "link", "restarting: WebKVM asked for it");
                    sys::sleep_ms(300);
                    socket.client.close();
                    sys::restart();
                }
                Action::ShowCode(code) => {
                    log::info!(target: "setup", "showing the confirmation code");
                    *self.shared.progress.lock().unwrap() = Progress::Confirm { code };
                }
                Action::StoreCredential { reply_to, device_id, credential } => {
                    let stored = self.store_credential(target, &device_id, &credential);
                    if let Some(s) = socket.session.as_mut() {
                        queue.extend(s.credential_stored(reply_to, stored));
                    }
                }
                Action::Ignored(why) => log::warn!(target: "link", "ignored: {why}"),
            }
        }
    }

    /// Checks a firmware offer and opens the other slot; `Err` is the refusal.
    fn offer(&self, reply_to: u32, version: &str, size: u32, sha256: &str) -> Result<(), String> {
        let mut job = self.ota.lock().unwrap();
        let busy = if job.as_ref().is_some_and(|j| j.image.is_receiving()) {
            Some("an update is already running")
        } else if self.presses.as_ref().is_some_and(Presses::busy) {
            Some("a press is in progress")
        } else {
            None
        };
        let on_trial = self.shared.pending_verify.load(Ordering::Relaxed);
        let offer = check_offer(version, size, sha256, &self.shared.info.firmware, on_trial, ota::slot_size(), busy)?;
        let writer = SlotWriter::begin().map_err(|e| e.to_string())?;
        log::info!(target: "ota", "taking firmware {version}, {size} bytes");
        *job = Some(OtaJob { reply_to, image: ImageReceiver::new(offer, writer) });
        Ok(())
    }

    fn on_ota(&self, socket: &mut Socket, event: image::Event) {
        let (reply_to, received) = match self.ota.lock().unwrap().as_ref() {
            Some(job) => (job.reply_to, job.image.received()),
            None => return,
        };
        let Some(session) = socket.session.as_mut() else { return };
        let (phase, reason) = match event {
            image::Event::Receiving(_) => (FirmwarePhase::Receiving, None),
            image::Event::Verifying => (FirmwarePhase::Verifying, None),
            image::Event::Failed(why) => {
                log::error!(target: "ota", "the update failed: {why}");
                self.ota.lock().unwrap().take();
                (FirmwarePhase::Failed, Some(why))
            }
            image::Event::Ready => match ota::activate() {
                Ok(()) => (FirmwarePhase::Rebooting, None),
                Err(e) => {
                    self.ota.lock().unwrap().take();
                    (FirmwarePhase::Failed, Some(format!("setting the boot slot: {e}")))
                }
            },
        };
        let rebooting = phase == FirmwarePhase::Rebooting;
        let msg = session.firmware_progress(reply_to, phase, received, reason);
        send(socket, &msg);
        if rebooting {
            log::warn!(target: "ota", "restarting into the new firmware, on trial");
            sys::sleep_ms(500);
            socket.client.close();
            sys::restart();
        }
    }

    /// What the device runs: the hashes and the trial.
    fn send_firmware_status(&self, socket: &mut Socket) {
        let (app, bootloader) = ota::hashes();
        let trial = self.shared.trial_seconds_left();
        if let Some(s) = socket.session.as_mut() {
            let msg = s.firmware_status(app, bootloader, trial);
            send(socket, &msg);
        }
    }

    fn store_credential(&self, target: &Target, device_id: &str, credential: &[u8]) -> Result<(), String> {
        let (wifi_ssid, wifi_pass) =
            self.shared.pending_wifi.lock().unwrap().clone().ok_or("no Wi-Fi network to keep")?;
        let p = Provisioning {
            wifi_ssid,
            wifi_pass,
            link_host: target.host.clone(),
            device_id: device_id.to_string(),
            credential: credential.to_vec(),
        };
        self.shared.store.save_provisioning(&p).map_err(|e| e.to_string())?;
        self.shared.provisioned.store(true, Ordering::Relaxed);
        *self.shared.target.lock().unwrap() = Some(Target {
            host: target.host.clone(),
            credentials: Credentials::Device { credential: credential.to_vec() },
        });
        *self.shared.progress.lock().unwrap() = Progress::Done;
        self.shared.setup_done_at.store(sys::uptime_ms().max(1), Ordering::Relaxed);
        log::info!(target: "setup", "set up as {device_id}");
        Ok(())
    }

    /// Decides the next try's delay, and what the setup page says.
    fn after_socket(&mut self, target: &Target, ended: &Ended) -> u32 {
        if ended.superseded {
            log::info!(target: "link", "the socket was replaced by a new target");
            return 0;
        }
        let setup = target.credentials.is_setup() && *self.shared.progress.lock().unwrap() != Progress::Done;
        let refused = ended.refused || ended.close_code == Some(close_code::CREDENTIAL_REFUSED);
        let page: Option<Progress> = if refused {
            self.backoff.slowest();
            if setup {
                self.clear_target();
                Some(Progress::LinkFailed {
                    message: "WebKVM didn't accept the setup code. Make a new one in WebKVM and send the form again."
                        .into(),
                })
            } else {
                log::error!(target: "link", "WebKVM refused this device's credential");
                None
            }
        } else {
            match ended.close_code {
                Some(close_code::PROTOCOL_UNSUPPORTED) => {
                    self.backoff.slowest();
                    log::error!(target: "link", "WebKVM doesn't speak protocol {}", webkvm_protocol::PROTOCOL);
                    setup
                        .then(|| Progress::LinkFailed { message: "WebKVM needs newer firmware on this device.".into() })
                }
                Some(close_code::SETUP_CANCELLED) => {
                    self.backoff.slowest();
                    if setup {
                        self.clear_target();
                    }
                    setup.then_some(Progress::Cancelled)
                }
                Some(close_code::REPLACED) => {
                    self.backoff.slowest();
                    log::warn!(target: "link", "another socket of this device replaced this one");
                    None
                }
                _ => {
                    self.backoff.socket_closed(ended.lasted_ms);
                    setup.then(|| Progress::LinkFailed {
                        message: format!("Can't reach WebKVM at {}: {}. Trying again.", target.host, why(ended)),
                    })
                }
            }
        };
        if let Some(p) = page {
            *self.shared.progress.lock().unwrap() = p;
        }
        let delay = self.backoff.next_delay(sys::random_u32());
        log::warn!(target: "link", "the socket ended after {} s ({}); next try in {} s", ended.lasted_ms / 1000, why(ended), delay / 1000);
        delay
    }

    fn clear_target(&self) {
        *self.shared.target.lock().unwrap() = None;
        self.shared.target_version.fetch_add(1, Ordering::Relaxed);
    }
}

fn why(ended: &Ended) -> String {
    match (ended.close_code, ended.detail.is_empty()) {
        (Some(code), _) => format!("closed with {code}"),
        (None, false) => ended.detail.clone(),
        (None, true) => "the connection dropped".into(),
    }
}
