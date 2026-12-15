//! One lock around every read and write of a TLS connection.
//!
//! `esp_websocket_client` reads in its own task and releases its lock while it does, so the link thread's sends run
//! at the same time on the same mbedTLS context. With `CONFIG_MBEDTLS_DYNAMIC_BUFFER` a read frees and swaps that
//! context's buffers: a write in between found `in_ctr` NULL and panicked (0.1.0+73001d8d06fc and
//! 0.1.0+6cc5015cf1ec, during a firmware download; README, "Memory", says why the buffers stay dynamic).
//!
//! build.rs wraps esp-tls's `esp_mbedtls_read`, `esp_mbedtls_write` and `esp_mbedtls_get_bytes_avail` at link time
//! (`--wrap`): esp-tls calls them through `tls->read` / `tls->write`, which `esp_tls.c` sets, so every TLS connection
//! takes this lock. It is recursive, so a write from inside a read (a pong) on the same task can't deadlock.

use std::ffi::c_char;
use std::sync::OnceLock;

use esp_idf_svc::sys::*;

/// `queueQUEUE_TYPE_RECURSIVE_MUTEX` (a cast macro in FreeRTOS's queue.h, so not in the bindings).
const RECURSIVE_MUTEX: u8 = 4;
/// A write waits at most this long for a read to finish, then fails (the link reconnects): under the client's own
/// 5 s send timeout and the link thread's 10 s watchdog. A read waits as long as it takes.
const WRITE_WAIT_TICKS: TickType_t = 4_000 / (1_000 / configTICK_RATE_HZ as TickType_t);

struct Lock(QueueHandle_t);

// A FreeRTOS mutex is made to be taken from any task.
unsafe impl Send for Lock {}
unsafe impl Sync for Lock {}

static LOCK: OnceLock<Lock> = OnceLock::new();

/// Creates the lock; main calls it before any connection.
pub fn init() {
    lock();
}

fn lock() -> QueueHandle_t {
    LOCK.get_or_init(|| {
        let handle = unsafe { xQueueCreateMutex(RECURSIVE_MUTEX) };
        assert!(!handle.is_null(), "no heap for the TLS lock");
        Lock(handle)
    })
    .0
}

struct Held(QueueHandle_t);

impl Held {
    fn take(ticks: TickType_t) -> Option<Self> {
        let handle = lock();
        (unsafe { xQueueTakeMutexRecursive(handle, ticks) } != 0).then_some(Held(handle))
    }
}

impl Drop for Held {
    fn drop(&mut self) {
        unsafe { xQueueGiveMutexRecursive(self.0) };
    }
}

extern "C" {
    fn __real_esp_mbedtls_read(tls: *mut esp_tls_t, data: *mut c_char, datalen: usize) -> isize;
    fn __real_esp_mbedtls_write(tls: *mut esp_tls_t, data: *const c_char, datalen: usize) -> isize;
    fn __real_esp_mbedtls_get_bytes_avail(tls: *mut esp_tls_t) -> isize;
}

#[no_mangle]
unsafe extern "C" fn __wrap_esp_mbedtls_read(tls: *mut esp_tls_t, data: *mut c_char, datalen: usize) -> isize {
    let _held = Held::take(TickType_t::MAX);
    __real_esp_mbedtls_read(tls, data, datalen)
}

#[no_mangle]
unsafe extern "C" fn __wrap_esp_mbedtls_write(tls: *mut esp_tls_t, data: *const c_char, datalen: usize) -> isize {
    let Some(_held) = Held::take(WRITE_WAIT_TICKS) else {
        log::warn!(target: "link", "a TLS write waited over 4 s for a read");
        return -1;
    };
    __real_esp_mbedtls_write(tls, data, datalen)
}

#[no_mangle]
unsafe extern "C" fn __wrap_esp_mbedtls_get_bytes_avail(tls: *mut esp_tls_t) -> isize {
    let _held = Held::take(TickType_t::MAX);
    __real_esp_mbedtls_get_bytes_avail(tls)
}
