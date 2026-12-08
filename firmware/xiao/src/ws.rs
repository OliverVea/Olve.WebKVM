//! A thin client over ESP-IDF's `esp_websocket_client`, used directly rather than through `esp-idf-svc`'s wrapper:
//! that wrapper turns the service's close codes (4001–4004) and a refused upgrade (401) into a bare error, and the
//! link needs both.
//!
//! Events go to the link's channel, tagged with the socket's generation so a late event of an old socket is
//! dropped. Binary frames (firmware) are handed to `on_binary` in the client's own task, so a slow flash write
//! holds back the socket instead of filling RAM.
//!
//! The client (1.5) posts `ERROR` before it sets the error's type, with only the upgrade's HTTP status and the
//! message filled in; `DISCONNECTED` follows with the transport's error. A failure goes to the link at
//! `DISCONNECTED`, with the status from `ERROR`.

use std::ffi::{c_void, CStr, CString};
use std::sync::mpsc::Sender;
use std::sync::Arc;

use esp_idf_svc::sys::*;

use crate::Event;

/// What happened on a socket.
#[derive(Debug)]
pub enum WsEvent {
    Connected,
    Text(String),
    /// The service closed the socket with this code.
    CloseFrame(Option<u16>),
    /// The upgrade or the connection failed; `status` is the HTTP status of a refused upgrade.
    Failed {
        status: Option<i32>,
        detail: String,
    },
    /// The socket is gone (after a close, a failure or a missed pong).
    Gone,
}

pub type BinaryHandler = Arc<dyn Fn(&[u8]) + Send + Sync>;

struct Context {
    generation: u32,
    events: Sender<Event>,
    on_binary: BinaryHandler,
    message: Vec<u8>,
    binary_message: bool,
    /// Set at `ERROR`: the upgrade's HTTP status, if one came, and the client's message.
    failure: Option<(Option<i32>, String)>,
}

pub struct WsClient {
    handle: esp_websocket_client_handle_t,
    context: *mut Context,
    _strings: [CString; 4],
}

// The handle is used from the link thread only; the client's task reaches `Context` alone.
unsafe impl Send for WsClient {}

const TIMEOUT_TICKS: TickType_t = 5_000 / (1_000 / configTICK_RATE_HZ as TickType_t);

pub struct Options<'a> {
    pub url: &'a str,
    pub subprotocol: &'a str,
    pub authorization: &'a str,
    pub user_agent: &'a str,
    pub generation: u32,
}

impl WsClient {
    pub fn connect(opts: &Options, events: Sender<Event>, on_binary: BinaryHandler) -> anyhow::Result<Self> {
        let url = CString::new(opts.url)?;
        let subprotocol = CString::new(opts.subprotocol)?;
        let headers = CString::new(format!("Authorization: {}\r\n", opts.authorization))?;
        let user_agent = CString::new(opts.user_agent)?;

        let config = esp_websocket_client_config_t {
            uri: url.as_ptr(),
            subprotocol: subprotocol.as_ptr(),
            headers: headers.as_ptr(),
            user_agent: user_agent.as_ptr(),
            disable_auto_reconnect: true,
            task_stack: 8 * 1024,
            task_prio: 5,
            // A firmware frame (4-byte offset + 4 KiB) arrives in one piece.
            buffer_size: 4 * 1024 + 256,
            crt_bundle_attach: Some(esp_crt_bundle_attach),
            ping_interval_sec: 20,
            pingpong_timeout_sec: 10,
            disable_pingpong_discon: false,
            network_timeout_ms: 10_000,
            ..Default::default()
        };

        let context = Box::into_raw(Box::new(Context {
            generation: opts.generation,
            events,
            on_binary,
            message: Vec::new(),
            binary_message: false,
            failure: None,
        }));
        let handle = unsafe { esp_websocket_client_init(&config) };
        if handle.is_null() {
            drop(unsafe { Box::from_raw(context) });
            anyhow::bail!("esp_websocket_client_init failed");
        }
        let client = Self { handle, context, _strings: [url, subprotocol, headers, user_agent] };
        esp!(unsafe {
            esp_websocket_register_events(
                handle,
                esp_websocket_event_id_t_WEBSOCKET_EVENT_ANY,
                Some(on_event),
                context as *mut c_void,
            )
        })?;
        esp!(unsafe { esp_websocket_client_start(handle) })?;
        Ok(client)
    }

    pub fn send_text(&self, text: &str) -> anyhow::Result<()> {
        let sent = unsafe {
            esp_websocket_client_send_text(self.handle, text.as_ptr() as *const _, text.len() as i32, TIMEOUT_TICKS)
        };
        if sent < 0 || sent as usize != text.len() {
            anyhow::bail!("sending {} bytes failed ({sent})", text.len());
        }
        Ok(())
    }

