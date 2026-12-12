//! The contract's golden examples (src/spec/device/examples/): every message round-trips through the generated
//! unions, every variant has an example, and the setup vector reproduces here as it does in the service.

use std::collections::BTreeSet;
use std::fs;
use std::path::{Path, PathBuf};

use serde_json::Value;
use webkvm_protocol::crypto::{self, DeviceExchange};
use webkvm_protocol::link::{Action, Credentials, DeviceInfo, Session, SERVICE_TYPES};
use webkvm_protocol::messages::{DeviceMessage, ServiceMessage};

fn repo() -> PathBuf {
    Path::new(env!("CARGO_MANIFEST_DIR")).join("../..")
}

fn examples() -> PathBuf {
    repo().join("src/spec/device/examples")
}

fn read(path: &Path) -> Value {
    serde_json::from_str(&fs::read_to_string(path).unwrap_or_else(|e| panic!("{}: {e}", path.display()))).unwrap()
}

fn examples_in(dir: &str) -> Vec<(String, Value)> {
    let mut out: Vec<(String, Value)> = fs::read_dir(examples().join(dir))
        .unwrap()
        .map(|e| e.unwrap().path())
        .filter(|p| p.extension().is_some_and(|x| x == "json"))
        .map(|p| (p.file_stem().unwrap().to_string_lossy().into_owned(), read(&p)))
        .collect();
    out.sort_by(|a, b| a.0.cmp(&b.0));
    out
}

fn hex(s: &str) -> Vec<u8> {
    (0..s.len()).step_by(2).map(|i| u8::from_str_radix(&s[i..i + 2], 16).unwrap()).collect()
}

fn device_variant(m: &DeviceMessage) -> &'static str {
    match m {
        DeviceMessage::Hello { .. } => "hello",
        DeviceMessage::State { .. } => "state",
        DeviceMessage::Pressed { .. } => "pressed",
        DeviceMessage::Ack { .. } => "ack",
        DeviceMessage::Serial { .. } => "serial",
        DeviceMessage::Log { .. } => "log",
        DeviceMessage::Health { .. } => "health",
        DeviceMessage::FirmwareProgress { .. } => "firmware-progress",
        DeviceMessage::FirmwareStatus { .. } => "firmware-status",
        DeviceMessage::SetupKey { .. } => "setup-key",
    }
}
const DEVICE_VARIANTS: usize = 10;

fn service_variant(m: &ServiceMessage) -> &'static str {
    match m {
        ServiceMessage::Welcome { .. } => "welcome",
        ServiceMessage::Press { .. } => "press",
        ServiceMessage::ReplaySerial { .. } => "replay-serial",
        ServiceMessage::Firmware { .. } => "firmware",
        ServiceMessage::Reset { .. } => "reset",
        ServiceMessage::Restart { .. } => "restart",
        ServiceMessage::FirmwareConfirm { .. } => "firmware-confirm",
        ServiceMessage::FirmwareReject { .. } => "firmware-reject",
        ServiceMessage::SetupCommit { .. } => "setup-commit",
        ServiceMessage::SetupReveal { .. } => "setup-reveal",
        ServiceMessage::Credential { .. } => "credential",
    }
}
const SERVICE_VARIANTS: usize = 11;

#[test]
fn every_device_example_round_trips_and_every_variant_has_one() {
    let mut seen = BTreeSet::new();
    for (name, json) in examples_in("device") {
        let msg: DeviceMessage = serde_json::from_value(json.clone()).unwrap_or_else(|e| panic!("{name}: {e}"));
        assert_eq!(device_variant(&msg), name, "the file is named after its type");
        assert_eq!(serde_json::to_value(&msg).unwrap(), json, "{name} round-trips");
        seen.insert(device_variant(&msg));
    }
    assert_eq!(seen.len(), DEVICE_VARIANTS, "an example per DeviceMessage variant: {seen:?}");
}

