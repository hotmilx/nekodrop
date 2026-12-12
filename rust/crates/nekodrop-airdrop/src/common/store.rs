// SPDX-License-Identifier: GPL-2.0-only
//! Creating received files without clobbering anything, and marking them as
//! coming from the Internet zone.
use super::names::{casefold, numbered, safe_name, split_ext, MAX_NAME_ATTEMPTS};
use std::fs::{File, OpenOptions};
use std::io::{self, Write};
use std::path::Path;

/// Zone 3 is "Internet": Windows then treats the file like a browser download.
const ZONE_MARK: &[u8] = b"[ZoneTransfer]\r\nZoneId=3\r\n";

/// Create dest/name atomically, numbering it past any file that exists.
pub fn open_new(dest: &Path, name: &str) -> io::Result<(String, File)> {
    for i in 0..MAX_NAME_ATTEMPTS {
        let cand = numbered(name, i);
        match OpenOptions::new().write(true).create_new(true).open(dest.join(&cand)) {
            Ok(f) => return Ok((cand, f)),
            Err(e) if e.kind() == io::ErrorKind::AlreadyExists => continue,
            Err(e) => return Err(e),
        }
    }
    Err(io::Error::new(io::ErrorKind::AlreadyExists, name.to_string()))
}

/// The first number under which no file in dest has this stem, whatever its
/// extension; 0 stands for the bare stem.
pub fn free_number(dest: &Path, stem: &str) -> io::Result<u32> {
    let taken: std::collections::HashSet<String> = std::fs::read_dir(dest)?
        .filter_map(|e| e.ok())
        .map(|e| casefold(split_ext(&e.file_name().to_string_lossy()).0))
        .collect();
    (0..MAX_NAME_ATTEMPTS)
        .find(|&n| !taken.contains(&casefold(&numbered(stem, n))))
        .ok_or_else(|| io::Error::new(io::ErrorKind::AlreadyExists, stem.to_string()))
}

/// Tag a stored file as untrusted. Only NTFS has the stream this lives in.
pub fn mark_as_downloaded(path: &Path) {
    #[cfg(windows)]
    {
        let mut stream = path.as_os_str().to_owned();
        stream.push(":Zone.Identifier");
        if let Ok(mut f) = File::create(stream) {
            let _ = f.write_all(ZONE_MARK);
        }
    }
    #[cfg(not(windows))]
    let _ = (path, ZONE_MARK);
}

/// A character that would break a stored shortcut into more keys.
pub fn link_breaking(url: &str) -> bool {
    url.chars().any(|c| (c as u32) <= 0x20 || (0x7f..=0x9f).contains(&(c as u32)))
}

/// Write a received URL as an inert .url shortcut; returns the stored name.
pub fn store_link(url: &str, dest: &Path) -> io::Result<String> {
    let rest = url.split_once("://").map(|x| x.1).unwrap_or(url);
    let (netloc, path) = match rest.find(['/', '?', '#']) {
        Some(i) => (&rest[..i], &rest[i..]),
        None => (rest, ""),
    };
    let path = path.split(['?', '#']).next().unwrap_or("");
    let last = path.trim_end_matches('/').rsplit('/').next().unwrap_or("");
    let stem: Vec<&str> = [netloc, last].into_iter().filter(|p| !p.is_empty()).collect();
    let wanted = safe_name(&stem.join("-"), "link") + ".url";
    let (name, mut f) = open_new(dest, &wanted)?;
    f.write_all(format!("[InternetShortcut]\r\nURL={url}\r\n").as_bytes())?;
    drop(f);
    mark_as_downloaded(&dest.join(&name));
    Ok(name)
}
