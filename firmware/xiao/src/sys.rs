//! Small things the chip answers: uptime, reset reason, randomness, heap, temperature, signal, GPIO.

use std::sync::atomic::{AtomicU32, Ordering};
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

/// The heap now: free bytes, the largest block one allocation can get, the lowest free since boot, and how many
/// pieces the free bytes are in.
pub struct Heap {
    pub free: u32,
    pub largest: u32,
    pub lowest: u32,
    pub free_blocks: u32,
}

pub fn heap() -> Heap {
    let mut info = multi_heap_info_t::default();
    unsafe { heap_caps_get_info(&mut info, MALLOC_CAP_8BIT) };
    Heap {
        free: info.total_free_bytes as u32,
        largest: info.largest_free_block as u32,
        lowest: info.minimum_free_bytes as u32,
        free_blocks: info.free_blocks as u32,
    }
}

impl std::fmt::Display for Heap {
    fn fmt(&self, f: &mut std::fmt::Formatter) -> std::fmt::Result {
        write!(
            f,
            "free {} B in {} blocks, largest {} B, lowest {} B",
            self.free, self.free_blocks, self.largest, self.lowest
        )
    }
}

static FAILED_ALLOCS: AtomicU32 = AtomicU32::new(0);

/// ESP-IDF calls this when an allocation fails, before Rust's handler aborts: it must not allocate itself.
unsafe extern "C" fn on_failed_alloc(size: usize, caps: u32, function: *const core::ffi::c_char) {
    FAILED_ALLOCS.fetch_add(1, Ordering::Relaxed);
    esp_rom_printf(c"W heap: no %u bytes (caps 0x%x) for %s\n".as_ptr(), size as u32, caps, function);
}

/// Reports failed allocations on the console as they happen.
pub fn watch_heap() {
    unsafe { heap_caps_register_failed_alloc_callback(Some(on_failed_alloc)) };
}

pub fn failed_allocs() -> u32 {
    FAILED_ALLOCS.load(Ordering::Relaxed)
}

/// The firmware's version: its ESP-IDF app header's, which tools/firmware-image.py sets in each image.
pub fn firmware_version() -> &'static str {
    static VERSION: OnceLock<String> = OnceLock::new();
    VERSION.get_or_init(|| unsafe {
        std::ffi::CStr::from_ptr((*esp_app_get_description()).version.as_ptr()).to_string_lossy().into_owned()
    })
}

/// The lowest free heap since boot, cheaply.
pub fn heap_low_water() -> u32 {
    unsafe { esp_get_minimum_free_heap_size() }
}

/// std's threads are all `pthread` to FreeRTOS: each one names itself here, so its stack can be found.
static TASKS: std::sync::Mutex<Vec<(&'static str, usize)>> = std::sync::Mutex::new(Vec::new());
const SYSTEM_TASKS: [&std::ffi::CStr; 8] =
    [c"main", c"IDLE", c"esp_timer", c"sys_evt", c"wifi", c"tiT", c"httpd", c"websocket_task"];

/// Holds the calling thread's name until the thread ends.
pub struct TaskName;

pub fn name_this_task(name: &'static str) -> TaskName {
    let handle = unsafe { xTaskGetCurrentTaskHandle() } as usize;
    TASKS.lock().unwrap().push((name, handle));
    TaskName
}

impl Drop for TaskName {
    fn drop(&mut self) {
        let handle = unsafe { xTaskGetCurrentTaskHandle() } as usize;
        TASKS.lock().unwrap().retain(|&(_, h)| h != handle);
    }
}

/// Each task's stack headroom: the fewest bytes it has had free since it started.
pub fn stack_headroom() -> Vec<(String, u32)> {
    // The lock keeps a named thread from ending while its stack is read.
    let tasks = TASKS.lock().unwrap();
    let mut out: Vec<(String, u32)> = tasks
        .iter()
        .map(|&(name, h)| (name.to_string(), unsafe { uxTaskGetStackHighWaterMark(h as TaskHandle_t) }))
        .collect();
    for name in SYSTEM_TASKS {
        let h = unsafe { xTaskGetHandle(name.as_ptr()) };
        if !h.is_null() {
            out.push((name.to_string_lossy().into_owned(), unsafe { uxTaskGetStackHighWaterMark(h) }));
        }
    }
    out
}

/// One log line on the heap at a stage of the device's life; `mem` on the console adds the stacks.
pub fn log_memory(stage: &str) {
    log::info!(target: "webkvm", "heap at {stage}: {}", heap());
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
