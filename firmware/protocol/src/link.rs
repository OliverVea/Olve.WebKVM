//! One socket's conversation, from the device's side: `hello` and `welcome`, the message ids and answers, the setup
//! key exchange, and what each service message asks the firmware to do.
//!
//! The session owns no I/O. [`Session::on_text`] turns a text frame into [`Action`]s; the firmware performs them
//! and builds what it sends through the session, which numbers every message. Nothing is resent after a reconnect:
//! each socket gets a new session.

use crate::boot::ResetKind;
use crate::crypto::{self, Agreed, DeviceExchange};
use crate::jp1::Jp1State;
use crate::messages::{self as m, DeviceMessage, MessageId, ServiceMessage};
use crate::serial::Line;
use crate::KvmInput;

/// The service messages this firmware knows (the contract's `ServiceMessage` union; a test checks the list).
pub const SERVICE_TYPES: [&str; 11] = [
    "welcome",
    "press",
    "replay-serial",
    "firmware",
    "reset",
    "restart",
    "firmware-confirm",
    "firmware-reject",
    "setup-commit",
    "setup-reveal",
    "credential",
];

/// What `hello` says about this boot.
#[derive(Debug, Clone)]
pub struct DeviceInfo {
    pub firmware: String,
    pub boot_id: String,
    pub reset_reason: ResetKind,
    /// 0 or 1.
    pub ota_slot: u8,
    pub pending_verify: bool,
    pub safe_mode: bool,
}

/// How a socket authenticates at the upgrade.
#[derive(Clone, PartialEq, Eq)]
pub enum Credentials {
    Device { credential: Vec<u8> },
    Setup { code: String },
}

impl std::fmt::Debug for Credentials {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::Device { .. } => f.write_str("Device(…)"),
            Self::Setup { .. } => f.write_str("Setup(…)"),
        }
    }
}

impl Credentials {
    /// The `Authorization` header's value.
    pub fn authorization(&self) -> String {
        match self {
            Self::Device { credential } => crypto::credential_header(credential),
            Self::Setup { code } => format!("Setup {code}"),
        }
    }

    pub fn is_setup(&self) -> bool {
        matches!(self, Self::Setup { .. })
    }
}

/// What the firmware does for the session, in order.
#[derive(Debug)]
pub enum Action {
    Send(DeviceMessage),
    /// Close the socket; the string is for the log.
    Close(String),
    /// The service accepted `hello`. A trial image stays on trial: only `firmware-confirm` keeps it.
    Welcomed {
        setup: bool,
    },
    /// The socket now speaks for a set-up device: send `state`, then serial, log and health as they come.
    Adopted,
    /// Press an input. Answer with [`Session::pressed`] once released, or [`Session::ack`] false when busy.
    Press {
        reply_to: u32,
        input: u8,
    },
    /// Send the replay batches through [`Session::serial`] (the `ack` is already queued).
    ReplaySerial,
    /// Check the offer ([`crate::ota::check_offer`]) and answer with [`Session::ack`].
    Firmware {
        reply_to: u32,
        version: String,
        size: u32,
        sha256: String,
    },
    /// After the queued `ack` is out: wipe the provisioning and restart into setup.
    ResetToSetup,
    /// After the queued `ack` is out: restart.
    Restart,
    /// Keep the image on trial if it is on trial: answer with [`Session::trial_answer`] either way, then send
    /// [`Session::firmware_status`].
    FirmwareConfirm {
        reply_to: u32,
    },
    /// Drop the image on trial if it is on trial: answer with [`Session::trial_answer`], then, once the `ack` is
    /// out, mark it invalid and restart into the old image.
    FirmwareReject {
        reply_to: u32,
    },
    /// Setup: show the confirmation code on the setup page.
    ShowCode(String),
    /// Setup: store the credential with its device id, then call [`Session::credential_stored`].
    StoreCredential {
        reply_to: u32,
        device_id: String,
        credential: [u8; crypto::CREDENTIAL_LEN],
    },
    /// A message that was unknown, malformed or unexpected, logged and ignored.
    Ignored(String),
}

enum Phase {
    AwaitWelcome,
    AwaitCommit,
    AwaitReveal { commitment: Vec<u8>, key_id: u32, exchange: Box<DeviceExchange> },
    AwaitCredential { agreed: Agreed },
    Storing,
    Ready,
}

