// SPDX-License-Identifier: GPL-2.0-only
//! Transfer path rules, mirroring `app/NekoDrop.Core/Transfers/SendRules.cs`
//! and `app/NekoDrop.Core/Transfers/IncomingFileName.cs`.

use std::env;
use std::ffi::OsString;
use std::fs;
use std::path::{Component, Path, PathBuf};

/// Longest sanitized incoming name. Room is left for collision suffixes and
/// temporary file suffixes added later.
const MAX_NAME_LEN: usize = 200;

/// Strict http(s) URL check used before handing a web link to the sender.
/// Whitespace and control characters are rejected, matching `SendRules`.
pub fn is_sendable_url(s: &str) -> bool {
    if s.is_empty() || s.chars().any(|ch| ch.is_whitespace() || ch.is_control()) {
        return false;
    }
    parse_sendable_url(s)
}

/// Reduces an incoming file name to a single safe Windows file name.
///
/// Removes path components (including `..` traversal), control and Unicode
/// formatting characters, invalid Windows filename characters, trailing dots
/// and spaces, and protects reserved device names. Falls back to `"file"`.
pub fn sanitize_incoming_name(raw: &str) -> String {
    // Keep only the final component, treating both separators as path breaks.
    let unified = raw.replace('\\', "/");
    let leaf = unified.rsplit('/').next().unwrap_or("");

    let mut cleaned = String::with_capacity(leaf.len());
    for ch in leaf.chars() {
        // Zero-width joiners are legitimate in emoji and Persian/Indic words.
        if ch == '\u{200C}' || ch == '\u{200D}' {
            cleaned.push(ch);
        } else if ch.is_control() || is_unicode_format(ch) {
            continue;
        } else if is_invalid_filename_char(ch) {
            cleaned.push('_');
        } else {
            cleaned.push(ch);
        }
    }

    let mut name = cleaned
        .trim()
        .trim_end_matches(is_trailing_pad)
        .to_string();
    if name.is_empty() {
        return "file".to_string();
    }

    if name.chars().count() > MAX_NAME_LEN - 1 {
        let extension = name_extension(&name);
        let extension = if extension.chars().count() > 50 {
            String::new()
        } else {
            extension
        };
        let keep = (MAX_NAME_LEN - 1).saturating_sub(extension.chars().count());
        let stem: String = name.chars().take(keep).collect();
        let stem = stem.trim_end_matches(is_trailing_pad);
        name = format!("{stem}{extension}");
    }

    let stem = name.split('.').next().unwrap_or("").trim_end_matches(' ');
    if is_reserved_device_name(stem) {
        name.insert(0, '_');
    }
    name
}

/// Returns a free path in `folder` for `file_name`, adding ` (1)`, ` (2)`, ...
/// before the extension when the name is already taken.
pub fn unique_destination_path(folder: &Path, file_name: &str) -> PathBuf {
    let candidate = folder.join(file_name);
    if !candidate.exists() {
        return candidate;
    }

    let path = Path::new(file_name);
    let stem = path
        .file_stem()
        .and_then(|stem| stem.to_str())
        .unwrap_or(file_name);
    let extension = path.extension().and_then(|extension| extension.to_str());

    let mut index = 1_u64;
    loop {
        let numbered = match extension {
            Some(extension) => format!("{stem} ({index}).{extension}"),
            None => format!("{stem} ({index})"),
        };
        let candidate = folder.join(numbered);
        if !candidate.exists() {
            return candidate;
        }
        index += 1;
    }
}

/// True when `file` resolves to a location strictly inside `folder`.
///
/// Both sides are canonicalized (with a lexical fallback for paths that do not
/// exist yet), so `..` components and symlinks cannot escape the boundary.
pub fn is_inside_folder(file: &Path, folder: &Path) -> bool {
    let folder = resolve(folder);
    let file = resolve(file);
    file != folder && file.starts_with(&folder)
}

fn parse_sendable_url(url: &str) -> bool {
    let Some((scheme, rest)) = url.split_once("://") else {
        return false;
    };
    if !scheme.eq_ignore_ascii_case("http") && !scheme.eq_ignore_ascii_case("https") {
        return false;
    }

    let authority_end = rest
        .find(|ch| ch == '/' || ch == '?' || ch == '#')
        .unwrap_or(rest.len());
    let authority = &rest[..authority_end];
    if authority.is_empty() {
        return false;
    }

    let host_port = authority
        .rsplit_once('@')
        .map_or(authority, |(_, host)| host);
    let Some((host, port)) = split_host_port(host_port) else {
        return false;
    };
    if host.is_empty()
        || host.chars().any(|ch| {
            ch.is_whitespace()
                || ch.is_control()
                || matches!(
                    ch,
                    '<' | '>' | '"' | '{' | '}' | '|' | '\\' | '^' | '`' | '/' | '?' | '#'
                )
        })
    {
        return false;
    }
    if let Some(port) = port {
        if port.is_empty()
            || !port.bytes().all(|byte| byte.is_ascii_digit())
            || port.parse::<u16>().is_err()
        {
            return false;
        }
    }
    true
}

