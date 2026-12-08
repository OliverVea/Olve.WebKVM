//! Wi-Fi: the station, and the setup network next to it while the device is being set up.
//!
//! The driver keeps nothing in flash (the firmware's own NVS namespace holds the network), and reconnects are this
//! module's job: [`Wifi::tick`] retries every 5 s while the station has a network and no link.

use std::net::Ipv4Addr;
use std::sync::atomic::{AtomicBool, AtomicU16, AtomicU32, Ordering};

use esp_idf_svc::eventloop::{EspSubscription, EspSystemEventLoop, System};
use esp_idf_svc::hal::modem::Modem;
use esp_idf_svc::ipv4::{self, Mask, RouterConfiguration, Subnet};
use esp_idf_svc::netif::{EspNetif, IpEvent, NetifConfiguration, NetifStack};
use esp_idf_svc::wifi::{
    AccessPointConfiguration, AuthMethod, ClientConfiguration, Configuration, EspWifi, WifiDriver, WifiEvent,
};

use crate::sys;

pub const SETUP_PASSWORD: &str = "webkvm-setup";
/// The device on the setup network: its address, its DHCP server's gateway and the DNS it hands out.
pub const SETUP_IP: Ipv4Addr = Ipv4Addr::new(192, 168, 4, 1);
const RETRY_MS: u32 = 5_000;

static UP: AtomicBool = AtomicBool::new(false);
static CHANGED_AT: AtomicU32 = AtomicU32::new(0);
static DISCONNECTS: AtomicU32 = AtomicU32::new(0);
static LAST_REASON: AtomicU16 = AtomicU16::new(0);

/// The station has an address.
pub fn is_up() -> bool {
    UP.load(Ordering::Relaxed)
}

/// Uptime (ms) of the last up/down change.
pub fn changed_at() -> u32 {
    CHANGED_AT.load(Ordering::Relaxed)
}

/// Disconnects so far, and the last one's reason code.
pub fn disconnects() -> (u32, u16) {
    (DISCONNECTS.load(Ordering::Relaxed), LAST_REASON.load(Ordering::Relaxed))
}

/// What the setup page says about a failed join.
pub fn failure_message(reason: u16, ssid: &str) -> String {
    match reason {
        201 | 210 | 211 => {
            format!("No network called \"{ssid}\" was found that this device can join (2.4 GHz, WPA2 or WPA3).")
        }
        2 | 15 | 202 | 204 => format!("\"{ssid}\" didn't accept the password."),
        0 => format!("Joining \"{ssid}\" took too long."),
        r => format!("Joining \"{ssid}\" failed (reason {r})."),
    }
}

pub struct Wifi {
    wifi: EspWifi<'static>,
    client: ClientConfiguration,
    ap: Option<AccessPointConfiguration>,
    last_try: u32,
    _subscriptions: [EspSubscription<'static, System>; 2],
}

impl Wifi {
    pub fn new(modem: Modem<'static>, sysloop: EspSystemEventLoop) -> anyhow::Result<Self> {
        // esp-idf-svc's default router is 192.168.71.1 and hands out Google's DNS, which the captive DNS never sees.
        let ap = EspNetif::new_with_conf(&NetifConfiguration {
            ip_configuration: Some(ipv4::Configuration::Router(RouterConfiguration {
                subnet: Subnet { gateway: SETUP_IP, mask: Mask(24) },
                dhcp_enabled: true,
                dns: Some(SETUP_IP),
                secondary_dns: None,
            })),
            ..NetifConfiguration::wifi_default_router()
        })?;
        let driver = WifiDriver::new(modem, sysloop.clone(), None)?;
        let wifi = EspWifi::wrap_all(driver, EspNetif::new(NetifStack::Sta)?, ap)?;
        let wifi_events = sysloop.subscribe::<WifiEvent, _>(|event| {
            if let WifiEvent::StaDisconnected(d) = event {
                LAST_REASON.store(d.reason(), Ordering::Relaxed);
                DISCONNECTS.fetch_add(1, Ordering::Relaxed);
                if UP.swap(false, Ordering::Relaxed) {
                    CHANGED_AT.store(sys::uptime_ms(), Ordering::Relaxed);
                    log::warn!(target: "wifi", "disconnected (reason {})", d.reason());
                }
            }
        })?;
        let ip_events = sysloop.subscribe::<IpEvent, _>(|event| {
            if let IpEvent::DhcpIpAssigned(a) = event {
                if !UP.swap(true, Ordering::Relaxed) {
                    CHANGED_AT.store(sys::uptime_ms(), Ordering::Relaxed);
                }
                log::info!(target: "wifi", "connected, address {}", a.ip());
            }
        })?;
        Ok(Self {
            wifi,
            client: ClientConfiguration::default(),
            ap: None,
            last_try: 0,
            _subscriptions: [wifi_events, ip_events],
        })
    }