pub struct Session {
    next_id: u32,
    hello_id: u32,
    setup_socket: bool,
    safe_mode: bool,
    phase: Phase,
}

impl Session {
    /// A session for a new socket, and the `hello` to send first.
    pub fn new(info: &DeviceInfo, uptime_seconds: u32, setup_socket: bool) -> (Self, DeviceMessage) {
        let mut s =
            Self { next_id: 0, hello_id: 0, setup_socket, safe_mode: info.safe_mode, phase: Phase::AwaitWelcome };
        s.hello_id = s.take_id();
        let hello = DeviceMessage::Hello {
            id: MessageId(s.hello_id),
            protocol: crate::PROTOCOL,
            firmware: info.firmware.clone(),
            chip: m::DeviceMessageChip::Esp32c3,
            boot_id: m::BootId::try_from(info.boot_id.clone()).expect("a boot id is 4 lower-case hex digits"),
            reset_reason: info.reset_reason.to_message(),
            uptime_seconds,
            ota: m::OtaSlot {
                slot: if info.ota_slot == 0 { m::OtaSlotSlot::Ota0 } else { m::OtaSlotSlot::Ota1 },
                pending_verify: info.pending_verify,
            },
            safe_mode: info.safe_mode,
        };
        (s, hello)
    }

    fn take_id(&mut self) -> u32 {
        self.next_id = self.next_id.wrapping_add(1);
        self.next_id
    }

    /// The socket speaks for a set-up device (welcomed on a credential socket, or set up on this one).
    pub fn is_adopted(&self) -> bool {
        matches!(self.phase, Phase::Ready)
    }

    /// Setup: the code is shown and the device waits for the owner.
    pub fn is_confirming(&self) -> bool {
        matches!(self.phase, Phase::AwaitCredential { .. })
    }

    /// One text frame from the service. `random` fills a buffer with random bytes (the key exchange's secret,
    /// then its nonce).
    pub fn on_text(&mut self, text: &str, random: &mut dyn FnMut(&mut [u8])) -> Vec<Action> {
        let value: serde_json::Value = match serde_json::from_str(text) {
            Ok(v) => v,
            Err(e) => return vec![Action::Ignored(format!("not JSON: {e}"))],
        };
        let kind = value.get("type").and_then(|t| t.as_str()).unwrap_or("").to_string();
        if !SERVICE_TYPES.contains(&kind.as_str()) {
            return vec![Action::Ignored(format!("unknown type {kind:?}"))];
        }
        if kind == "press" {
            if let Some(refusal) = self.refuse_unknown_input(&value) {
                return refusal;
            }
        }
        match serde_json::from_value::<ServiceMessage>(value) {
            Ok(msg) => self.on_message(msg, random),
            Err(e) => vec![Action::Ignored(format!("malformed {kind}: {e}"))],
        }
    }

    fn on_message(&mut self, msg: ServiceMessage, random: &mut dyn FnMut(&mut [u8])) -> Vec<Action> {
        use ServiceMessage as S;
        if matches!(self.phase, Phase::AwaitWelcome) && !matches!(msg, S::Welcome { .. }) {
            return vec![Action::Ignored("a message before welcome".into())];
        }
        match msg {
            S::Welcome { reply_to, protocol, setup, .. } => self.on_welcome(reply_to.0, protocol, setup),
            S::Press { id, input } => self.on_press(id.0, input),
            S::ReplaySerial { id } => {
                if let Some(refusal) = self.refuse_switch_work(id.0) {
                    return refusal;
                }
                vec![self.ack(id.0, true, None), Action::ReplaySerial]
            }
            S::Firmware { id, version, size_bytes, sha256 } => {
                if !self.is_adopted() {
                    return vec![Action::Send(self.ack_msg(id.0, false, Some("not set up yet")))];
                }
                vec![Action::Firmware { reply_to: id.0, version, size: size_bytes, sha256: sha256.to_string() }]
            }
            S::FirmwareConfirm { id } | S::FirmwareReject { id } if !self.is_adopted() => {
                vec![self.ack(id.0, false, Some("not set up yet"))]
            }
            S::FirmwareConfirm { id } => vec![Action::FirmwareConfirm { reply_to: id.0 }],
            S::FirmwareReject { id } => vec![Action::FirmwareReject { reply_to: id.0 }],
            S::Reset { id } => vec![self.ack(id.0, true, None), Action::ResetToSetup],
            S::Restart { id } => vec![self.ack(id.0, true, None), Action::Restart],
            S::SetupCommit { id, commitment } => self.on_setup_commit(id.0, &commitment, random),
            S::SetupReveal { reply_to, public_key, nonce, .. } => self.on_setup_reveal(reply_to.0, &public_key, &nonce),
            S::Credential { id, device_id, sealed } => self.on_credential(id.0, device_id, &sealed),
        }
    }