fn split_host_port(authority: &str) -> Option<(&str, Option<&str>)> {
    if let Some(rest) = authority.strip_prefix('[') {
        let end = rest.find(']')?;
        let host = &rest[..end];
        let tail = &rest[end + 1..];
        let port = if tail.is_empty() {
            None
        } else {
            Some(tail.strip_prefix(':')?)
        };
        return Some((host, port));
    }
    match authority.rsplit_once(':') {
        Some((host, port)) if !host.contains(':') => Some((host, Some(port))),
        Some(_) => None,
        None => Some((authority, None)),
    }
}

fn is_invalid_filename_char(ch: char) -> bool {
    matches!(ch, '<' | '>' | ':' | '"' | '/' | '\\' | '|' | '?' | '*')
}

fn is_trailing_pad(ch: char) -> bool {
    ch == ' ' || ch == '.'
}

fn is_unicode_format(ch: char) -> bool {
    matches!(
        ch,
        '\u{00AD}'
            | '\u{061C}'
            | '\u{070F}'
            | '\u{180E}'
            | '\u{200B}'
            | '\u{200E}'
            | '\u{200F}'
            | '\u{202A}'..='\u{202E}'
            | '\u{2060}'..='\u{2064}'
            | '\u{2066}'..='\u{206F}'
            | '\u{FEFF}'
            | '\u{FFF9}'..='\u{FFFB}'
            | '\u{1BCA0}'..='\u{1BCA3}'
            | '\u{1D173}'..='\u{1D17A}'
            | '\u{E0001}'
            | '\u{E0020}'..='\u{E007F}'
    )
}

fn name_extension(name: &str) -> String {
    match name.rsplit_once('.') {
        Some((stem, extension)) if !stem.is_empty() && !extension.is_empty() => {
            format!(".{extension}")
        }
        _ => String::new(),
    }
}

fn is_reserved_device_name(stem: &str) -> bool {
    let upper = stem.to_ascii_uppercase();
    matches!(
        upper.as_str(),
        "CON" | "PRN" | "AUX" | "NUL" | "CONIN$" | "CONOUT$"
    ) || is_numbered_device(&upper, "COM")
        || is_numbered_device(&upper, "LPT")
}

fn is_numbered_device(stem: &str, prefix: &str) -> bool {
    let Some(rest) = stem.strip_prefix(prefix) else {
        return false;
    };
    let mut chars = rest.chars();
    matches!(
        (chars.next(), chars.next()),
        (Some(digit), None) if matches!(digit, '1'..='9' | '¹' | '²' | '³')
    )
}

/// Canonicalizes the longest existing prefix, then resolves the remaining
/// components lexically so paths that do not exist yet can still be checked.
fn resolve(path: &Path) -> PathBuf {
    if let Ok(canonical) = fs::canonicalize(path) {
        return normalize(&strip_verbatim(&canonical));
    }

    let absolute = if path.is_absolute() {
        path.to_path_buf()
    } else {
        env::current_dir()
            .map(|cwd| cwd.join(path))
            .unwrap_or_else(|_| path.to_path_buf())
    };
    let absolute = strip_verbatim(&absolute);

    let mut existing = absolute.as_path();
    let mut tail: Vec<OsString> = Vec::new();
    loop {
        if let Ok(canonical) = fs::canonicalize(existing) {
            let mut resolved = strip_verbatim(&canonical);
            for part in tail.iter().rev() {
                resolved.push(part);
            }
            return normalize(&resolved);
        }
        match existing.parent() {
            Some(parent) => {
                if let Some(name) = existing.file_name() {
                    tail.push(name.to_os_string());
                }
                existing = parent;
            }
            None => break,
        }
    }
    normalize(&absolute)
}

fn normalize(path: &Path) -> PathBuf {
    let mut normalized = PathBuf::new();
    for component in path.components() {
        match component {
            Component::Prefix(_) | Component::RootDir => normalized.push(component.as_os_str()),
            Component::CurDir => {}
            Component::ParentDir => {
                normalized.pop();
            }
            Component::Normal(part) => normalized.push(part),
        }
    }
    normalized
}

