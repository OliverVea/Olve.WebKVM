//! An ESP image as it lies in flash: its length, and so the SHA-256 of exactly the bytes its image file holds.
//!
//! An image is a 24-byte header (magic `0xE9`, the segment count at byte 1, "a SHA-256 is appended" at byte 23),
//! then each segment as an 8-byte header (load address, length) and its data, then padding and a checksum byte
//! that end on a 16-byte boundary, then the appended SHA-256 if the header says so. Whatever follows in flash
//! (erased `0xFF`, an older longer image) is not part of it, so the hash of a bootloader or an app read back from
//! flash equals the SHA-256 of the `.bin` that was written there.

use sha2::{Digest, Sha256};

pub const MAGIC: u8 = 0xE9;
const HEADER_LEN: u32 = 24;
const SEGMENT_HEADER_LEN: u32 = 8;
const MAX_SEGMENTS: u8 = 16;
const HASH_LEN: u32 = 32;

/// The length of the image at the start of a region of `region_len` bytes. `read(offset, buf)` fills `buf` from
/// the region.
pub fn image_len(region_len: u32, read: &mut dyn FnMut(u32, &mut [u8]) -> Result<(), String>) -> Result<u32, String> {
    let mut header = [0u8; HEADER_LEN as usize];
    read(0, &mut header)?;
    if header[0] != MAGIC {
        return Err(format!("no image: magic {:#04x}", header[0]));
    }
    let segments = header[1];
    if segments == 0 || segments > MAX_SEGMENTS {
        return Err(format!("{segments} segments"));
    }
    let mut pos = HEADER_LEN;
    for _ in 0..segments {
        let mut seg = [0u8; SEGMENT_HEADER_LEN as usize];
        if pos + SEGMENT_HEADER_LEN > region_len {
            return Err("a segment header past the end of the region".into());
        }
        read(pos, &mut seg)?;
        let len = u32::from_le_bytes([seg[4], seg[5], seg[6], seg[7]]);
        pos = pos
            .checked_add(SEGMENT_HEADER_LEN)
            .and_then(|p| p.checked_add(len))
            .filter(|&p| p <= region_len)
            .ok_or("a segment past the end of the region")?;
    }
    // Padding, then the checksum byte, end on a 16-byte boundary.
    let mut end = (pos + 1).div_ceil(16) * 16;
    if header[23] == 1 {
        end += HASH_LEN;
    }
    if end > region_len {
        return Err("the image runs past the end of the region".into());
    }
    Ok(end)
}

/// The SHA-256 of the image at the start of the region, read in chunks of `chunk` bytes.
pub fn image_sha256(
    region_len: u32,
    chunk: usize,
    read: &mut dyn FnMut(u32, &mut [u8]) -> Result<(), String>,
) -> Result<[u8; 32], String> {
    let len = image_len(region_len, read)?;
    let mut hasher = Sha256::new();
    let mut buf = vec![0u8; chunk.max(1)];
    let mut at = 0u32;
    while at < len {
        let n = (len - at).min(buf.len() as u32) as usize;
        read(at, &mut buf[..n])?;
        hasher.update(&buf[..n]);
        at += n as u32;
    }
    Ok(hasher.finalize().into())
}

pub fn hex(bytes: &[u8]) -> String {
    bytes.iter().map(|b| format!("{b:02x}")).collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    /// An image as esptool writes one: header, segments, padding, checksum, then the SHA-256 when `hashed`.
    fn image(segments: &[&[u8]], hashed: bool) -> Vec<u8> {
        let mut img = vec![0u8; HEADER_LEN as usize];
        img[0] = MAGIC;
        img[1] = segments.len() as u8;
        img[23] = hashed as u8;
        let mut checksum = 0xEFu8;
        for (i, data) in segments.iter().enumerate() {
            img.extend_from_slice(&(0x4038_0000u32 + i as u32 * 0x1000).to_le_bytes());
            img.extend_from_slice(&(data.len() as u32).to_le_bytes());
            img.extend_from_slice(data);
            checksum = data.iter().fold(checksum, |c, b| c ^ b);
        }
        while img.len() % 16 != 15 {
            img.push(0);
        }
        img.push(checksum);
        if hashed {
            let digest = Sha256::digest(&img);
            img.extend_from_slice(&digest);
        }
        img
    }

    fn reader(flash: &[u8]) -> impl FnMut(u32, &mut [u8]) -> Result<(), String> + '_ {
        move |at, buf| {
            let at = at as usize;
            buf.copy_from_slice(flash.get(at..at + buf.len()).ok_or("read past the end")?);
            Ok(())
        }
    }

    #[test]
    fn the_hash_of_an_image_in_flash_is_the_hash_of_its_file() {
        let file = image(&[&[1u8; 100], &[2u8; 3000], &[3u8; 7]], true);
        let mut flash = file.clone();
        flash.resize(32 * 1024, 0xFF);
        let len = image_len(flash.len() as u32, &mut reader(&flash)).unwrap();
        assert_eq!(len as usize, file.len());
        assert_eq!(len % 16, 0);
        let digest: [u8; 32] = Sha256::digest(&file).into();
        assert_eq!(image_sha256(flash.len() as u32, 4096, &mut reader(&flash)).unwrap(), digest);
        assert_eq!(image_sha256(flash.len() as u32, 7, &mut reader(&flash)).unwrap(), digest);
    }

    #[test]
    fn an_image_without_an_appended_hash_ends_at_its_checksum() {
        let file = image(&[&[9u8; 33]], false);
        let mut flash = file.clone();
        flash.resize(4096, 0xFF);
        assert_eq!(image_len(4096, &mut reader(&flash)).unwrap() as usize, file.len());
    }

    #[test]
    fn erased_flash_or_a_truncated_image_is_no_image() {
        let erased = vec![0xFFu8; 4096];
        assert!(image_len(4096, &mut reader(&erased)).unwrap_err().contains("magic"));
        let file = image(&[&[1u8; 5000]], true);
        assert!(image_len(4096, &mut reader(&file)).is_err());
        let mut zero = file.clone();
        zero[1] = 0;
        assert!(image_len(zero.len() as u32, &mut reader(&zero)).is_err());
    }

    #[test]
    fn hex_is_lower_case() {
        assert_eq!(hex(&[0x0a, 0xff]), "0aff");
    }
}
