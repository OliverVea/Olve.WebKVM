//! Firmware updates over the link: checking an offer, and taking the image from binary frames.
//!
//! A binary frame is a 4-byte big-endian offset, then up to 4 KiB of the image, in order. The receiver writes each
//! frame to a [`Sink`] (the other app slot on the device), hashes it, and acknowledges every 16 KiB with
//! `firmware-progress` so the service, which keeps at most 64 KiB unacknowledged, never stalls. When the last byte
//! is in it checks the size and SHA-256, and the sink's own image checks run in `finish`.

use sha2::{Digest, Sha256};

pub const FRAME_PAYLOAD_MAX: usize = 4096;
pub const PROGRESS_EVERY: u32 = 16 * 1024;

/// An offer the device accepted.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct Offer {
    pub version: String,
    pub size: u32,
    pub sha256: [u8; 32],
}

/// Checks a `firmware` offer. `busy` is why the device can't take one now (a press in progress, an update already
/// running). The running image must not be on trial: it is confirmed or rejected first, and ESP-IDF would refuse to
/// write the other slot anyway. The `Err` is the `ack`'s reason.
pub fn check_offer(
    version: &str,
    size: u32,
    sha256_hex: &str,
    running_version: &str,
    on_trial: bool,
    slot_size: u32,
    busy: Option<&str>,
) -> Result<Offer, String> {
    if let Some(why) = busy {
        return Err(why.to_string());
    }
    if on_trial {
        return Err(format!("{running_version} is on trial: confirm or reject it first"));
    }
    if version == running_version {
        return Err(format!("already running {version}"));
    }
    if size == 0 {
        return Err("the image is empty".into());
    }
    if size > slot_size {
        return Err(format!("the image ({size} bytes) is bigger than an app slot ({slot_size} bytes)"));
    }
    let sha256 = parse_hex32(sha256_hex).ok_or_else(|| "sha256 is not 64 hex digits".to_string())?;
    Ok(Offer { version: version.to_string(), size, sha256 })
}

fn parse_hex32(hex: &str) -> Option<[u8; 32]> {
    if hex.len() != 64 {
        return None;
    }
    let mut out = [0u8; 32];
    for (i, b) in out.iter_mut().enumerate() {
        *b = u8::from_str_radix(hex.get(i * 2..i * 2 + 2)?, 16).ok()?;
    }
    Some(out)
}

/// Where the image goes.
pub trait Sink {
    fn write(&mut self, data: &[u8]) -> Result<(), String>;
    /// All bytes are in and the SHA-256 matched: run the platform's own checks.
    fn finish(&mut self) -> Result<(), String>;
    fn abort(&mut self);
}

/// What to report, in order.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum Event {
    Receiving(u32),
    Verifying,
    /// The image is in the slot and checked: set it to boot, report `rebooting`, restart.
    Ready,
    Failed(String),
}

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
enum State {
    Receiving,
    Ready,
    Failed,
}

pub struct Receiver<S: Sink> {
    sink: S,
    offer: Offer,
    hasher: Sha256,
    received: u32,
    acked: u32,
    state: State,
}

impl<S: Sink> Receiver<S> {
    pub fn new(offer: Offer, sink: S) -> Self {
        Self { sink, offer, hasher: Sha256::new(), received: 0, acked: 0, state: State::Receiving }
    }

    pub fn offer(&self) -> &Offer {
        &self.offer
    }

    pub fn received(&self) -> u32 {
        self.received
    }

    pub fn is_receiving(&self) -> bool {
        self.state == State::Receiving
    }

    /// One binary frame.
    pub fn frame(&mut self, frame: &[u8]) -> Vec<Event> {
        if self.state != State::Receiving {
            return Vec::new();
        }
        if frame.len() <= 4 {
            return self.fail("a firmware frame is a 4-byte offset and at least one byte".into());
        }
        let offset = u32::from_be_bytes([frame[0], frame[1], frame[2], frame[3]]);
        let data = &frame[4..];
        if offset != self.received {
            return self.fail(format!("a frame at {offset}, expected {}", self.received));
        }
        if data.len() > FRAME_PAYLOAD_MAX {
            return self.fail(format!("a frame of {} bytes, at most {FRAME_PAYLOAD_MAX}", data.len()));
        }
        if self.received as u64 + data.len() as u64 > self.offer.size as u64 {
            return self.fail(format!("more than the {} bytes offered", self.offer.size));
        }
        if let Err(e) = self.sink.write(data) {
            return self.fail(format!("writing the slot: {e}"));
        }
        self.hasher.update(data);
        self.received += data.len() as u32;

        if self.received < self.offer.size {
            if self.received - self.acked >= PROGRESS_EVERY {
                self.acked = self.received;
                return vec![Event::Receiving(self.received)];
            }
            return Vec::new();
        }

        let mut events = vec![Event::Receiving(self.received), Event::Verifying];
        let digest: [u8; 32] = std::mem::take(&mut self.hasher).finalize().into();
        if digest != self.offer.sha256 {
            events.extend(self.fail("the image's SHA-256 doesn't match the offer".into()));
            return events;
        }
        if let Err(e) = self.sink.finish() {
            events.extend(self.fail(format!("the image doesn't check out: {e}")));
            return events;
        }
        self.state = State::Ready;
        events.push(Event::Ready);
        events
    }

