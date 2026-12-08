//! The setup network's DNS: every name is the device, so a phone that joins it opens the setup page.

/// The answer to one DNS query: an A query gets `address`, any other type an empty answer. `None` for what isn't a
/// single-question query.
pub fn answer(query: &[u8], address: [u8; 4]) -> Option<Vec<u8>> {
    if query.len() < 12 || query.len() > 512 {
        return None;
    }
    let flags = u16::from_be_bytes([query[2], query[3]]);
    let questions = u16::from_be_bytes([query[4], query[5]]);
    let is_query = flags & 0x8000 == 0 && (flags >> 11) & 0xF == 0;
    if !is_query || questions != 1 {
        return None;
    }
    let mut end = 12;
    loop {
        let len = *query.get(end)? as usize;
        if len == 0 {
            end += 1;
            break;
        }
        if len & 0xC0 != 0 {
            return None;
        }
        end += 1 + len;
    }
    let qtype = u16::from_be_bytes([*query.get(end)?, *query.get(end + 1)?]);
    let qclass = u16::from_be_bytes([*query.get(end + 2)?, *query.get(end + 3)?]);
    end += 4;
    let is_a = qtype == 1 && qclass == 1;

    let mut out = Vec::with_capacity(end + 16);
    out.extend_from_slice(&query[0..2]);
    // A response, authoritative, recursion desired copied, no error.
    out.extend_from_slice(&(0x8400 | (flags & 0x0100)).to_be_bytes());
    out.extend_from_slice(&[0, 1, 0, is_a as u8, 0, 0, 0, 0]);
    out.extend_from_slice(&query[12..end]);
    if is_a {
        out.extend_from_slice(&[0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4]);
        out.extend_from_slice(&address);
    }
    Some(out)
}

#[cfg(test)]
mod tests {
    use super::*;

    fn query(name: &str, qtype: u16) -> Vec<u8> {
        let mut q = vec![0x12, 0x34, 0x01, 0x00, 0, 1, 0, 0, 0, 0, 0, 0];
        for label in name.split('.') {
            q.push(label.len() as u8);
            q.extend_from_slice(label.as_bytes());
        }
        q.push(0);
        q.extend_from_slice(&qtype.to_be_bytes());
        q.extend_from_slice(&[0, 1]);
        q
    }

    #[test]
    fn an_a_query_gets_the_device() {
        let q = query("connectivitycheck.gstatic.com", 1);
        let a = answer(&q, [192, 168, 4, 1]).unwrap();
        assert_eq!(&a[0..2], &[0x12, 0x34]);
        assert_eq!(&a[2..4], &[0x85, 0x00]);
        assert_eq!(&a[4..12], &[0, 1, 0, 1, 0, 0, 0, 0]);
        assert_eq!(&a[12..q.len()], &q[12..]);
        assert_eq!(&a[q.len()..], &[0xC0, 0x0C, 0, 1, 0, 1, 0, 0, 0, 60, 0, 4, 192, 168, 4, 1]);
    }

    #[test]
    fn other_types_get_no_answer_and_junk_gets_nothing() {
        let q = query("captive.apple.com", 28);
        let a = answer(&q, [192, 168, 4, 1]).unwrap();
        assert_eq!(&a[4..12], &[0, 1, 0, 0, 0, 0, 0, 0]);
        assert_eq!(a.len(), q.len());
        assert_eq!(answer(&q[..10], [192, 168, 4, 1]), None);
        assert_eq!(answer(&q[..q.len() - 2], [192, 168, 4, 1]), None);
        let mut response = q.clone();
        response[2] |= 0x80;
        assert_eq!(answer(&response, [192, 168, 4, 1]), None);
    }
}