    fn on_welcome(&mut self, reply_to: u32, protocol: i32, setup: bool) -> Vec<Action> {
        if !matches!(self.phase, Phase::AwaitWelcome) {
            return vec![Action::Ignored("a second welcome".into())];
        }
        if reply_to != self.hello_id {
            return vec![Action::Close(format!("welcome answers {reply_to}, not hello {}", self.hello_id))];
        }
        if protocol != crate::PROTOCOL {
            return vec![Action::Close(format!(
                "the service speaks protocol {protocol}, this firmware {}",
                crate::PROTOCOL
            ))];
        }
        if setup != self.setup_socket {
            return vec![Action::Close(format!("welcome says setup: {setup} on a {} socket", self.socket_kind()))];
        }
        if setup {
            self.phase = Phase::AwaitCommit;
            vec![Action::Welcomed { setup: true }]
        } else {
            self.phase = Phase::Ready;
            vec![Action::Welcomed { setup: false }, Action::Adopted]
        }
    }

    fn socket_kind(&self) -> &'static str {
        if self.setup_socket {
            "setup"
        } else {
            "device"
        }
    }

    /// `None` when presses, state and the serial log may run.
    fn refuse_switch_work(&mut self, reply_to: u32) -> Option<Vec<Action>> {
        if !self.is_adopted() {
            return Some(vec![self.ack(reply_to, false, Some("not set up yet"))]);
        }
        if self.safe_mode {
            return Some(vec![self.ack(reply_to, false, Some("safe mode"))]);
        }
        None
    }

    fn on_press(&mut self, id: u32, input: KvmInput) -> Vec<Action> {
        if let Some(refusal) = self.refuse_switch_work(id) {
            return refusal;
        }
        vec![Action::Press { reply_to: id, input: input.get() }]
    }

    /// A `press` for an integer input outside 1–4 is answered `ack` false, so the service isn't left waiting.
    /// Decoding refuses the whole message, so this reads the JSON first; any other bad input stays malformed.
    fn refuse_unknown_input(&mut self, value: &serde_json::Value) -> Option<Vec<Action>> {
        let input = value.get("input").filter(|i| i.is_i64() || i.is_u64())?;
        if input.as_i64().and_then(KvmInput::new).is_some() || matches!(self.phase, Phase::AwaitWelcome) {
            return None;
        }
        let id = value.get("id")?.as_u64().and_then(|id| u32::try_from(id).ok())?;
        Some(
            self.refuse_switch_work(id)
                .unwrap_or_else(|| vec![self.ack(id, false, Some(&format!("no input {input}")))]),
        )
    }

    fn on_setup_commit(&mut self, id: u32, commitment: &str, random: &mut dyn FnMut(&mut [u8])) -> Vec<Action> {
        if !matches!(self.phase, Phase::AwaitCommit) {
            return vec![Action::Ignored("setup-commit out of turn".into())];
        }
        let commitment = match crypto::from_b64url(commitment, "commitment") {
            Ok(c) if c.len() == 32 => c,
            _ => return vec![Action::Close("setup-commit's commitment is not 32 bytes of base64url".into())],
        };
        let exchange = loop {
            let mut secret = [0u8; 32];
            let mut nonce = [0u8; crypto::NONCE_LEN];
            random(&mut secret);
            random(&mut nonce);
            match DeviceExchange::new(secret, nonce) {
                Ok(x) => break x,
                Err(crypto::CryptoError::BadSecret) => continue,
                Err(e) => return vec![Action::Close(format!("key exchange: {e}"))],
            }
        };
        let key_id = self.take_id();
        let msg = DeviceMessage::SetupKey {
            id: MessageId(key_id),
            reply_to: MessageId(id),
            public_key: m::Base64Url::try_from(crypto::b64url(exchange.public_key())).expect("base64url"),
            nonce: m::Base64Url::try_from(crypto::b64url(exchange.nonce())).expect("base64url"),
        };
        self.phase = Phase::AwaitReveal { commitment, key_id, exchange: Box::new(exchange) };
        vec![Action::Send(msg)]
    }

    fn on_setup_reveal(&mut self, reply_to: u32, public_key: &str, nonce: &str) -> Vec<Action> {
        let Phase::AwaitReveal { commitment, key_id, exchange } = &self.phase else {
            return vec![Action::Ignored("setup-reveal out of turn".into())];
        };
        if reply_to != *key_id {
            return vec![Action::Close(format!("setup-reveal answers {reply_to}, not setup-key {key_id}"))];
        }
        let (Ok(ps), Ok(ns)) = (crypto::from_b64url(public_key, "publicKey"), crypto::from_b64url(nonce, "nonce"))
        else {
            return vec![Action::Close("setup-reveal is not base64url".into())];
        };
        match exchange.finish(commitment, &ps, &ns) {
            Ok(agreed) => {
                let code = agreed.code.clone();
                self.phase = Phase::AwaitCredential { agreed };
                vec![Action::ShowCode(code)]
            }
            Err(e) => vec![Action::Close(format!("setup: {e}"))],
        }
    }

    fn on_credential(&mut self, id: u32, device_id: String, sealed: &str) -> Vec<Action> {
        let Phase::AwaitCredential { agreed } = &self.phase else {
            return vec![Action::Ignored("credential out of turn".into())];
        };
        let opened = crypto::from_b64url(sealed, "sealed").and_then(|s| agreed.open_credential(&device_id, &s));
        match opened {
            Ok(credential) => {
                self.phase = Phase::Storing;
                vec![Action::StoreCredential { reply_to: id, device_id, credential }]
            }
            Err(e) => vec![self.ack(id, false, Some(&e.to_string()))],
        }
    }

    /// The firmware stored the credential (or failed to): answer it, and adopt the socket.
    pub fn credential_stored(&mut self, reply_to: u32, stored: Result<(), String>) -> Vec<Action> {
        match stored {
            Ok(()) => {
                self.phase = Phase::Ready;
                vec![self.ack(reply_to, true, None), Action::Adopted]
            }
            Err(e) => vec![self.ack(reply_to, false, Some(&format!("storing the credential: {e}")))],
        }
    }

    fn ack(&mut self, reply_to: u32, ok: bool, reason: Option<&str>) -> Action {
        Action::Send(self.ack_msg(reply_to, ok, reason))
    }

    pub fn ack_msg(&mut self, reply_to: u32, ok: bool, reason: Option<&str>) -> DeviceMessage {
        DeviceMessage::Ack {
            id: MessageId(self.take_id()),
            reply_to: MessageId(reply_to),
            ok,
            reason: reason.map(str::to_string),
        }
    }

    pub fn pressed(&mut self, reply_to: u32, input: u8) -> DeviceMessage {
        DeviceMessage::Pressed { id: MessageId(self.take_id()), reply_to: MessageId(reply_to), input: kvm_input(input) }
    }

    pub fn state(&mut self, state: Jp1State) -> DeviceMessage {
        let (power, input) = state.to_message();
        DeviceMessage::State { id: MessageId(self.take_id()), power, input: input.map(kvm_input) }
    }

    pub fn serial(&mut self, boot_id: &str, lines: Vec<Line>, replay: bool) -> DeviceMessage {
        DeviceMessage::Serial {
            id: MessageId(self.take_id()),
            boot_id: m::BootId::try_from(boot_id.to_string()).expect("a boot id is 4 lower-case hex digits"),
            lines: lines
                .into_iter()
                .map(|l| m::SerialLine {
                    seq: l.seq,
                    text: m::SerialLineText::try_from(l.text).expect("at most 203 characters"),
                })
                .collect(),
            replay,
        }
    }

    pub fn log(&mut self, lines: Vec<m::LogLine>) -> DeviceMessage {
        DeviceMessage::Log { id: MessageId(self.take_id()), lines }
    }

    pub fn health(
        &mut self,
        rssi: i32,
        free_heap_bytes: u32,
        min_free_heap_bytes: u32,
        chip_temperature_celsius: f64,
        uptime_seconds: u32,
    ) -> DeviceMessage {
        DeviceMessage::Health {
            id: MessageId(self.take_id()),
            rssi,
            free_heap_bytes,
            min_free_heap_bytes: Some(min_free_heap_bytes),
            chip_temperature_celsius,
            uptime_seconds,
        }
    }

    /// What the device runs: the hashes ([`crate::image`]), and the seconds left of its trial while on trial.
    pub fn firmware_status(
        &mut self,
        app_sha256: Option<[u8; 32]>,
        bootloader_sha256: Option<[u8; 32]>,
        trial_seconds_left: Option<u32>,
    ) -> DeviceMessage {
        let hex =
            |h: Option<[u8; 32]>| h.map(|h| m::Sha256Hex::try_from(crate::image::hex(&h)).expect("64 hex digits"));
        DeviceMessage::FirmwareStatus {
            id: MessageId(self.take_id()),
            app_sha256: hex(app_sha256),
            bootloader_sha256: hex(bootloader_sha256),
            pending_verify: trial_seconds_left.is_some(),
            trial_seconds_left,
        }
    }

    /// The `ack` to `firmware-confirm` or `firmware-reject`: ok while the image is on trial, else refused.
    pub fn trial_answer(&mut self, reply_to: u32, on_trial: bool) -> DeviceMessage {
        if on_trial {
            self.ack_msg(reply_to, true, None)
        } else {
            self.ack_msg(reply_to, false, Some("the image is not on trial"))
        }
    }

    pub fn firmware_progress(
        &mut self,
        reply_to: u32,
        phase: m::FirmwarePhase,
        received_bytes: u32,
        reason: Option<String>,
    ) -> DeviceMessage {
        DeviceMessage::FirmwareProgress {
            id: MessageId(self.take_id()),
            reply_to: MessageId(reply_to),
            phase,
            received_bytes,
            reason,
        }
    }
}

