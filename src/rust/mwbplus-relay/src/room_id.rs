//! Room id validation: canonical 43-char base64url encoding of 32 bytes (same rule as RoomId.cs).

pub const LENGTH: usize = 43;

pub fn is_valid(id: &str) -> bool {
    let b = id.as_bytes();
    // 43 chars carry 258 bits for 256: the last char's low 2 bits must be zero (value % 4 == 0).
    b.len() == LENGTH
        && b.iter().all(|&c| sextet(c).is_some())
        && sextet(b[LENGTH - 1]).is_some_and(|v| v & 3 == 0)
}

fn sextet(c: u8) -> Option<u8> {
    match c {
        b'A'..=b'Z' => Some(c - b'A'),
        b'a'..=b'z' => Some(c - b'a' + 26),
        b'0'..=b'9' => Some(c - b'0' + 52),
        b'-' => Some(62),
        b'_' => Some(63),
        _ => None,
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    const GOOD: &str = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";

    #[test]
    fn accepts_canonical_ids() {
        assert!(is_valid(GOOD));
        assert!(is_valid("-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_-_A"));
        assert!(is_valid("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPg"));
    }

    #[test]
    fn rejects_wrong_length_alphabet_or_noncanonical_tail() {
        assert!(!is_valid(""));
        assert!(!is_valid("short"));
        assert!(!is_valid(&GOOD[..42]));
        assert!(!is_valid(&format!("{GOOD}A")));
        assert!(!is_valid("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA+"));
        assert!(!is_valid("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="));
        // last char 'B' has non-zero trailing bits: not the canonical encoding of any 32 bytes
        assert!(!is_valid("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAB"));
        assert!(!is_valid("ÄAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"));
    }
}