fn strip_verbatim(path: &Path) -> PathBuf {
    #[cfg(windows)]
    {
        let text = path.to_string_lossy();
        if let Some(rest) = text.strip_prefix(r"\\?\UNC\") {
            return PathBuf::from(format!(r"\\{}", rest));
        }
        if let Some(rest) = text.strip_prefix(r"\\?\") {
            return PathBuf::from(rest);
        }
    }
    path.to_path_buf()
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_dir(name: &str) -> PathBuf {
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("../../target/test-tmp")
            .join(format!("transfers-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).expect("create transfers test directory");
        dir
    }

    #[test]
    fn accepts_only_sendable_web_urls() {
        assert!(is_sendable_url("https://example.com/file.zip"));
        assert!(is_sendable_url("http://192.168.1.5:8080/a?b=c#d"));
        assert!(is_sendable_url("HTTPS://EXAMPLE.COM/"));
        assert!(is_sendable_url("https://[::1]:443/file"));

        assert!(!is_sendable_url(""));
        assert!(!is_sendable_url("   "));
        assert!(!is_sendable_url("example.com"));
        assert!(!is_sendable_url("ftp://example.com/file"));
        assert!(!is_sendable_url("https://"));
        assert!(!is_sendable_url("https:///path"));
        assert!(!is_sendable_url("https://example.com/a b"));
        assert!(!is_sendable_url("https://exa\tmple.com/"));
        assert!(!is_sendable_url("https://example.com:notaport/"));
    }

    #[test]
    fn strips_path_traversal_and_control_characters() {
        assert_eq!(sanitize_incoming_name("../../etc/passwd"), "passwd");
        assert_eq!(
            sanitize_incoming_name(r"..\..\Windows\System32\evil.dll"),
            "evil.dll"
        );
        assert_eq!(sanitize_incoming_name(".."), "file");
        assert_eq!(sanitize_incoming_name("../"), "file");
        assert_eq!(sanitize_incoming_name("/"), "file");
        assert_eq!(sanitize_incoming_name(""), "file");
        assert_eq!(sanitize_incoming_name("   "), "file");
        assert_eq!(sanitize_incoming_name("..."), "file");
        assert_eq!(sanitize_incoming_name("C:\\Windows\\note.txt"), "note.txt");

        assert_eq!(sanitize_incoming_name("bad\u{0}name.txt"), "badname.txt");
        assert_eq!(sanitize_incoming_name("\u{202E}evil.txt"), "evil.txt");
        assert_eq!(sanitize_incoming_name("a\u{200D}b.txt"), "a\u{200D}b.txt");
        assert_eq!(
            sanitize_incoming_name("a<b>c:d\"e|f?g*h.txt"),
            "a_b_c_d_e_f_g_h.txt"
        );
        assert_eq!(sanitize_incoming_name("report . . "), "report");
        assert_eq!(sanitize_incoming_name("photo.jpg. "), "photo.jpg");
    }

    #[test]
    fn protects_reserved_windows_device_names() {
        assert_eq!(sanitize_incoming_name("CON"), "_CON");
        assert_eq!(sanitize_incoming_name("con.txt"), "_con.txt");
        assert_eq!(sanitize_incoming_name("PRN"), "_PRN");
        assert_eq!(sanitize_incoming_name("AUX.log"), "_AUX.log");
        assert_eq!(sanitize_incoming_name("NUL"), "_NUL");
        assert_eq!(sanitize_incoming_name("COM1"), "_COM1");
        assert_eq!(sanitize_incoming_name("LPT9.txt"), "_LPT9.txt");
        assert_eq!(sanitize_incoming_name("conin$"), "_conin$");

        assert_eq!(sanitize_incoming_name("COM0.txt"), "COM0.txt");
        assert_eq!(sanitize_incoming_name("COM10.txt"), "COM10.txt");
        assert_eq!(sanitize_incoming_name("console.txt"), "console.txt");
    }

    #[test]
    fn truncates_long_names_but_keeps_the_extension() {
        let long = format!("{}.jpg", "a".repeat(300));
        let sanitized = sanitize_incoming_name(&long);
        assert_eq!(sanitized.chars().count(), 199);
        assert!(sanitized.ends_with(".jpg"));

        let no_extension = "b".repeat(300);
        assert_eq!(
            sanitize_incoming_name(&no_extension).chars().count(),
            199
        );
    }

    #[test]
    fn numbers_colliding_destination_names() {
        let dir = test_dir("collisions");
        let first = unique_destination_path(&dir, "photo.jpg");
        assert_eq!(first, dir.join("photo.jpg"));
        fs::write(&first, b"one").unwrap();

        let second = unique_destination_path(&dir, "photo.jpg");
        assert_eq!(second, dir.join("photo (1).jpg"));
        fs::write(&second, b"two").unwrap();

        assert_eq!(
            unique_destination_path(&dir, "photo.jpg"),
            dir.join("photo (2).jpg")
        );

        fs::write(dir.join("notes"), b"note").unwrap();
        assert_eq!(
            unique_destination_path(&dir, "notes"),
            dir.join("notes (1)")
        );

        fs::write(dir.join("archive.tar.gz"), b"archive").unwrap();
        assert_eq!(
            unique_destination_path(&dir, "archive.tar.gz"),
            dir.join("archive.tar (1).gz")
        );
    }

    #[test]
    fn keeps_destinations_inside_the_drop_folder() {
        let dir = test_dir("inside");
        let folder = dir.join("drop");
        fs::create_dir_all(&folder).unwrap();
        fs::write(folder.join("inside.txt"), b"x").unwrap();

        assert!(is_inside_folder(&folder.join("inside.txt"), &folder));
        assert!(is_inside_folder(&folder.join("not-created.txt"), &folder));
        assert!(is_inside_folder(
            &folder.join("sub").join("deep.txt"),
            &folder
        ));

        assert!(!is_inside_folder(&folder, &folder));
        assert!(!is_inside_folder(
            &folder.join("..").join("outside.txt"),
            &folder
        ));
        assert!(!is_inside_folder(
            &dir.join("drop-other").join("x.txt"),
            &folder
        ));
    }
}
