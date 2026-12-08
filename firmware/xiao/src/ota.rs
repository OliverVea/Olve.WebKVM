//! The app slots: which one runs and whether it is on trial, writing the other one, and the bootloader's rollback.

use esp_idf_svc::sys::*;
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

/// The image reached WebKVM: keep it.
pub fn mark_valid() {
    let err = unsafe { esp_ota_mark_app_valid_cancel_rollback() };
    if err == ESP_OK {
        log::info!(target: "ota", "this image is marked valid");
    } else {
        log::error!(target: "ota", "marking the image valid failed: {err}");
    }
}

/// The trial image failed its deadline: back to the previous one.
pub fn roll_back() -> ! {
    log::error!(target: "ota", "this image never reached WebKVM: rolling back");
    unsafe { esp_ota_mark_app_invalid_rollback_and_reboot() };
    crate::sys::restart()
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
