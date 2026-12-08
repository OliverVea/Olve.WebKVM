//! The setup key exchange (docs/design/device-link.md, "The confirmation code comes from the key exchange").
//!
//! 1. service → `setup-commit`: `C = SHA-256(Ps ‖ Ns)`;
//! 2. device → `setup-key`: `Pd`, `Nd`;
//! 3. service → `setup-reveal`: `Ps`, `Ns`, which the device checks against `C`;
//! 4. both: `Z = ECDH(Pd, Ps)` (the x-coordinate), the 6-digit code
//!    `BE32(SHA-256("webkvm-setup-v1" ‖ Pd ‖ Ps ‖ Nd ‖ Ns)[0..4]) mod 10⁶`, and the sealing key
//!    `HKDF-SHA256(Z, salt = Nd ‖ Ns, info = "webkvm-credential-v1")`;
//! 5. service → `credential`: a 12-byte nonce, the AES-256-GCM ciphertext of the 32-byte credential with `deviceId`
//!    as associated data, the tag.
//!
//! Random bytes come from the caller (`esp_fill_random` on the device), so the tests use the contract's fixed
//! vector.

use aes_gcm::aead::{Aead, KeyInit, Payload};
use aes_gcm::{Aes256Gcm, Nonce};
use base64::engine::general_purpose::URL_SAFE_NO_PAD;
use base64::Engine;
use hkdf::Hkdf;
use p256::elliptic_curve::sec1::ToEncodedPoint;
use sha2::{Digest, Sha256};

pub const PUBLIC_KEY_LEN: usize = 65;
pub const NONCE_LEN: usize = 16;
pub const CREDENTIAL_LEN: usize = 32;
pub const GCM_NONCE_LEN: usize = 12;
pub const GCM_TAG_LEN: usize = 16;
const CODE_LABEL: &[u8] = b"webkvm-setup-v1";
const KEY_INFO: &[u8] = b"webkvm-credential-v1";

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum CryptoError {
    /// The 32 random bytes aren't a valid P-256 scalar (about 2⁻³² likely): draw again.
    BadSecret,
    BadServiceKey,
    BadLength(&'static str),
    /// The service's key and nonce don't match its commitment.
    CommitmentMismatch,
    /// The sealed credential doesn't open: wrong key, tampered, or another `deviceId`.
    SealBroken,
    BadBase64(&'static str),
}

impl std::fmt::Display for CryptoError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            Self::BadSecret => write!(f, "the random secret is not a P-256 scalar"),
            Self::BadServiceKey => write!(f, "the service's public key is not a P-256 point"),
            Self::BadLength(what) => write!(f, "{what} has the wrong length"),
            Self::CommitmentMismatch => write!(f, "the service's key doesn't match its commitment"),
            Self::SealBroken => write!(f, "the credential doesn't open"),
            Self::BadBase64(what) => write!(f, "{what} is not base64url"),
        }
    }
}

impl std::error::Error for CryptoError {}

pub fn b64url(bytes: &[u8]) -> String {
    URL_SAFE_NO_PAD.encode(bytes)
}

pub fn from_b64url(text: &str, what: &'static str) -> Result<Vec<u8>, CryptoError> {
    URL_SAFE_NO_PAD.decode(text).map_err(|_| CryptoError::BadBase64(what))
}

/// `SHA-256(Ps ‖ Ns)`.
pub fn commitment(service_public: &[u8], service_nonce: &[u8]) -> [u8; 32] {
    let mut h = Sha256::new();
    h.update(service_public);
    h.update(service_nonce);
    h.finalize().into()
}

/// The 6-digit confirmation code, with leading zeros.
pub fn confirmation_code(pd: &[u8], ps: &[u8], nd: &[u8], ns: &[u8]) -> String {
    let mut h = Sha256::new();
    for part in [CODE_LABEL, pd, ps, nd, ns] {
        h.update(part);
    }
    let digest = h.finalize();
    let n = u32::from_be_bytes([digest[0], digest[1], digest[2], digest[3]]) % 1_000_000;
    format!("{n:06}")
}

/// The key that seals the credential.
pub fn sealing_key(shared_x: &[u8], nd: &[u8], ns: &[u8]) -> [u8; 32] {
    let mut salt = Vec::with_capacity(nd.len() + ns.len());
    salt.extend_from_slice(nd);
    salt.extend_from_slice(ns);
    let hk = Hkdf::<Sha256>::new(Some(&salt), shared_x);
    let mut key = [0u8; 32];
    hk.expand(KEY_INFO, &mut key).expect("32 bytes is a valid HKDF-SHA256 length");
    key
}