    /// Closes with 1000 and waits briefly for the service's answer.
    pub fn close(&self) {
        unsafe {
            if esp_websocket_client_is_connected(self.handle) {
                esp_websocket_client_close_with_code(self.handle, 1000, std::ptr::null(), 0, TIMEOUT_TICKS);
            }
        }
    }
}

impl Drop for WsClient {
    fn drop(&mut self) {
        unsafe {
            esp_websocket_client_destroy(self.handle);
            drop(Box::from_raw(self.context));
        }
    }
}

unsafe extern "C" fn on_event(arg: *mut c_void, _base: esp_event_base_t, id: i32, data: *mut c_void) {
    let ctx = &mut *(arg as *mut Context);
    let data = &*(data as *const esp_websocket_event_data_t);
    let send = |ev: WsEvent| {
        let _ = ctx.events.send(Event::Ws(ctx.generation, ev));
    };
    #[allow(non_upper_case_globals)]
    match id {
        esp_websocket_event_id_t_WEBSOCKET_EVENT_CONNECTED => send(WsEvent::Connected),
        esp_websocket_event_id_t_WEBSOCKET_EVENT_ERROR => {
            let status = data.error_handle.esp_ws_handshake_status_code;
            let message = if data.data_len > 0 && !data.data_ptr.is_null() {
                let bytes = std::slice::from_raw_parts(data.data_ptr as *const u8, data.data_len as usize);
                String::from_utf8_lossy(bytes).into_owned()
            } else {
                String::new()
            };
            ctx.failure = Some(((status > 0).then_some(status), message));
        }
        esp_websocket_event_id_t_WEBSOCKET_EVENT_DISCONNECTED | esp_websocket_event_id_t_WEBSOCKET_EVENT_CLOSED => {
            match ctx.failure.take() {
                Some((status, message)) => {
                    send(WsEvent::Failed { status, detail: describe(&data.error_handle, message) })
                }
                None => send(WsEvent::Gone),
            }
        }
        esp_websocket_event_id_t_WEBSOCKET_EVENT_DATA => {
            let bytes: &[u8] = if data.data_len > 0 && !data.data_ptr.is_null() {
                std::slice::from_raw_parts(data.data_ptr as *const u8, data.data_len as usize)
            } else {
                &[]
            };
            match data.op_code {
                // Text and binary messages, rebuilt from the chunks of a frame bigger than the buffer
                // (payload_offset > 0) and from continuation frames (op code 0).
                0 | 1 | 2 => {
                    if data.op_code != 0 && data.payload_offset == 0 {
                        ctx.binary_message = data.op_code == 2;
                        ctx.message.clear();
                    }
                    ctx.message.extend_from_slice(bytes);
                    let complete = data.fin && data.payload_offset + data.data_len >= data.payload_len;
                    if complete {
                        let whole = std::mem::take(&mut ctx.message);
                        if ctx.binary_message {
                            (ctx.on_binary)(&whole);
                        } else {
                            match String::from_utf8(whole) {
                                Ok(text) => send(WsEvent::Text(text)),
                                Err(_) => log::warn!(target: "link", "a text frame that isn't UTF-8"),
                            }
                        }
                    }
                }
                8 => send(WsEvent::CloseFrame((bytes.len() >= 2).then(|| u16::from_be_bytes([bytes[0], bytes[1]])))),
                _ => {}
            }
        }
        _ => {}
    }
}

/// Why a socket failed, from the fields the client fills in for its error's type.
fn describe(e: &esp_websocket_error_codes_t, message: String) -> String {
    #[allow(non_upper_case_globals)]
    match e.error_type {
        esp_websocket_error_type_t_WEBSOCKET_ERROR_TYPE_TCP_TRANSPORT => {
            let name = unsafe { CStr::from_ptr(esp_err_to_name(e.esp_tls_last_esp_err)) }.to_string_lossy();
            let mut out =
                if e.esp_tls_last_esp_err == ESP_OK { "the connection failed".to_string() } else { name.into_owned() };
            if e.esp_tls_stack_err != 0 {
                out += &format!(", TLS -{:#06x}", e.esp_tls_stack_err.unsigned_abs());
            }
            if e.esp_tls_cert_verify_flags != 0 {
                out += &format!(", certificate flags {:#x}", e.esp_tls_cert_verify_flags);
            }
            if e.esp_transport_sock_errno != 0 {
                out += &format!(", errno {}", e.esp_transport_sock_errno);
            }
            out
        }
        esp_websocket_error_type_t_WEBSOCKET_ERROR_TYPE_PONG_TIMEOUT => "no pong in time".into(),
        esp_websocket_error_type_t_WEBSOCKET_ERROR_TYPE_SERVER_CLOSE => "WebKVM closed the connection".into(),
        _ if !message.is_empty() => message,
        _ => "the connection failed".into(),
    }
}
