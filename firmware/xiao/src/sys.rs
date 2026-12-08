//! Small things the chip answers: uptime, reset reason, randomness, heap, temperature, signal, GPIO.

use std::sync::OnceLock;

use esp_idf_svc::sys::*;
use webkvm_protocol::boot::ResetKind;

pub fn uptime_ms() -> u32 {
    (unsafe { esp_timer_get_time() } / 1_000) as u32
}

pub fn uptime_s() -> u32 {
    (unsafe { esp_timer_get_time() } / 1_000_000) as u32
}

pub fn reset_kind() -> ResetKind {
    #[allow(non_upper_case_globals)]
    match unsafe { esp_reset_reason() } {
        esp_reset_reason_t_ESP_RST_POWERON => ResetKind::PowerOn,
        esp_reset_reason_t_ESP_RST_BROWNOUT => ResetKind::Brownout,
        esp_reset_reason_t_ESP_RST_SW => ResetKind::Software,
        esp_reset_reason_t_ESP_RST_TASK_WDT | esp_reset_reason_t_ESP_RST_INT_WDT | esp_reset_reason_t_ESP_RST_WDT => {
            ResetKind::Watchdog
        }
        esp_reset_reason_t_ESP_RST_PANIC => ResetKind::Panic,
        _ => ResetKind::Other,
    }
}

/// Random bytes: a true RNG while Wi-Fi runs, as it does whenever these are used.
pub fn fill_random(buf: &mut [u8]) {
    unsafe { esp_fill_random(buf.as_mut_ptr() as *mut _, buf.len()) }
}

pub fn random_u32() -> u32 {
    unsafe { esp_random() }
}

/// 4 lower-case hex digits, new each boot.
pub fn boot_id() -> String {
    format!("{:04x}", random_u32() & 0xFFFF)
}

/// The last two bytes of the Wi-Fi MAC, as 4 upper-case hex digits (the setup network's name).
pub fn mac_suffix() -> String {
    let mut mac = [0u8; 6];
    unsafe { esp_read_mac(mac.as_mut_ptr(), esp_mac_type_t_ESP_MAC_WIFI_STA) };
    format!("{:02X}{:02X}", mac[4], mac[5])
}

pub fn free_heap() -> u32 {
    unsafe { esp_get_free_heap_size() }
}

struct Sensor(temperature_sensor_handle_t);
unsafe impl Send for Sensor {}
unsafe impl Sync for Sensor {}
static TEMPERATURE: OnceLock<Option<Sensor>> = OnceLock::new();

/// The chip's temperature, °C.
pub fn chip_temperature() -> f32 {
    let sensor = TEMPERATURE.get_or_init(|| unsafe {
        let config = temperature_sensor_config_t { range_min: -10, range_max: 80, ..Default::default() };
        let mut handle = std::ptr::null_mut();
        (temperature_sensor_install(&config, &mut handle) == ESP_OK && temperature_sensor_enable(handle) == ESP_OK)
            .then_some(Sensor(handle))
    });
    let mut celsius = f32::NAN;
    if let Some(s) = sensor {
        unsafe { temperature_sensor_get_celsius(s.0, &mut celsius) };
    }
    celsius
}

/// The station's signal, dBm, or 0 when not connected.
pub fn rssi() -> i32 {
    let mut info = wifi_ap_record_t::default();
    if unsafe { esp_wifi_sta_get_ap_info(&mut info) } == ESP_OK {
        info.rssi as i32
    } else {
        0
    }
}

pub fn restart() -> ! {
    log::logger().flush();
    unsafe { esp_restart() }
}

pub fn sleep_ms(ms: u64) {
    std::thread::sleep(std::time::Duration::from_millis(ms));
}

/// The task watchdog (10 s, `sdkconfig.defaults`) for the calling thread.
pub fn watch_this_thread() {
    unsafe { esp_task_wdt_add(std::ptr::null_mut()) };
}

pub fn feed_watchdog() {
    unsafe { esp_task_wdt_reset() };
}

/// Runs `f` with the calling thread off the watchdog, for a call that can block longer than it allows.
pub fn unwatched<T>(f: impl FnOnce() -> T) -> T {
    unsafe { esp_task_wdt_delete(std::ptr::null_mut()) };
    let out = f();
    watch_this_thread();
    out
}

/// GPIO by number, set up through ESP-IDF directly so the output level is set before the pin drives anything.
pub mod gpio {
    use esp_idf_svc::sys::*;

    /// An open-drain button line, released (high-Z) before its output is enabled; never push-pull.
    pub fn button_line(pin: i32) {
        unsafe {
            gpio_set_level(pin, 1);
            let conf = gpio_config_t {
                pin_bit_mask: 1u64 << pin,
                mode: gpio_mode_t_GPIO_MODE_OUTPUT_OD,
                pull_up_en: gpio_pullup_t_GPIO_PULLUP_DISABLE,
                pull_down_en: gpio_pulldown_t_GPIO_PULLDOWN_DISABLE,
                intr_type: gpio_int_type_t_GPIO_INTR_DISABLE,
                ..Default::default()
            };
            gpio_config(&conf);
            gpio_set_level(pin, 1);
        }
    }

    /// A plain input, no pulls.
    pub fn input(pin: i32) {
        input_with_pullup(pin, false);
    }

    pub fn input_with_pullup(pin: i32, pullup: bool) {
        unsafe {
            let conf = gpio_config_t {
                pin_bit_mask: 1u64 << pin,
                mode: gpio_mode_t_GPIO_MODE_INPUT,
                pull_up_en: if pullup { gpio_pullup_t_GPIO_PULLUP_ENABLE } else { gpio_pullup_t_GPIO_PULLUP_DISABLE },
                pull_down_en: gpio_pulldown_t_GPIO_PULLDOWN_DISABLE,
                intr_type: gpio_int_type_t_GPIO_INTR_DISABLE,
                ..Default::default()
            };
            gpio_config(&conf);
        }
    }

    pub fn high(pin: i32) -> bool {
        unsafe { gpio_get_level(pin) != 0 }
    }

    pub fn set(pin: i32, high: bool) {
        unsafe { gpio_set_level(pin, high as u32) };
    }
}