fn kvm_input(n: u8) -> KvmInput {
    KvmInput::new(n.into()).expect("the firmware sends only inputs 1–4")
}

/// A `DeviceMessage` as its text frame.
pub fn to_text(msg: &DeviceMessage) -> String {
    serde_json::to_string(msg).expect("device messages always serialise")
}

#[cfg(test)]
mod tests {
    use super::*;

    fn info(safe_mode: bool) -> DeviceInfo {
        DeviceInfo {
            firmware: "0.1.0".into(),
            boot_id: "3fa9".into(),
            reset_reason: ResetKind::PowerOn,
            ota_slot: 1,
            pending_verify: false,
            safe_mode,
        }
    }

    fn no_random(_: &mut [u8]) {
        panic!("no randomness expected");
    }

    fn welcomed(safe_mode: bool) -> Session {
        let (mut s, _) = Session::new(&info(safe_mode), 4, false);
        let a = s.on_text(r#"{"type":"welcome","id":1,"replyTo":1,"protocol":1,"setup":false}"#, &mut no_random);
        assert!(matches!(a[..], [Action::Welcomed { setup: false }, Action::Adopted]), "{a:?}");
        s
    }

    fn sent(actions: &[Action]) -> Vec<serde_json::Value> {
        actions
            .iter()
            .filter_map(|a| match a {
                Action::Send(m) => Some(serde_json::to_value(m).unwrap()),
                _ => None,
            })
            .collect()
    }

    #[test]
    fn hello_is_message_one_and_matches_the_example_shape() {
        let (_, hello) = Session::new(&info(false), 4, false);
        let v = serde_json::to_value(&hello).unwrap();
        assert_eq!(v["type"], "hello");
        assert_eq!(v["id"], 1);
        assert_eq!(v["ota"]["slot"], "ota_1");
        assert_eq!(v["resetReason"], "powerOn");
    }

    #[test]
    fn a_press_asks_the_firmware_and_pressed_answers_it() {
        let mut s = welcomed(false);
        let a = s.on_text(r#"{"type":"press","id":7,"input":3}"#, &mut no_random);
        assert!(matches!(a[..], [Action::Press { reply_to: 7, input: 3 }]));
        let v = serde_json::to_value(s.pressed(7, 3)).unwrap();
        assert_eq!(v, serde_json::json!({"type":"pressed","id":2,"replyTo":7,"input":3}));
    }

    #[test]
    fn presses_are_refused_in_safe_mode_before_setup_and_beyond_input_4() {
        let mut s = welcomed(true);
        let v = sent(&s.on_text(r#"{"type":"press","id":7,"input":3}"#, &mut no_random));
        assert_eq!(v[0], serde_json::json!({"type":"ack","id":2,"replyTo":7,"ok":false,"reason":"safe mode"}));

        let mut s = welcomed(false);
        let v = sent(&s.on_text(r#"{"type":"press","id":8,"input":5}"#, &mut no_random));
        assert_eq!(v[0]["ok"], false);
        assert_eq!(v[0]["reason"], "no input 5");

        let (mut s, _) = Session::new(&info(false), 4, true);
        s.on_text(r#"{"type":"welcome","id":1,"replyTo":1,"protocol":1,"setup":true}"#, &mut no_random);
        let v = sent(&s.on_text(r#"{"type":"press","id":2,"input":1}"#, &mut no_random));
        assert_eq!(v[0]["reason"], "not set up yet");
    }

    #[test]
    fn a_press_outside_inputs_1_to_4_is_answered_not_ignored() {
        for input in ["0", "-1", "5", "256", "4294967296"] {
            let mut s = welcomed(false);
            let v = sent(&s.on_text(&format!(r#"{{"type":"press","id":8,"input":{input}}}"#), &mut no_random));
            let reason = format!("no input {input}");
            assert_eq!(v, [serde_json::json!({"type":"ack","id":2,"replyTo":8,"ok":false,"reason":reason})]);
        }

        let mut s = welcomed(true);
        let v = sent(&s.on_text(r#"{"type":"press","id":7,"input":0}"#, &mut no_random));
        assert_eq!(v[0]["reason"], "safe mode");

        let (mut s, _) = Session::new(&info(false), 4, false);
        assert!(matches!(s.on_text(r#"{"type":"press","id":1,"input":0}"#, &mut no_random)[..], [Action::Ignored(_)]));

        let mut s = welcomed(false);
        for input in ["2.5", r#""3""#, "null"] {
            let a = s.on_text(&format!(r#"{{"type":"press","id":9,"input":{input}}}"#), &mut no_random);
            assert!(matches!(a[..], [Action::Ignored(_)]), "input {input}: {a:?}");
        }
    }

    #[test]
    fn nothing_but_welcome_counts_before_welcome() {
        let (mut s, _) = Session::new(&info(false), 4, false);
        let a = s.on_text(r#"{"type":"press","id":1,"input":1}"#, &mut no_random);
        assert!(matches!(a[..], [Action::Ignored(_)]));
    }

    #[test]
    fn a_welcome_for_another_protocol_or_socket_closes() {
        let (mut s, _) = Session::new(&info(false), 4, false);
        assert!(matches!(
            s.on_text(r#"{"type":"welcome","id":1,"replyTo":1,"protocol":2,"setup":false}"#, &mut no_random)[..],
            [Action::Close(_)]
        ));
        let (mut s, _) = Session::new(&info(false), 4, false);
        assert!(matches!(
            s.on_text(r#"{"type":"welcome","id":1,"replyTo":1,"protocol":1,"setup":true}"#, &mut no_random)[..],
            [Action::Close(_)]
        ));
    }

    #[test]
    fn unknown_and_malformed_messages_are_ignored() {
        let mut s = welcomed(false);
        assert!(matches!(s.on_text(r#"{"type":"dance","id":3}"#, &mut no_random)[..], [Action::Ignored(_)]));
        assert!(matches!(s.on_text(r#"{"type":"press","id":3}"#, &mut no_random)[..], [Action::Ignored(_)]));
        assert!(matches!(s.on_text("not json", &mut no_random)[..], [Action::Ignored(_)]));
        assert!(matches!(
            s.on_text(r#"{"type":"press","id":4,"input":2,"later":true}"#, &mut no_random)[..],
            [Action::Press { .. }]
        ));
    }

    #[test]
    fn reset_restart_and_replay_are_acknowledged_first() {
        let mut s = welcomed(false);
        let a = s.on_text(r#"{"type":"reset","id":10}"#, &mut no_random);
        assert_eq!(sent(&a)[0], serde_json::json!({"type":"ack","id":2,"replyTo":10,"ok":true}));
        assert!(matches!(a[1], Action::ResetToSetup));
        let a = s.on_text(r#"{"type":"restart","id":11}"#, &mut no_random);
        assert!(matches!(a[1], Action::Restart));
        let a = s.on_text(r#"{"type":"replay-serial","id":12}"#, &mut no_random);
        assert!(matches!(a[1], Action::ReplaySerial));
    }

    #[test]
    fn confirm_and_reject_go_to_the_device_once_set_up() {
        let mut s = welcomed(false);
        let a = s.on_text(r#"{"type":"firmware-confirm","id":12}"#, &mut no_random);
        assert!(matches!(a[..], [Action::FirmwareConfirm { reply_to: 12 }]), "{a:?}");
        let a = s.on_text(r#"{"type":"firmware-reject","id":13}"#, &mut no_random);
        assert!(matches!(a[..], [Action::FirmwareReject { reply_to: 13 }]), "{a:?}");
        assert_eq!(
            serde_json::to_value(s.trial_answer(12, true)).unwrap(),
            serde_json::json!({"type":"ack","id":2,"replyTo":12,"ok":true})
        );
        assert_eq!(
            serde_json::to_value(s.trial_answer(13, false)).unwrap(),
            serde_json::json!({"type":"ack","id":3,"replyTo":13,"ok":false,"reason":"the image is not on trial"})
        );

        let (mut fresh, _) = Session::new(&info(false), 4, true);
        let a = fresh.on_text(r#"{"type":"welcome","id":1,"replyTo":1,"protocol":1,"setup":true}"#, &mut no_random);
        assert!(matches!(a[..], [Action::Welcomed { setup: true }]), "{a:?}");
        let a = fresh.on_text(r#"{"type":"firmware-confirm","id":5}"#, &mut no_random);
        assert_eq!(sent(&a)[0]["reason"], "not set up yet");
    }

    #[test]
    fn firmware_status_carries_the_hashes_and_the_trial() {
        let mut s = welcomed(false);
        let v = serde_json::to_value(s.firmware_status(Some([0xab; 32]), None, Some(540))).unwrap();
        assert_eq!(v["type"], "firmware-status");
        assert_eq!(v["appSha256"], "ab".repeat(32));
        assert_eq!(v["bootloaderSha256"], serde_json::Value::Null);
        assert_eq!(v["pendingVerify"], true);
        assert_eq!(v["trialSecondsLeft"], 540);
        let v = serde_json::to_value(s.firmware_status(None, None, None)).unwrap();
        assert_eq!(v["pendingVerify"], false);
        assert_eq!(v["trialSecondsLeft"], serde_json::Value::Null);
    }

    #[test]
    fn state_and_serial_messages() {
        let mut s = welcomed(false);
        assert_eq!(
            serde_json::to_value(s.state(Jp1State::Off)).unwrap(),
            serde_json::json!({"type":"state","id":2,"power":"off","input":null})
        );
        assert_eq!(
            serde_json::to_value(s.state(Jp1State::On(2))).unwrap(),
            serde_json::json!({"type":"state","id":3,"power":"on","input":2})
        );
        let v =
            serde_json::to_value(s.serial("3fa9", vec![Line { seq: 41, text: "Routing Change Port1".into() }], false))
                .unwrap();
        assert_eq!(v["lines"][0]["seq"], 41);
        assert_eq!(v["bootId"], "3fa9");
    }

    #[test]
    fn firmware_offers_go_to_the_firmware() {
        let mut s = welcomed(false);
        let a = s.on_text(
            r#"{"type":"firmware","id":9,"version":"0.2.0","sizeBytes":1245184,"sha256":"b13ab5147bb85a39e6b7df82e0c82bf839813661d39a18f6c86a799df743cc37"}"#,
            &mut no_random,
        );
        assert!(matches!(&a[..], [Action::Firmware { reply_to: 9, size: 1_245_184, .. }]));
    }
}
