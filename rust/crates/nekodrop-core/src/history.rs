// SPDX-License-Identifier: GPL-2.0-only
//! Transfer history, mirroring `app/NekoDrop.Core/Settings/History.cs`.
//!
//! Records are persisted as PascalCase JSON in `%LocalAppData%\nekodrop\history.json`
//! and capped at `TransferHistory::MAX_ENTRIES`.

use serde::{Deserialize, Serialize};
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::time::{SystemTime, UNIX_EPOCH};
use uuid::Uuid;

/// One persisted transfer (received or sent).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "PascalCase", default)]
pub struct TransferRecord {
    #[serde(default = "default_id")]
    pub id: String,
    /// "received" or "sent".
    pub direction: String,
    pub peer: String,
    pub name: String,
    pub paths: Vec<String>,
    /// Web URL (http/https) when this record represents a shared link.
    pub url: String,
    pub bytes: u64,
    /// "done", "failed", "declined", or "cancelled".
    pub status: String,
    pub error: String,
    pub live_photo: bool,
    #[serde(default = "default_when")]
    pub when: String,
}

impl Default for TransferRecord {
    fn default() -> Self {
        Self {
            id: default_id(),
            direction: "received".to_string(),
            peer: String::new(),
            name: String::new(),
            paths: Vec::new(),
            url: String::new(),
            bytes: 0,
            status: "done".to_string(),
            error: String::new(),
            live_photo: false,
            when: default_when(),
        }
    }
}

impl TransferRecord {
    /// The first stored path, or `""` for link-only records.
    pub fn primary_path(&self) -> &str {
        self.paths.first().map(String::as_str).unwrap_or("")
    }

    pub fn is_received(&self) -> bool {
        self.direction == "received"
    }

    pub fn is_sent(&self) -> bool {
        self.direction == "sent"
    }

    pub fn is_link(&self) -> bool {
        !self.url.is_empty()
    }

    pub fn failed(&self) -> bool {
        matches!(self.status.as_str(), "failed" | "declined" | "cancelled")
    }

    /// Human-readable size using the same rounding as the C# implementation.
    /// Zero bytes renders as an empty string.
    pub fn format_bytes(bytes: u64) -> String {
        const KB: f64 = 1024.0;
        const MB: f64 = 1024.0 * 1024.0;
        const GB: f64 = 1024.0 * 1024.0 * 1024.0;

        if bytes == 0 {
            return String::new();
        }
        if bytes < 1024 {
            return format!("{bytes} B");
        }
        if bytes < 1024 * 1024 {
            return format!("{} KB", trim_fraction(bytes as f64 / KB, 1));
        }
        if bytes < 1024 * 1024 * 1024 {
            return format!("{} MB", trim_fraction(bytes as f64 / MB, 1));
        }
        format!("{} GB", trim_fraction(bytes as f64 / GB, 2))
    }
}

/// Persists the most recent transfers.
pub struct TransferHistory;

impl TransferHistory {
    /// The history keeps at most this many records.
    pub const MAX_ENTRIES: usize = 200;

    /// True when `url` is an absolute http(s) URL with a host.
    pub fn is_web_url(url: &str) -> bool {
        parse_web_url(url).is_some()
    }

    /// A compact label for a shared link: `host` plus the path, truncated to
    /// 28 characters, matching `TransferHistory.ShortUrlLabel` in C#.
    pub fn short_url_label(url: &str) -> String {
        let Some(parsed) = parse_web_url(url) else {
            return url.to_string();
        };
        let path = parsed.path.trim_end_matches('/');
        if path.is_empty() {
            return parsed.host.to_string();
        }
        let path = if path.chars().count() > 28 {
            let mut shortened: String = path.chars().take(28).collect();
            shortened.push('…');
            shortened
        } else {
            path.to_string()
        };
        format!("{}{}", parsed.host, path)
    }

    /// Reads the history file, returning an empty list when it is missing or
    /// corrupt. At most `MAX_ENTRIES` records are returned.
    pub fn load(path: &Path) -> Vec<TransferRecord> {
        let Ok(text) = fs::read_to_string(path) else {
            return Vec::new();
        };
        let Ok(mut items) = serde_json::from_str::<Vec<TransferRecord>>(&text) else {
            return Vec::new();
        };
        items.truncate(Self::MAX_ENTRIES);
        items
    }

    /// Writes the history atomically, keeping only the first `MAX_ENTRIES`
    /// records.
    pub fn save(path: &Path, items: &[TransferRecord]) -> io::Result<()> {
        let kept = &items[..items.len().min(Self::MAX_ENTRIES)];
        let json = serde_json::to_string_pretty(kept)
            .map_err(|err| io::Error::new(io::ErrorKind::InvalidData, err))?;
        if let Some(parent) = path.parent() {
            if !parent.as_os_str().is_empty() {
                fs::create_dir_all(parent)?;
            }
        }
        let tmp = with_tmp_suffix(path);
        fs::write(&tmp, json)?;
        atomic_replace(&tmp, path)
    }
}

