// SPDX-License-Identifier: GPL-2.0-only
//! Turning sender-controlled text into one safe file-name component.
use regex::Regex;
use std::sync::OnceLock;
use unicode_normalization::UnicodeNormalization;

pub const MAX_NAME_UNITS: usize = 255;
pub const MAX_NAME_ATTEMPTS: u32 = 10_000;

fn unsafe_char() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    // Separators, what Windows forbids (a colon selects an alternate data
    // stream), control characters, and bidi overrides: "gpj.<U+202E>exe"
    // shows as "exe.jpg".
    RE.get_or_init(|| {
        Regex::new(
            "[/\\\\\\x00<>:\"|?*]|[\u{202A}-\u{202E}\u{2066}-\u{2069}\u{200B}-\u{200F}\u{FEFF}]|[\\x01-\\x1f\\x7f-\\u{9f}]",
        )
        .unwrap()
    })
}

fn device_name() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    // Windows resolves these to devices whatever extension follows.
    RE.get_or_init(|| Regex::new(r"(?i)^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])$").unwrap())
}

/// Whether text holds a character no stored name may have.
pub fn has_unsafe_char(text: &str) -> bool {
    unsafe_char().is_match(text)
}

/// Python's `os.path.splitext` on a bare name: the extension starts at the
/// last dot unless every character before it is a dot.
pub fn split_ext(name: &str) -> (&str, &str) {
    match name.rfind('.') {
        Some(i) if name[..i].chars().any(|c| c != '.') => (&name[..i], &name[i..]),
        _ => (name, ""),
    }
}

fn utf16_len(s: &str) -> usize {
    s.encode_utf16().count()
}

/// One non-hidden filesystem component from sender-controlled text.
pub fn safe_name(name: &str, fallback: &str) -> String {
    let replaced = name.replace('\\', "/");
    let leaf = replaced.rsplit('/').next().unwrap_or("");
    let leaf: String = leaf.nfc().collect();
    let cleaned = unsafe_char().replace_all(&leaf, "");
    // Windows drops trailing dots and spaces itself, which would let two
    // different names land on one file.
    let cleaned = cleaned.trim().trim_start_matches('.').trim_end_matches(['.', ' ']);
    let (stem, ext) = split_ext(cleaned);
    let mut stem = stem.to_string();
    let first = stem.split('.').next().unwrap_or("");
    if device_name().is_match(first) {
        stem.insert(0, '_');
    }
    while utf16_len(&stem) + utf16_len(ext) > MAX_NAME_UNITS && !stem.is_empty() {
        stem.pop();
    }
    let out = format!("{stem}{ext}");
    if out.is_empty() {
        fallback.to_string()
    } else {
        out
    }
}

/// `name` with `-number` before its extension; 0 is the bare name.
pub fn numbered(name: &str, number: u32) -> String {
    if number == 0 {
        return name.to_string();
    }
    let (stem, ext) = split_ext(name);
    format!("{stem}-{number}{ext}")
}

/// Unicode case folding close enough for comparing stored names.
pub fn casefold(s: &str) -> String {
    s.chars().flat_map(char::to_lowercase).collect()
}

#[cfg(test)]
mod tests {
    use super::*;
    #[test]
    fn names() {
        assert_eq!(safe_name("../../etc/passwd", "f"), "passwd");
        assert_eq!(safe_name("a\\b\\c.txt", "f"), "c.txt");
        assert_eq!(safe_name("gpj.\u{202E}exe", "f"), "gpj.exe");
        assert_eq!(safe_name("CON.txt", "f"), "_CON.txt");
        assert_eq!(safe_name("...", "f"), "f");
        assert_eq!(safe_name(" .hidden. ", "f"), "hidden");
        assert_eq!(safe_name("a:b", "f"), "ab");
        assert_eq!(numbered("photo.jpg", 2), "photo-2.jpg");
        assert_eq!(numbered(".bashrc", 1), ".bashrc-1");
        let long = "x".repeat(300) + ".jpg";
        assert_eq!(safe_name(&long, "f").encode_utf16().count(), 255);
    }
}
