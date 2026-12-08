//! Setup: the page at http://192.168.4.1/ on the setup network, the DNS that sends every name there, and the worker
//! that joins the owner's Wi-Fi and hands the link its setup code.

use std::net::{Ipv4Addr, UdpSocket};
use std::sync::atomic::Ordering;
use std::sync::mpsc::{sync_channel, SyncSender, TrySendError};
use std::sync::Arc;

use esp_idf_svc::http::server::{Configuration, EspHttpServer};
use esp_idf_svc::http::Method;
use esp_idf_svc::io::Write as _;
use webkvm_protocol::captive;
use webkvm_protocol::link::Credentials;
use webkvm_protocol::setup::{parse_form, Progress, SetupForm};

use crate::link::Target;
use crate::{sys, wifi, Shared};

const PAGE: &str = include_str!("setup.html");
const JOIN_TIMEOUT_MS: u32 = 20_000;
const FORM_ANSWER_MS: u64 = 500;
const FORM_MAX: usize = 1024;

pub struct Portal {
    _server: EspHttpServer<'static>,
}

pub fn start(shared: Arc<Shared>) -> anyhow::Result<Portal> {
    start_dns()?;
    let jobs = start_worker(shared.clone())?;
    let mut server = EspHttpServer::new(&Configuration {
        uri_match_wildcard: true,
        max_uri_handlers: 8,
        stack_size: 9 * 1024,
        ..Default::default()
    })?;

    server.fn_handler("/", Method::Get, |req| {
        req.into_response(200, None, &[("Content-Type", "text/html; charset=utf-8"), ("Cache-Control", "no-store")])?
            .write_all(PAGE.as_bytes())
    })?;

    let s = shared.clone();
    server.fn_handler("/status", Method::Get, move |req| {
        let body = serde_json::to_string(&*s.progress.lock().unwrap()).unwrap_or_default();
        req.into_response(200, None, &[("Content-Type", "application/json"), ("Cache-Control", "no-store")])?
            .write_all(body.as_bytes())
    })?;

    let s = shared.clone();
    server.fn_handler("/scan", Method::Get, move |req| {
        let found = s.wifi.lock().unwrap().scan();
        let body = match found {
            Ok(list) => serde_json::to_string(
                &list
                    .iter()
                    .map(|(ssid, rssi, secure)| serde_json::json!({"ssid": ssid, "rssi": rssi, "secure": secure}))
                    .collect::<Vec<_>>(),
            )
            .unwrap_or_default(),
            Err(e) => {
                log::warn!(target: "setup", "scan: {e}");
                "[]".to_string()
            }
        };
        req.into_response(200, None, &[("Content-Type", "application/json"), ("Cache-Control", "no-store")])?
            .write_all(body.as_bytes())
    })?;

    let s = shared.clone();
    server.fn_handler("/setup", Method::Post, move |mut req| {
        let mut body = Vec::new();
        let mut buf = [0u8; 256];
        loop {
            let n = req.read(&mut buf)?;
            if n == 0 || body.len() + n > FORM_MAX {
                body.extend_from_slice(&buf[..n.min(FORM_MAX.saturating_sub(body.len()))]);
                break;
            }
            body.extend_from_slice(&buf[..n]);
        }
        let answer = match SetupForm::from_pairs(parse_form(&String::from_utf8_lossy(&body))) {
            Err(why) => Err(why.to_string()),
            Ok(form) => match (form.ssid.clone(), jobs.try_send(form)) {
                (ssid, Ok(())) => {
                    *s.progress.lock().unwrap() = Progress::JoiningWifi { ssid };
                    Ok(())
                }
                (_, Err(TrySendError::Full(_))) => Err("Setup is already joining a network: wait for it.".to_string()),
                (_, Err(TrySendError::Disconnected(_))) => Err("Setup has stopped: restart the device.".to_string()),
            },
        };
        let (status, text) = match answer {
            Ok(()) => (200, "{\"ok\":true}".to_string()),
            Err(why) => (400, serde_json::json!({"ok": false, "message": why}).to_string()),
        };
        req.into_response(status, None, &[("Content-Type", "application/json")])?.write_all(text.as_bytes())
    })?;

    let s = shared.clone();
    server.fn_handler("/retry", Method::Post, move |req| {
        let mut progress = s.progress.lock().unwrap();
        if !matches!(*progress, Progress::Done | Progress::JoiningWifi { .. }) {
            *s.target.lock().unwrap() = None;
            s.target_version.fetch_add(1, Ordering::Relaxed);
            *progress = Progress::Form;
        }
        drop(progress);
        req.into_ok_response()?.write_all(b"{\"ok\":true}")
    })?;

    // Everything else, including the phones' captive-portal checks, goes to the page.
    server.fn_handler("/*", Method::Get, |req| {
        let page = format!("http://{}/", wifi::SETUP_IP);
        req.into_response(302, Some("Found"), &[("Location", page.as_str()), ("Cache-Control", "no-store")])?
            .write_all(b"")
    })?;

    log::info!(target: "setup", "setup page is up");
    Ok(Portal { _server: server })
}