fn default_id() -> String {
    Uuid::new_v4().to_string().chars().take(10).collect()
}

fn default_when() -> String {
    let secs = SystemTime::now()
        .duration_since(UNIX_EPOCH)
        .unwrap_or_default()
        .as_secs() as i64;
    let days = secs.div_euclid(86_400);
    let rem = secs.rem_euclid(86_400);
    let h = rem / 3600;
    let m = (rem % 3600) / 60;
    let s = rem % 60;
    // Howard Hinnant's civil_from_days algorithm (UTC).
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let d = doy - (153 * mp + 2) / 5 + 1;
    let mo = if mp < 10 { mp + 3 } else { mp - 9 };
    let yr = if mo <= 2 { y + 1 } else { y };
    format!("{yr:04}-{mo:02}-{d:02}T{h:02}:{m:02}:{s:02}Z")
}

fn trim_fraction(value: f64, precision: usize) -> String {
    let mut text = format!("{value:.digits$}", digits = precision);
    if text.contains('.') {
        while text.ends_with('0') {
            text.pop();
        }
        if text.ends_with('.') {
            text.pop();
        }
    }
    text
}

struct WebUrl<'a> {
    host: &'a str,
    path: &'a str,
}

fn parse_web_url(url: &str) -> Option<WebUrl<'_>> {
    if url.chars().any(char::is_control) {
        return None;
    }
    let (scheme, rest) = url.split_once("://")?;
    if !scheme.eq_ignore_ascii_case("http") && !scheme.eq_ignore_ascii_case("https") {
        return None;
    }

    let authority_end = rest
        .find(|ch| ch == '/' || ch == '?' || ch == '#')
        .unwrap_or(rest.len());
    let authority = &rest[..authority_end];
    let after_authority = &rest[authority_end..];

    let host_port = authority
        .rsplit_once('@')
        .map_or(authority, |(_, host)| host);
    let (host, port) = split_host_port(host_port)?;
    if !host_is_valid(host) {
        return None;
    }
    if let Some(port) = port {
        if port.is_empty()
            || !port.bytes().all(|byte| byte.is_ascii_digit())
            || port.parse::<u16>().is_err()
        {
            return None;
        }
    }

    let path_end = after_authority
        .find(|ch| ch == '?' || ch == '#')
        .unwrap_or(after_authority.len());
    Some(WebUrl {
        host,
        path: &after_authority[..path_end],
    })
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

fn host_is_valid(host: &str) -> bool {
    !host.is_empty()
        && !host.chars().any(|ch| {
            ch.is_whitespace()
                || ch.is_control()
                || matches!(
                    ch,
                    '<' | '>' | '"' | '{' | '}' | '|' | '\\' | '^' | '`' | '/' | '?' | '#' | '@'
                )
        })
}

fn with_tmp_suffix(path: &Path) -> PathBuf {
    let mut raw = path.as_os_str().to_os_string();
    raw.push(".tmp");
    PathBuf::from(raw)
}

