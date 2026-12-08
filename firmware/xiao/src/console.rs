//! The USB console: a few commands typed on the XIAO's USB serial port, for the bench.

use std::sync::atomic::Ordering;
use std::sync::Arc;

use log::Level;
use webkvm_protocol::press::LineMap;
use webkvm_protocol::KvmInput;

use crate::{logger, sys, wifi, Shared};

const HELP: &str = "commands: status, mem, lines [4321|default], log debug, log info, reset-setup, restart, help";

pub fn start(shared: Arc<Shared>) -> anyhow::Result<()> {
    std::thread::Builder::new().name("console".into()).stack_size(4 * 1024).spawn(move || {
        let _task = sys::name_this_task("console");
        let mut line = Vec::new();
        let mut byte = [0u8; 1];
        loop {
            // The USB-Serial-JTAG console without its driver never blocks a read: nothing typed reads as -1.
            let n = unsafe { esp_idf_svc::sys::read(0, byte.as_mut_ptr() as *mut _, 1) };
            if n != 1 {
                sys::sleep_ms(50);
                continue;
            }
            match byte[0] {
                b'\r' | b'\n' => {
                    let cmd = String::from_utf8_lossy(&line).trim().to_string();
                    line.clear();
                    if !cmd.is_empty() {
                        run(&shared, &cmd);
                    }
                }
                b if line.len() < 64 => line.push(b),
                _ => {}
            }
        }
    })?;
    Ok(())
}

fn run(shared: &Shared, cmd: &str) {
    match cmd {
        "status" => status(shared),
        "mem" => {
            println!("heap: {}, {} allocations failed", sys::heap(), sys::failed_allocs());
            for (name, bytes) in sys::stack_headroom() {
                println!("  {name:<16} stack headroom {bytes} B");
            }
        }
        "log debug" => {
            logger::set_console_level(Level::Debug);
            println!("console log: debug");
        }
        "log info" => {
            logger::set_console_level(Level::Info);
            println!("console log: info");
        }
        "reset-setup" => crate::reset_to_setup(&shared.store, "typed on the console"),
        "restart" => {
            log::warn!("restarting: typed on the console");
            sys::restart();
        }
        "help" => println!("{HELP}"),
        #[cfg(bench_plain_ws)]
        "crash" => panic!("crash typed on the console (bench image)"),
        "lines" => println!("{}", lines_text(*shared.lines.lock().unwrap())),
        other => match other.strip_prefix("lines ") {
            Some(arg) => set_lines(shared, arg),
            None => println!("unknown command {other:?}; {HELP}"),
        },
    }
}

fn lines_text(lines: LineMap) -> String {
    let pairs: Vec<String> =
        (1..=4).filter_map(|n| KvmInput::new(n)).map(|i| format!("input {i} K{}", lines.line(i))).collect();
    format!("lines {lines}: {}", pairs.join(", "))
}

/// The press map, for a switch wired in another order: four digits, input 1's line first, or `default`.
fn set_lines(shared: &Shared, arg: &str) {
    let lines = match arg.trim() {
        "default" => None,
        digits => match LineMap::parse(digits) {
            Some(l) => Some(l),
            None => {
                println!("lines: four digits naming K1-K4 once each, input 1's line first, e.g. 4321");
                return;
            }
        },
    };
    if let Err(e) = shared.store.set_lines(lines) {
        println!("storing the lines: {e}");
        return;
    }
    let lines = lines.unwrap_or_default();
    *shared.lines.lock().unwrap() = lines;
    log::warn!(target: "kvm", "press map set on the console: {}", lines_text(lines));
}

fn status(shared: &Shared) {
    let info = &shared.info;
    let target = shared.target.lock().unwrap().as_ref().map(|t| t.host.clone());
    println!(
        "firmware {} boot {} reset {:?} slot ota_{}{}",
        info.firmware,
        info.boot_id,
        info.reset_reason,
        info.ota_slot,
        if shared.pending_verify.load(Ordering::Relaxed) { " (on trial)" } else { "" }
    );
    println!(
        "safe mode {} provisioned {} uptime {} s free heap {} B",
        shared.safe_mode,
        shared.provisioned.load(Ordering::Relaxed),
        sys::uptime_s(),
        sys::free_heap()
    );
    println!(
        "wifi {} rssi {} dBm, link {} ({})",
        if wifi::is_up() { "up" } else { "down" },
        sys::rssi(),
        if shared.link_up.load(Ordering::Relaxed) { "up" } else { "down" },
        target.as_deref().unwrap_or("no target")
    );
    println!(
        "kvm {:?}, lines {}, setup {:?}, logs waiting {}",
        *shared.jp1.lock().unwrap(),
        *shared.lines.lock().unwrap(),
        step(shared),
        logger::waiting()
    );
}

fn step(shared: &Shared) -> String {
    serde_json::to_value(&*shared.progress.lock().unwrap())
        .ok()
        .and_then(|v| v.get("step").and_then(|s| s.as_str()).map(str::to_string))
        .unwrap_or_default()
}