/// Answers every A query from the setup network with the device's address on it.
fn start_dns() -> anyhow::Result<()> {
    let socket = UdpSocket::bind((Ipv4Addr::UNSPECIFIED, 53))?;
    std::thread::Builder::new().name("dns".into()).stack_size(3 * 1024).spawn(move || {
        let _task = sys::name_this_task("dns");
        let mut buf = [0u8; 512];
        loop {
            let Ok((n, from)) = socket.recv_from(&mut buf) else {
                sys::sleep_ms(100);
                continue;
            };
            let on_setup_network =
                matches!(from.ip(), std::net::IpAddr::V4(ip) if ip.octets()[..3] == wifi::SETUP_IP.octets()[..3]);
            if !on_setup_network {
                continue;
            }
            if let Some(answer) = captive::answer(&buf[..n], wifi::SETUP_IP.octets()) {
                let _ = socket.send_to(&answer, from);
            }
        }
    })?;
    Ok(())
}

/// One setup attempt at a time: join the network, then point the link at WebKVM with the setup code.
fn start_worker(shared: Arc<Shared>) -> anyhow::Result<SyncSender<SetupForm>> {
    let (tx, rx) = sync_channel::<SetupForm>(1);
    std::thread::Builder::new().name("setup".into()).stack_size(5 * 1024).spawn(move || {
        let _task = sys::name_this_task("setup");
        while let Ok(form) = rx.recv() {
            join_and_connect(&shared, form);
        }
    })?;
    Ok(tx)
}

fn set_progress(shared: &Shared, p: Progress) {
    *shared.progress.lock().unwrap() = p;
}

fn join_and_connect(shared: &Shared, form: SetupForm) {
    log::info!(target: "setup", "joining the owner's network");
    set_progress(shared, Progress::JoiningWifi { ssid: form.ssid.clone() });
    *shared.target.lock().unwrap() = None;
    shared.target_version.fetch_add(1, Ordering::Relaxed);
    *shared.pending_wifi.lock().unwrap() = None;

    // Joining restarts the setup network and drops the phone: let the form's answer go out first.
    sys::sleep_ms(FORM_ANSWER_MS);
    let was_up = wifi::is_up();
    if let Err(e) = shared.wifi.lock().unwrap().join(&form.ssid, &form.password) {
        set_progress(shared, Progress::WifiFailed { message: e.to_string() });
        return;
    }
    if was_up {
        // Let the old network's disconnect land before counting this one's.
        sys::sleep_ms(1_000);
    }
    let (disconnects_before, _) = wifi::disconnects();
    let start = sys::uptime_ms();
    loop {
        sys::sleep_ms(200);
        if wifi::is_up() {
            break;
        }
        // One failed attempt can be the network's hiccup; the station retries every 5 s.
        let (disconnects, reason) = wifi::disconnects();
        let failed = disconnects.wrapping_sub(disconnects_before);
        let timed_out = webkvm_protocol::elapsed(sys::uptime_ms(), start) >= JOIN_TIMEOUT_MS;
        if failed >= 2 || timed_out {
            let reason = if failed > 0 { reason } else { 0 };
            log::warn!(target: "setup", "joining failed (reason {reason})");
            shared.wifi.lock().unwrap().forget();
            set_progress(shared, Progress::WifiFailed { message: wifi::failure_message(reason, &form.ssid) });
            return;
        }
    }
    *shared.pending_wifi.lock().unwrap() = Some((form.ssid.clone(), form.password.clone()));
    set_progress(shared, Progress::Connecting { host: form.link_host.clone() });
    *shared.target.lock().unwrap() =
        Some(Target { host: form.link_host, credentials: Credentials::Setup { code: form.setup_code } });
    shared.target_version.fetch_add(1, Ordering::Relaxed);
}
