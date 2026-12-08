//! The contract's string patterns, checked without a regex engine (one costs the firmware about 150 KB of flash).
//!
//! Every pattern in the contract is an anchored character class with a count: `^[0-9a-f]{4}$`, `^[A-Za-z0-9_-]+$`.
//! `build.rs` routes typify's pattern checks here and fails the build on a pattern outside that form, so a contract
//! change can't slip past unchecked.

#![allow(dead_code)]

#[derive(Debug, PartialEq, Eq)]
pub struct Pattern {
    ranges: Vec<(char, char)>,
    min: usize,
    max: Option<usize>,
}

/// `^[class]{n}$`, `^[class]{m,n}$`, `^[class]{m,}$`, `^[class]+$` or `^[class]*$`, the class made of single
/// characters and `a-z` ranges.
pub fn parse(pattern: &str) -> Option<Pattern> {
    let body = pattern.strip_prefix("^[")?.strip_suffix('$')?;
    let (class, count) = body.split_once(']')?;
    let chars: Vec<char> = class.chars().collect();
    if chars.is_empty() || chars.iter().any(|c| matches!(c, '\\' | '[' | ']' | '^')) {
        return None;
    }
    let mut ranges = Vec::new();
    let mut i = 0;
    while i < chars.len() {
        if i + 2 < chars.len() && chars[i + 1] == '-' {
            if chars[i] > chars[i + 2] {
                return None;
            }
            ranges.push((chars[i], chars[i + 2]));
            i += 3;
        } else {
            ranges.push((chars[i], chars[i]));
            i += 1;
        }
    }
    let (min, max) = match count {
        "+" => (1, None),
        "*" => (0, None),
        _ => {
            let n = count.strip_prefix('{')?.strip_suffix('}')?;
            match n.split_once(',') {
                Some((lo, "")) => (lo.parse().ok()?, None),
                Some((lo, hi)) => (lo.parse().ok()?, Some(hi.parse().ok()?)),
                None => {
                    let n = n.parse().ok()?;
                    (n, Some(n))
                }
            }
        }
    };
    Some(Pattern { ranges, min, max })
}

/// Whether `value` matches `pattern`, as an ECMAScript regex without flags would. A pattern `parse` refuses matches
/// nothing (the build refuses it first).
pub fn matches(pattern: &str, value: &str) -> bool {
    let Some(p) = parse(pattern) else { return false };
    let n = value.chars().count();
    n >= p.min
        && p.max.is_none_or(|max| n <= max)
        && value.chars().all(|c| p.ranges.iter().any(|&(lo, hi)| lo <= c && c <= hi))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn the_contract_patterns_match_as_a_regex_would() {
        let boot_id = "^[0-9a-f]{4}$";
        assert!(matches(boot_id, "3f9a"));
        assert!(!matches(boot_id, "3F9A"));
        assert!(!matches(boot_id, "3f9"));
        assert!(!matches(boot_id, "3f9a0"));
        assert!(!matches(boot_id, "3f9a\n"));

        let sha256 = "^[0-9a-f]{64}$";
        assert!(matches(sha256, &"0a".repeat(32)));
        assert!(!matches(sha256, &"0a".repeat(31)));
        assert!(!matches(sha256, &format!("{}g", "0".repeat(63))));

        let b64url = "^[A-Za-z0-9_-]+$";
        assert!(matches(b64url, "Az09_-"));
        assert!(!matches(b64url, ""));
        assert!(!matches(b64url, "a+b"));
        assert!(!matches(b64url, "ab=="));
        assert!(!matches(b64url, "é"));
    }

    #[test]
    fn other_forms_parse_or_are_refused() {
        assert_eq!(parse("^[a-c]{2,3}$").map(|p| (p.min, p.max)), Some((2, Some(3))));
        assert_eq!(parse("^[a]{2,}$").map(|p| (p.min, p.max)), Some((2, None)));
        assert_eq!(parse("^[a]*$").map(|p| (p.min, p.max)), Some((0, None)));
        for refused in ["[a-z]+", "^[a-z]+", "^[^a-z]+$", "^[\\d]+$", "^[z-a]+$", "^[a-z]+x$", "^(a|b)$", "^[]+$"] {
            assert_eq!(parse(refused), None, "{refused}");
        }
        assert!(!matches("^(a|b)$", "a"));
    }

    #[test]
    fn generated_types_check_their_patterns() {
        use crate::messages::{Base64Url, BootId};
        assert!(BootId::try_from("3f9a").is_ok());
        assert!(BootId::try_from("3F9A").is_err());
        assert!(Base64Url::try_from("abc_-9").is_ok());
        assert!(Base64Url::try_from("abc=").is_err());
    }
}
