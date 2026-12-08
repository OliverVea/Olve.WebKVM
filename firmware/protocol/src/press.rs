//! Which button line selects which input. The lines K1–K4 are numbered in the order their wires are soldered, and a
//! switch's front buttons need not select its inputs in that order: on the KCEVE HDMI KVM they select them in reverse.

use crate::KvmInput;

/// For each input 1–4, the line (K1–K4, as 1–4) whose press selects it. Each line selects one input.
#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub struct LineMap([u8; 4]);

impl LineMap {
    /// The KCEVE HDMI KVM: K1–K4 select inputs 4, 3, 2, 1, read back on `JP1` and the KVM's `Routing Change` lines
    /// on kvm-poc (2026-12-08), under ESPHome and under this firmware.
    pub const KVM: LineMap = LineMap([4, 3, 2, 1]);

    /// `None` unless `lines` names each of 1–4 once.
    pub fn new(lines: [u8; 4]) -> Option<Self> {
        let mut sorted = lines;
        sorted.sort_unstable();
        (sorted == [1, 2, 3, 4]).then_some(Self(lines))
    }

    /// Four digits, input 1's line first: "4321" is [`LineMap::KVM`].
    pub fn parse(s: &str) -> Option<Self> {
        let digits: Vec<u8> = s.trim().bytes().map(|b| b.wrapping_sub(b'0')).collect();
        Self::new(digits.try_into().ok()?)
    }

    /// The line to press for `input`.
    pub fn line(&self, input: KvmInput) -> u8 {
        self.0[usize::from(input.get() - 1)]
    }
}

impl Default for LineMap {
    fn default() -> Self {
        Self::KVM
    }
}

impl std::fmt::Display for LineMap {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        self.0.iter().try_for_each(|l| write!(f, "{l}"))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn input(n: u8) -> KvmInput {
        KvmInput::new(n.into()).unwrap()
    }

    /// kvm-poc, 2026-12-08: a request for input 2 pressed K2 and the KVM went to input 3; one for input 1 pressed K1
    /// and it went to input 4.
    #[test]
    fn the_kvm_presses_the_line_that_selects_each_input() {
        let lines = LineMap::default();
        assert_eq!([1, 2, 3, 4].map(|n| lines.line(input(n))), [4, 3, 2, 1]);
    }

    #[test]
    fn a_map_names_each_line_once() {
        assert!(LineMap::new([1, 2, 3, 4]).is_some());
        assert!(LineMap::new([2, 1, 4, 3]).is_some());
        for bad in [[1, 1, 2, 3], [0, 1, 2, 3], [1, 2, 3, 5], [4, 4, 4, 4]] {
            assert!(LineMap::new(bad).is_none(), "{bad:?}");
        }
    }

    #[test]
    fn a_map_reads_and_prints_as_four_digits() {
        assert_eq!(LineMap::parse("4321"), Some(LineMap::KVM));
        assert_eq!(LineMap::parse(" 1234 ").map(|m| m.line(input(3))), Some(3));
        assert_eq!(LineMap::KVM.to_string(), "4321");
        for bad in ["", "432", "43210", "4x21", "1123", "１２３４"] {
            assert!(LineMap::parse(bad).is_none(), "{bad:?}");
        }
    }
}