#[test]
fn every_service_example_round_trips_and_every_variant_has_one() {
    let mut seen = BTreeSet::new();
    for (name, json) in examples_in("service") {
        let msg: ServiceMessage = serde_json::from_value(json.clone()).unwrap_or_else(|e| panic!("{name}: {e}"));
        assert_eq!(service_variant(&msg), name, "the file is named after its type");
        assert_eq!(serde_json::to_value(&msg).unwrap(), json, "{name} round-trips");
        seen.insert(service_variant(&msg));
    }
    assert_eq!(seen.len(), SERVICE_VARIANTS, "an example per ServiceMessage variant: {seen:?}");
    let known: BTreeSet<&str> = SERVICE_TYPES.into_iter().collect();
    assert_eq!(seen, known, "the session's list of service types");
}

#[test]
fn the_hand_written_close_codes_match_the_schema() {
    let bundle = read(&repo().join("artifacts/device/device-link.json"));
    let codes: Vec<u64> =
        bundle["$defs"]["CloseCode"]["enum"].as_array().unwrap().iter().map(|v| v.as_u64().unwrap()).collect();
    let ours: Vec<u64> = webkvm_protocol::close_code::ALL.iter().map(|&c| c as u64).collect();
    assert_eq!(codes, ours);
}

#[test]
fn the_hand_written_kvm_input_matches_the_schema() {
    let bundle = read(&repo().join("artifacts/device/device-link.json"));
    let def = &bundle["$defs"]["KvmInput"];
    assert_eq!(def["type"], "integer");
    assert_eq!(def["minimum"].as_u64(), Some(webkvm_protocol::KvmInput::MIN.into()));
    assert_eq!(def["maximum"].as_u64(), Some(webkvm_protocol::KvmInput::MAX.into()));
}

#[test]
fn the_setup_vector_reproduces() {
    let v = read(&examples().join("setup-vector.json"));
    let s = |k: &str| v[k].as_str().unwrap().to_string();
    let val = |k: &str| v[k]["value"].as_str().unwrap().to_string();

    let pd = hex(&s("devicePublicKey"));
    let ps = hex(&s("servicePublicKey"));
    let nd = hex(&s("deviceNonce"));
    let ns = hex(&s("serviceNonce"));

    let device =
        DeviceExchange::new(hex(&s("devicePrivateKey")).try_into().unwrap(), nd.clone().try_into().unwrap()).unwrap();
    assert_eq!(device.public_key().to_vec(), pd, "the device's public key");
    let service =
        DeviceExchange::new(hex(&s("servicePrivateKey")).try_into().unwrap(), ns.clone().try_into().unwrap()).unwrap();
    assert_eq!(service.public_key().to_vec(), ps, "the service's public key");

    assert_eq!(crypto::commitment(&ps, &ns).to_vec(), hex(&val("commitment")));
    assert_eq!(device.shared_secret(&ps).unwrap().to_vec(), hex(&val("sharedSecret")));
    assert_eq!(service.shared_secret(&pd).unwrap().to_vec(), hex(&val("sharedSecret")));
    assert_eq!(crypto::confirmation_code(&pd, &ps, &nd, &ns), val("confirmationCode"));

    let agreed = device.finish(&hex(&val("commitment")), &ps, &ns).unwrap();
    assert_eq!(agreed.code, val("confirmationCode"));
    assert_eq!(agreed.sealing_key().to_vec(), hex(&val("sealingKey")));

    let credential = hex(&s("credential"));
    let sealed = crypto::seal_credential(
        agreed.sealing_key(),
        &s("deviceId"),
        &hex(&s("gcmNonce")).try_into().unwrap(),
        &credential,
    );
    assert_eq!(sealed, hex(&val("sealed")));
    assert_eq!(agreed.open_credential(&s("deviceId"), &sealed).unwrap().to_vec(), credential);
    assert_eq!(crypto::credential_header(&credential), s("credentialHeader"));

    assert_eq!(agreed.open_credential("another-device", &sealed), Err(crypto::CryptoError::SealBroken));
    let mut tampered = sealed.clone();
    tampered[20] ^= 1;
    assert_eq!(agreed.open_credential(&s("deviceId"), &tampered), Err(crypto::CryptoError::SealBroken));
    assert_eq!(device.finish(&hex(&val("commitment")), &pd, &ns).unwrap_err(), crypto::CryptoError::CommitmentMismatch);
}