fn atomic_replace(tmp: &Path, destination: &Path) -> io::Result<()> {
    if fs::rename(tmp, destination).is_ok() {
        return Ok(());
    }
    if destination.exists() {
        fs::remove_file(destination)?;
    }
    match fs::rename(tmp, destination) {
        Ok(()) => Ok(()),
        Err(err) => {
            let _ = fs::remove_file(tmp);
            Err(err)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    fn test_dir(name: &str) -> PathBuf {
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("../../target/test-tmp")
            .join(format!("history-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).expect("create history test directory");
        dir
    }

    fn record(id: &str) -> TransferRecord {
        TransferRecord {
            id: id.to_string(),
            direction: "sent".to_string(),
            peer: "iPhone".to_string(),
            name: "photo.jpg".to_string(),
            paths: vec!["C:\\Drop\\photo.jpg".to_string()],
            bytes: 2048,
            status: "done".to_string(),
            ..TransferRecord::default()
        }
    }

    #[test]
    fn formats_bytes_like_the_csharp_app() {
        assert_eq!(TransferRecord::format_bytes(0), "");
        assert_eq!(TransferRecord::format_bytes(512), "512 B");
        assert_eq!(TransferRecord::format_bytes(1024), "1 KB");
        assert_eq!(TransferRecord::format_bytes(1536), "1.5 KB");
        assert_eq!(TransferRecord::format_bytes(1024 * 1024), "1 MB");
        assert_eq!(TransferRecord::format_bytes(5 * 1024 * 1024 / 2), "2.5 MB");
        assert_eq!(TransferRecord::format_bytes(1024 * 1024 * 1024), "1 GB");
        assert_eq!(
            TransferRecord::format_bytes(1024 * 1024 * 1024 + 256 * 1024 * 1024),
            "1.25 GB"
        );
    }

    #[test]
    fn recognizes_web_urls() {
        assert!(TransferHistory::is_web_url("https://example.com"));
        assert!(TransferHistory::is_web_url("HTTP://example.com/a?b=c#d"));
        assert!(TransferHistory::is_web_url("https://example.com:8443/file"));
        assert!(!TransferHistory::is_web_url(""));
        assert!(!TransferHistory::is_web_url("ftp://example.com/file"));
        assert!(!TransferHistory::is_web_url("example.com/file"));
        assert!(!TransferHistory::is_web_url("https://"));
        assert!(!TransferHistory::is_web_url("https:///path"));
        assert!(!TransferHistory::is_web_url("https://exa mple.com/file"));
    }

    #[test]
    fn labels_urls_compactly() {
        assert_eq!(
            TransferHistory::short_url_label("https://example.com"),
            "example.com"
        );
        assert_eq!(
            TransferHistory::short_url_label("https://example.com/"),
            "example.com"
        );
        assert_eq!(
            TransferHistory::short_url_label("https://example.com/file?x=1"),
            "example.com/file"
        );
        assert_eq!(
            TransferHistory::short_url_label("https://example.com/file#top"),
            "example.com/file"
        );
        assert_eq!(
            TransferHistory::short_url_label("https://example.com:8443/file"),
            "example.com/file"
        );
        assert_eq!(
            TransferHistory::short_url_label("not a url"),
            "not a url"
        );

        let long = format!("https://example.com/{}", "a".repeat(40));
        assert_eq!(
            TransferHistory::short_url_label(&long),
            format!("example.com/{}…", "a".repeat(27))
        );
    }

    #[test]
    fn record_helpers_describe_the_transfer() {
        let mut sent = record("abc1234567");
        assert_eq!(sent.primary_path(), "C:\\Drop\\photo.jpg");
        assert!(sent.is_sent());
        assert!(!sent.is_received());
        assert!(!sent.is_link());
        assert!(!sent.failed());

        sent.status = "cancelled".to_string();
        assert!(sent.failed());

        sent.status = "done".to_string();
        sent.url = "https://example.com/x".to_string();
        assert!(sent.is_link());
        assert_eq!(sent.primary_path(), "C:\\Drop\\photo.jpg");

        let empty = TransferRecord::default();
        assert_eq!(empty.primary_path(), "");
        assert_eq!(empty.id.chars().count(), 10);
        assert_eq!(empty.direction, "received");
        assert_eq!(empty.status, "done");
    }

    #[test]
    fn saves_at_most_max_entries_and_round_trips() {
        let dir = test_dir("truncation");
        let path = dir.join("history.json");

        let items: Vec<TransferRecord> = (0..250)
            .map(|index| {
                let mut item = record(&format!("id{index:03}"));
                item.name = format!("file{index}.bin");
                item
            })
            .collect();
        TransferHistory::save(&path, &items).unwrap();
        assert!(!with_tmp_suffix(&path).exists());

        let loaded = TransferHistory::load(&path);
        assert_eq!(loaded.len(), TransferHistory::MAX_ENTRIES);
        assert_eq!(loaded[0].id, "id000");
        assert_eq!(loaded[199].id, "id199");

        // Saving again over the existing file must succeed.
        TransferHistory::save(&path, &loaded[..2]).unwrap();
        assert_eq!(TransferHistory::load(&path).len(), 2);
    }

    #[test]
    fn persistence_preserves_all_fields() {
        let dir = test_dir("round-trip");
        let path = dir.join("history.json");
        let when = "2024-05-01T12:30:00Z".to_string();
        let item = TransferRecord {
            id: "roundtrip1".to_string(),
            direction: "received".to_string(),
            peer: "MacBook".to_string(),
            name: "IMG_0001.HEIC".to_string(),
            paths: vec!["C:\\Drop\\IMG_0001.HEIC".to_string()],
            url: String::new(),
            bytes: 4_194_304,
            status: "failed".to_string(),
            error: "connection reset".to_string(),
            live_photo: true,
            when,
        };

        TransferHistory::save(&path, std::slice::from_ref(&item)).unwrap();
        let loaded = TransferHistory::load(&path);
        assert_eq!(loaded, vec![item]);
    }

    #[test]
    fn handles_missing_corrupt_and_csharp_history_files() {
        let dir = test_dir("fallback");
        assert!(TransferHistory::load(&dir.join("missing.json")).is_empty());

        let broken = dir.join("broken.json");
        fs::write(&broken, "not json").unwrap();
        assert!(TransferHistory::load(&broken).is_empty());

        // The C# app writes DateTime without an offset.
        let csharp = dir.join("csharp.json");
        fs::write(
            &csharp,
            r#"[{"Id":"abc","Direction":"received","When":"2024-05-01T12:30:00.1234567"}]"#,
        )
        .unwrap();
        let loaded = TransferHistory::load(&csharp);
        assert_eq!(loaded.len(), 1);
        assert_eq!(loaded[0].id, "abc");
        assert!(loaded[0].when.starts_with("2024-05-01"));
    }
}
