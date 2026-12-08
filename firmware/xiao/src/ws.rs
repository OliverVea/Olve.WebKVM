//! A thin client over ESP-IDF's `esp_websocket_client`, used directly rather than through `esp-idf-svc`'s wrapper:
//! that wrapper turns the service's close codes (4001–4004) and a refused upgrade (401) into a bare error, and the
//! link needs both.
//!
//! Events go to the link's channel, tagged with the socket's generation so a late event of an old socket is
//! dropped. Binary frames (firmware) are handed to `on_binary` in the client's own task, so a slow flash write
//! holds back the socket instead of filling RAM.

use std::ffi::{c_void, CString};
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
            let e = &data.error_handle;
            let status = (e.error_type == esp_websocket_error_type_t_WEBSOCKET_ERROR_TYPE_HANDSHAKE
                && e.esp_ws_handshake_status_code > 0)
                .then_some(e.esp_ws_handshake_status_code);
            send(WsEvent::Failed {
                status,
                detail: format!(
                    "type {} tls {:#x} sock errno {} status {}",
                    e.error_type, e.esp_tls_last_esp_err, e.esp_transport_sock_errno, e.esp_ws_handshake_status_code
                ),
            });
        }
        esp_websocket_event_id_t_WEBSOCKET_EVENT_DISCONNECTED | esp_websocket_event_id_t_WEBSOCKET_EVENT_CLOSED => {
            send(WsEvent::Gone)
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