/// The examples are one setup conversation: welcome, setup-commit, setup-key, setup-reveal, credential, ack. Driven
/// through the session with the vector's device key and nonce as its "random" bytes, the device's side comes out
/// exactly as the device examples.
#[test]
fn the_setup_examples_are_one_conversation_the_session_reproduces() {
    let v = read(&examples().join("setup-vector.json"));
    let mut randomness =
        vec![hex(v["devicePrivateKey"].as_str().unwrap()), hex(v["deviceNonce"].as_str().unwrap())].into_iter();
    let mut random = |buf: &mut [u8]| buf.copy_from_slice(&randomness.next().expect("two draws"));

    let info = DeviceInfo {
        firmware: "0.1.0".into(),
        boot_id: "3fa9".into(),
        reset_reason: webkvm_protocol::boot::ResetKind::PowerOn,
        ota_slot: 1,
        pending_verify: false,
        safe_mode: false,
    };
    let (mut s, _hello) = Session::new(&info, 4, true);
    let text = |name: &str| fs::read_to_string(examples().join("service").join(format!("{name}.json"))).unwrap();

    let a = s.on_text(&text("welcome"), &mut random);
    assert!(matches!(a[..], [Action::Welcomed { setup: true }]), "{a:?}");

    let a = s.on_text(&text("setup-commit"), &mut random);
    let [Action::Send(key)] = &a[..] else { panic!("{a:?}") };
    assert_eq!(serde_json::to_value(key).unwrap(), read(&examples().join("device/setup-key.json")));

    let a = s.on_text(&text("setup-reveal"), &mut random);
    let [Action::ShowCode(code)] = &a[..] else { panic!("{a:?}") };
    assert_eq!(code, v["confirmationCode"]["value"].as_str().unwrap());
    assert!(s.is_confirming());

    let a = s.on_text(&text("credential"), &mut random);
    let [Action::StoreCredential { reply_to, device_id, credential }] = &a[..] else { panic!("{a:?}") };
    assert_eq!(device_id, v["deviceId"].as_str().unwrap());
    assert_eq!(credential.to_vec(), hex(v["credential"].as_str().unwrap()));
    let header = Credentials::Device { credential: credential.to_vec() }.authorization();
    assert_eq!(header, v["credentialHeader"].as_str().unwrap());

    let a = s.credential_stored(*reply_to, Ok(()));
    let [Action::Send(ack), Action::Adopted] = &a[..] else { panic!("{a:?}") };
    assert_eq!(serde_json::to_value(ack).unwrap(), read(&examples().join("device/ack.json")));
    assert!(s.is_adopted());
}

#[test]
fn a_reveal_that_breaks_the_commitment_closes_the_socket() {
    let v = read(&examples().join("setup-vector.json"));
    let mut randomness =
        vec![hex(v["devicePrivateKey"].as_str().unwrap()), hex(v["deviceNonce"].as_str().unwrap())].into_iter();
    let mut random = |buf: &mut [u8]| buf.copy_from_slice(&randomness.next().unwrap());
    let info = DeviceInfo {
        firmware: "0.1.0".into(),
        boot_id: "3fa9".into(),
        reset_reason: webkvm_protocol::boot::ResetKind::PowerOn,
        ota_slot: 0,
        pending_verify: false,
        safe_mode: false,
    };
    let (mut s, _) = Session::new(&info, 4, true);
    let text = |name: &str| fs::read_to_string(examples().join("service").join(format!("{name}.json"))).unwrap();
    s.on_text(&text("welcome"), &mut random);
    s.on_text(&text("setup-commit"), &mut random);
    let mut reveal = read(&examples().join("service/setup-reveal.json"));
    reveal["nonce"] = Value::String(crypto::b64url(&[0u8; 16]));
    let a = s.on_text(&reveal.to_string(), &mut random);
    assert!(matches!(&a[..], [Action::Close(why)] if why.contains("commitment")), "{a:?}");
}
