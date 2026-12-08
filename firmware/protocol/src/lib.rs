//! WebKVM's device contract and the firmware logic that doesn't need the chip.
//!
//! The message types are generated from the contract's JSON Schema at build time (`build.rs`). Everything else
//! here is plain logic with an injected clock and injected random bytes, so `cargo test` runs it on the build
//! machine: the setup crypto, the `JP1` decoder, the serial line cutter, the reconnect backoff, the setup network's
//! DNS, the reset-pattern and crash counters, the link session and the firmware receiver.
//! Design: docs/design/device-link.md.

#[allow(clippy::all, dead_code, unused_imports, missing_docs)]
pub mod messages {
    include!(concat!(env!("OUT_DIR"), "/messages.rs"));
}

pub mod backoff;
pub mod boot;
pub mod captive;
pub mod crypto;
pub mod jp1;
pub mod link;
pub mod ota;
pub mod pattern;
pub mod ring;
pub mod serial;
pub mod setup;

/// The contract version this firmware speaks (`hello.protocol`).
pub const PROTOCOL: i32 = 1;

/// The WebSocket subprotocol that names the contract's version.
pub const SUBPROTOCOL: &str = "webkvm-device.1";

/// The link's path on the link host.
pub const LINK_PATH: &str = "/device/link";

/// The service's close codes beyond the standard ones (`CloseCode` in the contract, which has no names in its
/// schema; a test checks these against it).
pub mod close_code {
    /// The credential or setup code is unknown, revoked or expired.
    pub const CREDENTIAL_REFUSED: u16 = 4001;
    /// The service doesn't speak this version of the contract.
    pub const PROTOCOL_UNSUPPORTED: u16 = 4002;
    /// The setup was cancelled, its code typed wrong too often, or its setup code used twice.
    pub const SETUP_CANCELLED: u16 = 4003;
    /// A newer socket of the same device replaced this one.
    pub const REPLACED: u16 = 4004;
    /// Every code above.
    pub const ALL: [u16; 4] = [CREDENTIAL_REFUSED, PROTOCOL_UNSUPPORTED, SETUP_CANCELLED, REPLACED];
}

/// Milliseconds since some start, wrapping: compare with `elapsed`, never with `<`.
pub type Millis = u32;

/// `now - since`, correct across the u32 wrap.
pub fn elapsed(now: Millis, since: Millis) -> u32 {
    now.wrapping_sub(since)
}
