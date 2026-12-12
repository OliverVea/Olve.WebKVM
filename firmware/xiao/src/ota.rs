//! The app slots: which one runs and whether it is on trial, writing the other one, the bootloader's rollback, and
//! the hashes of the running app and the bootloader.

use std::sync::OnceLock;

use esp_idf_svc::sys::*;
use webkvm_protocol::image;
use webkvm_protocol::ota::Sink;

pub struct Running {
    /// 0 or 1.
    pub slot: u8,
    pub pending_verify: bool,
}

pub fn running() -> Running {
    unsafe {
        let part = esp_ota_get_running_partition();
        let slot = if !part.is_null() && (*part).subtype == esp_partition_subtype_t_ESP_PARTITION_SUBTYPE_APP_OTA_1 {
            1
        } else {
            0
        };
        let mut state: esp_ota_img_states_t = 0;
        let pending = !part.is_null()
            && esp_ota_get_state_partition(part, &mut state) == ESP_OK
            && state == esp_ota_img_states_t_ESP_OTA_IMG_PENDING_VERIFY;
        Running { slot, pending_verify: pending }
    }
}

/// WebKVM confirmed the image: keep it.
pub fn mark_valid() {
    let err = unsafe { esp_ota_mark_app_valid_cancel_rollback() };
    if err == ESP_OK {
        log::info!(target: "ota", "this image is marked valid");
    } else {
        log::error!(target: "ota", "marking the image valid failed: {err}");
    }
}

/// Drops the trial image: back to the previous one.
pub fn roll_back(why: &str) -> ! {
    log::error!(target: "ota", "{why}: rolling back");
    unsafe { esp_ota_mark_app_invalid_rollback_and_reboot() };
    crate::sys::restart()
}

/// The bootloader's region: flash from 0 up to the partition table.
const BOOTLOADER_REGION: u32 = 0x8000;

/// The SHA-256 of the running app image and of the bootloader, each over its image's own length (the file's bytes,
/// not the erased flash after it). Read once, the first time they are asked for; `None` when the flash can't be read.
pub fn hashes() -> (Option<[u8; 32]>, Option<[u8; 32]>) {
    static HASHES: OnceLock<(Option<[u8; 32]>, Option<[u8; 32]>)> = OnceLock::new();
    *HASHES.get_or_init(|| {
        let app = unsafe {
            let part = esp_ota_get_running_partition();
            if part.is_null() {
                None
            } else {
                hash_flash((*part).address, (*part).size)
            }
        };
        let bootloader = hash_flash(0, BOOTLOADER_REGION);
        (app, bootloader)
    })
}

fn hash_flash(address: u32, len: u32) -> Option<[u8; 32]> {
    let mut read = |offset: u32, buf: &mut [u8]| {
        crate::sys::feed_watchdog();
        let err = unsafe {
            esp_flash_read(esp_flash_default_chip, buf.as_mut_ptr() as *mut _, address + offset, buf.len() as u32)
        };
        if err == ESP_OK {
            Ok(())
        } else {
            Err(format!("esp_flash_read at {:#x}: {err}", address + offset))
        }
    };
    match image::image_sha256(len, 4096, &mut read) {
        Ok(h) => Some(h),
        Err(e) => {
            log::error!(target: "ota", "hashing the image at {address:#x}: {e}");
            None
        }
    }
}

/// The size of the slot an update would go to.
pub fn slot_size() -> u32 {
    unsafe {
        let part = esp_ota_get_next_update_partition(std::ptr::null());
        if part.is_null() {
            0
        } else {
            (*part).size
        }
    }
}

/// Writes the other slot, erasing sector by sector as it goes.
pub struct SlotWriter {
    handle: esp_ota_handle_t,
    open: bool,
}

impl SlotWriter {
    pub fn begin() -> anyhow::Result<Self> {
        unsafe {
            let partition = esp_ota_get_next_update_partition(std::ptr::null());
            if partition.is_null() {
                anyhow::bail!("no slot to update");
            }
            let mut handle: esp_ota_handle_t = 0;
            esp!(esp_ota_begin(partition, OTA_WITH_SEQUENTIAL_WRITES as usize, &mut handle))?;
            Ok(Self { handle, open: true })
        }
    }
}

/// The written, checked image in the other slot boots next, on trial.
pub fn activate() -> anyhow::Result<()> {
    unsafe {
        let partition = esp_ota_get_next_update_partition(std::ptr::null());
        if partition.is_null() {
            anyhow::bail!("no slot to boot");
        }
        esp!(esp_ota_set_boot_partition(partition))?;
    }
    Ok(())
}

impl Sink for SlotWriter {
    fn write(&mut self, data: &[u8]) -> Result<(), String> {
        let err = unsafe { esp_ota_write(self.handle, data.as_ptr() as *const _, data.len()) };
        if err == ESP_OK {
            Ok(())
        } else {
            Err(format!("esp_ota_write: {err}"))
        }
    }

    fn finish(&mut self) -> Result<(), String> {
        self.open = false;
        let err = unsafe { esp_ota_end(self.handle) };
        if err == ESP_OK {
            Ok(())
        } else {
            Err(format!("esp_ota_end: {err}"))
        }
    }

    fn abort(&mut self) {
        if self.open {
            self.open = false;
            unsafe { esp_ota_abort(self.handle) };
        }
    }
}

impl Drop for SlotWriter {
    fn drop(&mut self) {
        self.abort();
    }
}