    fn client_config(ssid: &str, password: &str) -> anyhow::Result<ClientConfiguration> {
        Ok(ClientConfiguration {
            ssid: ssid.try_into().map_err(|_| anyhow::anyhow!("the SSID is too long"))?,
            password: password.try_into().map_err(|_| anyhow::anyhow!("the password is too long"))?,
            auth_method: if password.is_empty() { AuthMethod::None } else { AuthMethod::WPA2Personal },
            ..Default::default()
        })
    }

    fn apply(&mut self) -> anyhow::Result<()> {
        let conf = match &self.ap {
            Some(ap) => Configuration::Mixed(self.client.clone(), ap.clone()),
            None => Configuration::Client(self.client.clone()),
        };
        self.wifi.set_configuration(&conf)?;
        if !self.wifi.is_started()? {
            self.wifi.start()?;
        }
        Ok(())
    }

    fn wants_station(&self) -> bool {
        !self.client.ssid.is_empty()
    }

    /// A set-up device: the station only.
    pub fn start_station(&mut self, ssid: &str, password: &str) -> anyhow::Result<()> {
        self.client = Self::client_config(ssid, password)?;
        self.apply()?;
        self.try_connect();
        Ok(())
    }

    /// Setup: the setup network `WebKVM-setup-XXXX` (WPA3, password `webkvm-setup`) at 192.168.4.1, and an idle
    /// station for scanning and joining.
    pub fn start_setup(&mut self) -> anyhow::Result<String> {
        let ssid = format!("WebKVM-setup-{}", sys::mac_suffix());
        self.ap = Some(AccessPointConfiguration {
            ssid: ssid.as_str().try_into().map_err(|_| anyhow::anyhow!("the setup SSID is too long"))?,
            password: SETUP_PASSWORD.try_into().map_err(|_| anyhow::anyhow!("the setup password is too long"))?,
            auth_method: AuthMethod::WPA3Personal,
            channel: 1,
            max_connections: 4,
            ..Default::default()
        });
        self.apply()?;
        log::info!(target: "setup", "setup network {ssid} is up at {SETUP_IP}");
        Ok(ssid)
    }

    pub fn setup_network_on(&self) -> bool {
        self.ap.is_some()
    }

    pub fn stop_setup_network(&mut self) -> anyhow::Result<()> {
        if self.ap.take().is_some() {
            self.apply()?;
            log::info!(target: "setup", "setup network is off");
        }
        Ok(())
    }

    /// Setup: join this network instead of any earlier one.
    pub fn join(&mut self, ssid: &str, password: &str) -> anyhow::Result<()> {
        let _ = self.wifi.disconnect();
        self.client = Self::client_config(ssid, password)?;
        self.apply()?;
        self.try_connect();
        Ok(())
    }

    /// Setup: stop trying a network that failed.
    pub fn forget(&mut self) {
        self.client = ClientConfiguration::default();
        let _ = self.wifi.disconnect();
        let _ = self.apply();
    }

    /// Networks in range, strongest first, each SSID once: (ssid, dBm, needs a password).
    pub fn scan(&mut self) -> anyhow::Result<Vec<(String, i8, bool)>> {
        let mut seen: Vec<(String, i8, bool)> = Vec::new();
        for ap in self.wifi.scan()? {
            if ap.ssid.is_empty() || seen.iter().any(|(s, _, _)| s == ap.ssid.as_str()) {
                continue;
            }
            let secured = !matches!(ap.auth_method, None | Some(AuthMethod::None));
            seen.push((ap.ssid.to_string(), ap.signal_strength, secured));
        }
        seen.sort_by_key(|(_, rssi, _)| -(*rssi as i32));
        Ok(seen)
    }

    fn try_connect(&mut self) {
        self.last_try = sys::uptime_ms();
        if let Err(e) = self.wifi.connect() {
            log::debug!(target: "wifi", "connect: {e}");
        }
    }

    /// Called often: reconnects a station that lost its network.
    pub fn tick(&mut self) {
        if self.wants_station() && !is_up() && webkvm_protocol::elapsed(sys::uptime_ms(), self.last_try) >= RETRY_MS {
            if !self.wifi.is_connected().unwrap_or(false) {
                self.try_connect();
            }
        }
    }
}