    /// The socket dropped mid-transfer, or something else ended the update.
    pub fn abort(&mut self) {
        if self.state == State::Receiving {
            self.state = State::Failed;
            self.sink.abort();
        }
    }

    fn fail(&mut self, reason: String) -> Vec<Event> {
        self.state = State::Failed;
        self.sink.abort();
        vec![Event::Failed(reason)]
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[derive(Default)]
    struct Mem {
        bytes: Vec<u8>,
        finished: bool,
        aborted: bool,
        fail_finish: bool,
    }

    impl Sink for &mut Mem {
        fn write(&mut self, data: &[u8]) -> Result<(), String> {
            self.bytes.extend_from_slice(data);
            Ok(())
        }
        fn finish(&mut self) -> Result<(), String> {
            if self.fail_finish {
                return Err("bad magic".into());
            }
            self.finished = true;
            Ok(())
        }
        fn abort(&mut self) {
            self.aborted = true;
        }
    }

    fn image(n: usize) -> Vec<u8> {
        (0..n).map(|i| (i * 7 % 251) as u8).collect()
    }

    fn offer_for(img: &[u8]) -> Offer {
        Offer { version: "0.2.0".into(), size: img.len() as u32, sha256: Sha256::digest(img).into() }
    }

    fn frames(img: &[u8]) -> Vec<Vec<u8>> {
        img.chunks(FRAME_PAYLOAD_MAX)
            .enumerate()
            .map(|(i, c)| {
                let mut f = ((i * FRAME_PAYLOAD_MAX) as u32).to_be_bytes().to_vec();
                f.extend_from_slice(c);
                f
            })
            .collect()
    }

    #[test]
    fn checks_offers() {
        let sha = "b13ab5147bb85a39e6b7df82e0c82bf839813661d39a18f6c86a799df743cc37";
        let slot = 0x1C0000;
        assert!(check_offer("0.2.0", 1_245_184, sha, "0.1.0", false, slot, None).is_ok());
        assert_eq!(check_offer("0.1.0", 10, sha, "0.1.0", false, slot, None).unwrap_err(), "already running 0.1.0");
        assert!(check_offer("0.2.0", slot + 1, sha, "0.1.0", false, slot, None).unwrap_err().contains("bigger"));
        assert_eq!(
            check_offer("0.2.0", 10, sha, "0.1.0", false, slot, Some("a press is in progress")).unwrap_err(),
            "a press is in progress"
        );
        assert!(check_offer("0.2.0", 10, "abc", "0.1.0", false, slot, None).is_err());
        assert!(check_offer("0.2.0", 0, sha, "0.1.0", false, slot, None).is_err());
        assert_eq!(
            check_offer("0.2.0", 10, sha, "0.1.0", true, slot, None).unwrap_err(),
            "0.1.0 is on trial: confirm or reject it first"
        );
    }

    #[test]
    fn takes_an_image_and_acknowledges_every_16_kib() {
        let img = image(70_000);
        let mut mem = Mem::default();
        let mut rx = Receiver::new(offer_for(&img), &mut mem);
        let mut events = Vec::new();
        for f in frames(&img) {
            events.extend(rx.frame(&f));
        }
        assert_eq!(
            events,
            vec![
                Event::Receiving(16_384),
                Event::Receiving(32_768),
                Event::Receiving(49_152),
                Event::Receiving(65_536),
                Event::Receiving(70_000),
                Event::Verifying,
                Event::Ready
            ]
        );
        drop(rx);
        assert_eq!(mem.bytes, img);
        assert!(mem.finished && !mem.aborted);
    }

    #[test]
    fn a_frame_out_of_order_fails_the_update() {
        let img = image(10_000);
        let mut mem = Mem::default();
        let mut rx = Receiver::new(offer_for(&img), &mut mem);
        let f = frames(&img);
        assert!(rx.frame(&f[0]).is_empty());
        assert_eq!(rx.frame(&f[2]), vec![Event::Failed("a frame at 8192, expected 4096".into())]);
        assert!(rx.frame(&f[1]).is_empty());
        drop(rx);
        assert!(mem.aborted);
    }

    #[test]
    fn a_wrong_hash_fails_the_update() {
        let img = image(5_000);
        let mut offer = offer_for(&img);
        offer.sha256[0] ^= 1;
        let mut mem = Mem::default();
        let mut rx = Receiver::new(offer, &mut mem);
        let events: Vec<Event> = frames(&img).iter().flat_map(|f| rx.frame(f)).collect();
        assert_eq!(events.last(), Some(&Event::Failed("the image's SHA-256 doesn't match the offer".into())));
        drop(rx);
        assert!(mem.aborted && !mem.finished);
    }

    #[test]
    fn too_many_bytes_or_a_bad_image_fail() {
        let img = image(5_000);
        let offer = offer_for(&img[..4_100]);
        let mut mem = Mem::default();
        let mut rx = Receiver::new(offer, &mut mem);
        assert!(rx.frame(&frames(&img)[0]).is_empty());
        assert!(matches!(rx.frame(&frames(&img)[1])[0], Event::Failed(_)));

        let mut mem = Mem { fail_finish: true, ..Mem::default() };
        let mut rx = Receiver::new(offer_for(&img), &mut mem);
        let events: Vec<Event> = frames(&img).iter().flat_map(|f| rx.frame(f)).collect();
        assert_eq!(events.last(), Some(&Event::Failed("the image doesn't check out: bad magic".into())));
    }
}
