//! What the device keeps in flash: NVS namespace `webkvm`. ESPHome's own namespaces are never touched, so a rollback
//! to ESPHome still finds its settings.

use std::sync::Mutex;

use esp_idf_svc::nvs::{EspDefaultNvsPartition, EspNvs, NvsDefault};
use webkvm_protocol::boot::Stored;
use webkvm_protocol::press::LineMap;

const NAMESPACE: &str = "webkvm";
const PROVISIONING_KEYS: [&str; 5] = ["wifi_ssid", "wifi_pass", "link_host", "device_id", "credential"];

/// A set-up device's settings.
#[derive(Clone)]
pub struct Provisioning {
    pub wifi_ssid: String,
    pub wifi_pass: String,
    pub link_host: String,
    pub device_id: String,
    pub credential: Vec<u8>,
}

pub struct Store {
    nvs: Mutex<EspNvs<NvsDefault>>,
}

impl Store {
    pub fn new(partition: EspDefaultNvsPartition) -> anyhow::Result<Self> {
        Ok(Self { nvs: Mutex::new(EspNvs::new(partition, NAMESPACE, true)?) })
    }

    fn get_str(nvs: &EspNvs<NvsDefault>, key: &str) -> Option<String> {
        let mut buf = [0u8; 128];
        nvs.get_str(key, &mut buf).ok().flatten().map(str::to_string)
    }

    /// The provisioning, if all of it is there; the credential is written last, so a write cut short reads as none.
    pub fn provisioning(&self) -> Option<Provisioning> {
        let nvs = self.nvs.lock().unwrap();
        let mut cred = [0u8; 64];
        let credential = nvs.get_blob("credential", &mut cred).ok().flatten()?.to_vec();
        Some(Provisioning {
            wifi_ssid: Self::get_str(&nvs, "wifi_ssid")?,
            wifi_pass: Self::get_str(&nvs, "wifi_pass")?,
            link_host: Self::get_str(&nvs, "link_host")?,
            device_id: Self::get_str(&nvs, "device_id")?,
            credential,
        })
    }

    pub fn save_provisioning(&self, p: &Provisioning) -> anyhow::Result<()> {
        let nvs = self.nvs.lock().unwrap();
        nvs.remove("credential")?;
        nvs.set_str("wifi_ssid", &p.wifi_ssid)?;
        nvs.set_str("wifi_pass", &p.wifi_pass)?;
        nvs.set_str("link_host", &p.link_host)?;
        nvs.set_str("device_id", &p.device_id)?;
        nvs.set_blob("credential", &p.credential)?;
        Ok(())
    }

    /// Reset to setup: forget the Wi-Fi, the link host, the device id and the credential.
    pub fn wipe_provisioning(&self) -> anyhow::Result<()> {
        let nvs = self.nvs.lock().unwrap();
        // The credential first: a wipe cut short leaves the device unprovisioned.
        for key in PROVISIONING_KEYS.iter().rev() {
            nvs.remove(key)?;
        }
        Ok(())
    }

    /// The press map set on the console, if any. Reset to setup keeps it: it belongs to the switch's wiring.
    pub fn lines(&self) -> Option<LineMap> {
        let nvs = self.nvs.lock().unwrap();
        Self::get_str(&nvs, "lines").and_then(|s| LineMap::parse(&s))
    }

    /// `None` goes back to the default.
    pub fn set_lines(&self, lines: Option<LineMap>) -> anyhow::Result<()> {
        let nvs = self.nvs.lock().unwrap();
        match lines {
            Some(l) => nvs.set_str("lines", &l.to_string())?,
            None => {
                nvs.remove("lines")?;
            }
        }
        Ok(())
    }

    pub fn counters(&self) -> Stored {
        let nvs = self.nvs.lock().unwrap();
        Stored {
            power_ups: nvs.get_u8("boot_count").ok().flatten().unwrap_or(0),
            crashes: nvs.get_u8("crash_count").ok().flatten().unwrap_or(0),
            armed: nvs.get_u8("crash_armed").ok().flatten().unwrap_or(0) != 0,
        }
    }

    pub fn set_power_ups(&self, n: u8) {
        let nvs = self.nvs.lock().unwrap();
        if let Err(e) = nvs.set_u8("boot_count", n) {
            log::error!("storing the power-up count: {e}");
        }
    }

    pub fn set_crashes(&self, crashes: u8, armed: bool) {
        let nvs = self.nvs.lock().unwrap();
        if let Err(e) = nvs.set_u8("crash_count", crashes).and_then(|_| nvs.set_u8("crash_armed", armed as u8)) {
            log::error!("storing the crash count: {e}");
        }
    }
}