/// Opens `credential.sealed`: nonce ‖ ciphertext ‖ tag, with `deviceId` as associated data.
pub fn open_credential(key: &[u8; 32], device_id: &str, sealed: &[u8]) -> Result<[u8; CREDENTIAL_LEN], CryptoError> {
    if sealed.len() != GCM_NONCE_LEN + CREDENTIAL_LEN + GCM_TAG_LEN {
        return Err(CryptoError::BadLength("sealed"));
    }
    let (nonce, rest) = sealed.split_at(GCM_NONCE_LEN);
    let nonce: [u8; GCM_NONCE_LEN] = nonce.try_into().expect("split at the nonce's length");
    let cipher = Aes256Gcm::new(key.into());
    let plain = cipher
        .decrypt(&Nonce::from(nonce), Payload { msg: rest, aad: device_id.as_bytes() })
        .map_err(|_| CryptoError::SealBroken)?;
    plain.try_into().map_err(|_| CryptoError::BadLength("credential"))
}

/// Seals a credential the way the service does; the tests use it.
pub fn seal_credential(key: &[u8; 32], device_id: &str, nonce: &[u8; GCM_NONCE_LEN], credential: &[u8]) -> Vec<u8> {
    let cipher = Aes256Gcm::new(key.into());
    let ct = cipher
        .encrypt(&Nonce::from(*nonce), Payload { msg: credential, aad: device_id.as_bytes() })
        .expect("AES-GCM encryption of 32 bytes cannot fail");
    let mut out = nonce.to_vec();
    out.extend_from_slice(&ct);
    out
}

/// `Authorization: Device <credential>` (base64url, no padding).
pub fn credential_header(credential: &[u8]) -> String {
    format!("Device {}", b64url(credential))
}

fn constant_time_eq(a: &[u8], b: &[u8]) -> bool {
    a.len() == b.len() && a.iter().zip(b).fold(0u8, |acc, (x, y)| acc | (x ^ y)) == 0
}

/// The device's half of the exchange: an ephemeral key and a nonce.
pub struct DeviceExchange {
    secret: p256::SecretKey,
    public: [u8; PUBLIC_KEY_LEN],
    nonce: [u8; NONCE_LEN],
}

/// What both sides hold after `setup-reveal`.
#[derive(Clone)]
pub struct Agreed {
    pub code: String,
    sealing_key: [u8; 32],
}

impl std::fmt::Debug for Agreed {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.debug_struct("Agreed").field("code", &self.code).finish_non_exhaustive()
    }
}

impl Agreed {
    pub fn open_credential(&self, device_id: &str, sealed: &[u8]) -> Result<[u8; CREDENTIAL_LEN], CryptoError> {
        open_credential(&self.sealing_key, device_id, sealed)
    }

    pub fn sealing_key(&self) -> &[u8; 32] {
        &self.sealing_key
    }
}

impl DeviceExchange {
    /// `secret` and `nonce` are random bytes.
    pub fn new(secret: [u8; 32], nonce: [u8; NONCE_LEN]) -> Result<Self, CryptoError> {
        let secret = p256::SecretKey::from_slice(&secret).map_err(|_| CryptoError::BadSecret)?;
        let point = secret.public_key().to_encoded_point(false);
        let public: [u8; PUBLIC_KEY_LEN] =
            point.as_bytes().try_into().map_err(|_| CryptoError::BadLength("public key"))?;
        Ok(Self { secret, public, nonce })
    }

    pub fn public_key(&self) -> &[u8; PUBLIC_KEY_LEN] {
        &self.public
    }

    pub fn nonce(&self) -> &[u8; NONCE_LEN] {
        &self.nonce
    }

    /// Checks the service's reveal against its commitment, then derives the code and the sealing key.
    pub fn finish(&self, commitment_bytes: &[u8], ps: &[u8], ns: &[u8]) -> Result<Agreed, CryptoError> {
        if ps.len() != PUBLIC_KEY_LEN {
            return Err(CryptoError::BadLength("service public key"));
        }
        if ns.len() != NONCE_LEN {
            return Err(CryptoError::BadLength("service nonce"));
        }
        if !constant_time_eq(&commitment(ps, ns), commitment_bytes) {
            return Err(CryptoError::CommitmentMismatch);
        }
        let service = p256::PublicKey::from_sec1_bytes(ps).map_err(|_| CryptoError::BadServiceKey)?;
        let shared = p256::ecdh::diffie_hellman(self.secret.to_nonzero_scalar(), service.as_affine());
        let z = shared.raw_secret_bytes();
        Ok(Agreed {
            code: confirmation_code(&self.public, ps, &self.nonce, ns),
            sealing_key: sealing_key(&z[..], &self.nonce, ns),
        })
    }

    /// The ECDH x-coordinate with a peer key; the tests compare it with the vector.
    pub fn shared_secret(&self, peer: &[u8]) -> Result<[u8; 32], CryptoError> {
        let peer = p256::PublicKey::from_sec1_bytes(peer).map_err(|_| CryptoError::BadServiceKey)?;
        let shared = p256::ecdh::diffie_hellman(self.secret.to_nonzero_scalar(), peer.as_affine());
        Ok((*shared.raw_secret_bytes()).into())
    }
}
