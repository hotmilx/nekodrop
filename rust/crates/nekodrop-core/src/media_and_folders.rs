// SPDX-License-Identifier: GPL-2.0-only
//! Media classification, receive folder routing, quick-mode selection state machine,
//! Mark-of-the-Web download tagging, file timestamp preservation, received text
//! extraction, and preflight send validation.
//!
//! Mirrors:
//! - `app/NekoDrop.Core/Settings/MediaTypes.cs`
//! - `app/NekoDrop.Core/Settings/ReceiveFolders.cs`
//! - `app/NekoDrop.Core/Settings/QuickModeSelection.cs`
//! - `app/NekoDrop.Core/Transfers/DownloadMarker.cs`
//! - `app/NekoDrop.Core/Transfers/FileTimestamps.cs`
//! - `app/NekoDrop.Core/Transfers/ReceivedText.cs`
//! - `app/NekoDrop.Core/Transfers/SendRules.cs`

use crate::history::TransferHistory;
use crate::transfers::{is_sendable_url, sanitize_incoming_name};
use serde_json::{Map, Value};
use std::collections::{HashMap, HashSet};
use std::env;
use std::ffi::OsString;
use std::fs::{self, File};
use std::future::Future;
use std::io::{self, Read, Seek, SeekFrom};
use std::path::{Component, Path, PathBuf};
use std::pin::Pin;
use std::sync::{Arc, Mutex};
use std::time::{Duration, SystemTime, UNIX_EPOCH};
use tokio::sync::oneshot;

// ---------------------------------------------------------------------------
// MediaTypes & ThemeFormat (MediaTypes.cs)
// ---------------------------------------------------------------------------

/// Shared theme package format limits used by StoreCatalog and Theme.
pub struct ThemeFormat;

impl ThemeFormat {
    pub const MAX_ZIP_PACK_BYTES: usize = 16 * 1024 * 1024;
    pub const FILE_EXTENSION: &'static str = ".nekotheme";
    pub const ALT_FILE_EXTENSION: &'static str = ".nekotheme.json";
}

/// High-level media category for folder routing and UI classification.
#[derive(Debug, Clone, Copy, PartialEq, Eq, Hash)]
pub enum MediaCategory {
    Image,
    Video,
    Audio,
    Archive,
    Document,
    Other,
}

impl MediaCategory {
    pub fn default_subfolder(self) -> &'static str {
        match self {
            Self::Image => "Images",
            Self::Video => "Videos",
            Self::Audio => "Audio",
            Self::Archive => "Archives",
            Self::Document => "Documents",
            Self::Other => "Other",
        }
    }
}

/// Pure headless file-extension and folder-boundary checks shared across engines and UI.
pub struct MediaTypes;

impl MediaTypes {
    const IMAGE_EXTS: &'static [&'static str] = &[
        "png", "jpg", "jpeg", "gif", "bmp", "tif", "tiff", "heic", "heif", "webp",
    ];
    const TOAST_HERO_EXTS: &'static [&'static str] = &["png", "jpg", "jpeg", "gif", "bmp"];
    const HEIC_EXTS: &'static [&'static str] = &["heic", "heif"];
    const MOTION_EXTS: &'static [&'static str] = &["mov", "mp4"];
    const VIDEO_EXTS: &'static [&'static str] = &["mov", "mp4", "m4v", "mkv", "avi", "webm", "wmv"];
    const AUDIO_EXTS: &'static [&'static str] = &["mp3", "m4a", "aac", "wav", "flac", "ogg", "opus"];
    const ARCHIVE_EXTS: &'static [&'static str] = &[
        "zip", "7z", "rar", "tar", "gz", "tgz", "bz2", "xz", "zst",
    ];
    const DOCUMENT_EXTS: &'static [&'static str] = &[
        "pdf",
        "doc",
        "docx",
        "xls",
        "xlsx",
        "ppt",
        "pptx",
        "txt",
        "md",
        "rtf",
        "csv",
        "notesairdropdocument",
    ];

    fn ext_in(path: &Path, list: &[&str]) -> bool {
        let Some(ext) = path.extension().and_then(|e| e.to_str()) else {
            return false;
        };
        list.iter().any(|candidate| ext.eq_ignore_ascii_case(candidate))
    }

    pub fn is_image(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::IMAGE_EXTS)
    }

    pub fn is_toast_previewable(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::TOAST_HERO_EXTS)
    }

    pub fn is_heic(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::HEIC_EXTS)
    }

    pub fn is_motion(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::MOTION_EXTS)
    }

    pub fn is_video(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::VIDEO_EXTS)
    }

    pub fn is_audio(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::AUDIO_EXTS)
    }

    pub fn is_archive(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::ARCHIVE_EXTS)
    }

    pub fn is_document(path: impl AsRef<Path>) -> bool {
        Self::ext_in(path.as_ref(), Self::DOCUMENT_EXTS)
    }

    /// True when `first` and `second` form an Apple Live Photo pair:
    /// same parent directory, same file stem (case-insensitive), one still image
    /// and one `.mov`/`.mp4` motion clip.
    pub fn is_live_photo_pair(first: impl AsRef<Path>, second: impl AsRef<Path>) -> bool {
        let a = first.as_ref();
        let b = second.as_ref();
        if a.parent() != b.parent() {
            return false;
        }
        let (Some(sa), Some(sb)) = (
            a.file_stem().and_then(|s| s.to_str()),
            b.file_stem().and_then(|s| s.to_str()),
        ) else {
            return false;
        };
        if !sa.eq_ignore_ascii_case(sb) {
            return false;
        }
        (Self::is_image(a) && Self::is_motion(b)) || (Self::is_motion(a) && Self::is_image(b))
    }

    pub fn classify(path: impl AsRef<Path>) -> MediaCategory {
        let p = path.as_ref();
        if Self::is_image(p) {
            MediaCategory::Image
        } else if Self::is_video(p) {
            MediaCategory::Video
        } else if Self::is_audio(p) {
            MediaCategory::Audio
        } else if Self::is_archive(p) {
            MediaCategory::Archive
        } else if Self::is_document(p) {
            MediaCategory::Document
        } else {
            MediaCategory::Other
        }
    }

    /// Security boundary for `nekodrop:` protocol actions and MOTW tagging:
    /// ensures `file` resolves strictly inside `folder` (case-insensitive on
    /// Windows, resolving symlinks and `..` components).
    pub fn is_inside_folder(file: impl AsRef<Path>, folder: impl AsRef<Path>) -> bool {
        let root = resolve_path(folder.as_ref());
        let full = resolve_path(file.as_ref());
        #[cfg(windows)]
        {
            let root_str = root.to_string_lossy().to_lowercase();
            let root_trimmed = root_str.trim_end_matches(['\\', '/']);
            let full_str = full.to_string_lossy().to_lowercase();
            if root_trimmed.is_empty() {
                return false;
            }
            let prefix = format!("{root_trimmed}\\");
            full_str.starts_with(&prefix)
        }
        #[cfg(not(windows))]
        {
            full != root && full.starts_with(&root)
        }
    }
}

fn resolve_path(path: &Path) -> PathBuf {
    if let Ok(canonical) = fs::canonicalize(path) {
        return normalize_lexical(&strip_verbatim(&canonical));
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
            return normalize_lexical(&resolved);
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
    normalize_lexical(&absolute)
}

fn normalize_lexical(path: &Path) -> PathBuf {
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
            return PathBuf::from(format!(r"\\{rest}"));
        }
        if let Some(rest) = text.strip_prefix(r"\\?\") {
            return PathBuf::from(rest);
        }
    }
    path.to_path_buf()
}

// ---------------------------------------------------------------------------
// ReceiveFolders (ReceiveFolders.cs + per-device / per-category routing)
// ---------------------------------------------------------------------------

/// Default receive folder resolution matching `ReceiveFolders.cs`.
pub struct ReceiveFolders;

impl ReceiveFolders {
    /// Legacy default (`%USERPROFILE%\Downloads\nekodrop`).
    pub fn legacy_default() -> PathBuf {
        env::var_os("USERPROFILE")
            .or_else(|| env::var_os("HOME"))
            .map(|base| PathBuf::from(base).join("Downloads").join("nekodrop"))
            .unwrap_or_else(|| PathBuf::from("Downloads").join("nekodrop"))
    }

    /// Current default receive folder: follows the Windows Known Folder
    /// `FOLDERID_Downloads` (even if redirected and not yet created), falling
    /// back to [`Self::legacy_default`].
    pub fn default_folder() -> PathBuf {
        #[cfg(windows)]
        {
            if let Some(downloads) = windows_downloads_known_folder() {
                return downloads.join("nekodrop");
            }
        }
        Self::legacy_default()
    }

    /// Resolves the effective receive folder given an optional persisted
    /// `SaveFolder` / `CustomSaveFolder`. When unset, blank, or equal to the
    /// legacy default, follows [`Self::default_folder`].
    pub fn resolve_effective(custom_save_folder: Option<&str>) -> PathBuf {
        match custom_save_folder.map(str::trim).filter(|s| !s.is_empty()) {
            None => Self::default_folder(),
            Some(chosen) => {
                let legacy = Self::legacy_default();
                if same_folder_path(Path::new(chosen), &legacy) {
                    Self::default_folder()
                } else {
                    PathBuf::from(chosen)
                }
            }
        }
    }
}

fn same_folder_path(a: &Path, b: &Path) -> bool {
    let norm = |p: &Path| {
        let s = p
            .to_string_lossy()
            .replace('/', "\\")
            .trim_end_matches('\\')
            .to_string();
        #[cfg(windows)]
        {
            s.to_lowercase()
        }
        #[cfg(not(windows))]
        {
            s
        }
    };
    norm(a) == norm(b)
}

/// Optional per-device / per-category receive folder router built on top of
/// [`ReceiveFolders`].
#[derive(Debug, Clone, Default)]
pub struct ReceiveFolderRouter {
    /// Fallback root folder; when empty, falls back to [`ReceiveFolders::default_folder`].
    pub base_folder: PathBuf,
    /// Explicit per-device folder overrides (matched case-insensitively).
    pub per_device: HashMap<String, PathBuf>,
    /// Explicit per-media-category folder overrides.
    pub per_category: HashMap<MediaCategory, PathBuf>,
    /// When true and no explicit device override exists, nest under `<root>/<sanitized_device>`.
    pub group_by_device: bool,
    /// When true and no explicit category override exists, nest under `<root>/<category>`.
    pub group_by_category: bool,
}

impl ReceiveFolderRouter {
    pub fn new(base_folder: impl Into<PathBuf>) -> Self {
        Self {
            base_folder: base_folder.into(),
            ..Self::default()
        }
    }

    pub fn set_device_folder(&mut self, device_name: &str, folder: impl Into<PathBuf>) {
        self.per_device
            .insert(device_name.trim().to_lowercase(), folder.into());
    }

    pub fn set_category_folder(&mut self, category: MediaCategory, folder: impl Into<PathBuf>) {
        self.per_category.insert(category, folder.into());
    }

    /// Resolves the target directory for an incoming file from an optional sender device.
    ///
    /// Priority:
    /// 1. Explicit `per_device` folder override
    /// 2. Explicit `per_category` folder override
    /// 3. Fallback `base_folder` (or [`ReceiveFolders::default_folder`] if unset),
    ///    optionally nested by sanitized device name and/or media category.
    pub fn resolve_for(&self, file_name: &str, device_name: Option<&str>) -> PathBuf {
        let category = MediaTypes::classify(file_name);

        if let Some(dev) = device_name.map(str::trim).filter(|s| !s.is_empty()) {
            if let Some(explicit) = self.per_device.get(&dev.to_lowercase()) {
                return explicit.clone();
            }
        }

        if let Some(explicit) = self.per_category.get(&category) {
            return explicit.clone();
        }

        let mut target = if self.base_folder.as_os_str().is_empty() {
            ReceiveFolders::default_folder()
        } else {
            self.base_folder.clone()
        };

        if self.group_by_device {
            if let Some(dev) = device_name.map(str::trim).filter(|s| !s.is_empty()) {
                let safe_dev = sanitize_incoming_name(dev);
                target = target.join(safe_dev);
            }
        }
        if self.group_by_category {
            target = target.join(category.default_subfolder());
        }
        target
    }
}

#[cfg(windows)]
fn windows_downloads_known_folder() -> Option<PathBuf> {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;
    use windows_sys::Win32::System::Registry::{
        RegCloseKey, RegOpenKeyExW, RegQueryValueExW, HKEY, HKEY_CURRENT_USER, KEY_READ,
        REG_EXPAND_SZ, REG_SZ,
    };

    // Read HKCU\Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders
    // value `{374DE290-123F-4565-9164-39C4925E467B}` (FOLDERID_Downloads) without statically
    // linking shell32.dll / ole32.dll so headless/service processes stay free of user32.dll.
    fn to_wide(s: &str) -> Vec<u16> {
        OsStr::new(s).encode_wide().chain(Some(0)).collect()
    }

    let subkey = to_wide(r"Software\Microsoft\Windows\CurrentVersion\Explorer\User Shell Folders");
    let value_name = to_wide("{374DE290-123F-4565-9164-39C4925E467B}");
    let mut hkey: HKEY = ptr::null_mut();
    let status = unsafe {
        RegOpenKeyExW(
            HKEY_CURRENT_USER,
            subkey.as_ptr(),
            0,
            KEY_READ,
            &mut hkey,
        )
    };
    if status != 0 {
        return None;
    }
    struct KeyGuard(HKEY);
    impl Drop for KeyGuard {
        fn drop(&mut self) {
            unsafe {
                RegCloseKey(self.0);
            }
        }
    }
    let _guard = KeyGuard(hkey);

    let mut reg_type = 0u32;
    let mut size = 0u32;
    let status = unsafe {
        RegQueryValueExW(
            hkey,
            value_name.as_ptr(),
            ptr::null(),
            &mut reg_type,
            ptr::null_mut(),
            &mut size,
        )
    };
    if status != 0 || size == 0 || (reg_type != REG_SZ && reg_type != REG_EXPAND_SZ) {
        return None;
    }
    let mut buf = vec![0u8; size as usize];
    let status = unsafe {
        RegQueryValueExW(
            hkey,
            value_name.as_ptr(),
            ptr::null(),
            &mut reg_type,
            buf.as_mut_ptr(),
            &mut size,
        )
    };
    if status != 0 {
        return None;
    }
    let byte_len = (size as usize).min(buf.len()) & !1;
    let u16s: Vec<u16> = buf[..byte_len]
        .chunks_exact(2)
        .map(|c| u16::from_le_bytes([c[0], c[1]]))
        .collect();
    let end = u16s.iter().position(|&c| c == 0).unwrap_or(u16s.len());
    let raw = String::from_utf16_lossy(&u16s[..end]);
    let trimmed = raw.trim();
    if trimmed.is_empty() {
        return None;
    }
    let expanded = expand_percent_env_vars(trimmed);
    if expanded.trim().is_empty() {
        None
    } else {
        Some(PathBuf::from(expanded))
    }
}

#[cfg(windows)]
fn expand_percent_env_vars(input: &str) -> String {
    let mut out = String::with_capacity(input.len());
    let mut rest = input;
    while let Some(start) = rest.find('%') {
        out.push_str(&rest[..start]);
        let after = &rest[start + 1..];
        if let Some(end) = after.find('%') {
            let var_name = &after[..end];
            if !var_name.is_empty() {
                if let Ok(val) = std::env::var(var_name) {
                    out.push_str(&val);
                } else {
                    out.push('%');
                    out.push_str(var_name);
                    out.push('%');
                }
            } else {
                out.push('%');
            }
            rest = &after[end + 1..];
        } else {
            out.push_str(&rest[start..]);
            rest = "";
            break;
        }
    }
    out.push_str(rest);
    out
}

// ---------------------------------------------------------------------------
// QuickModeSelection (QuickModeSelection.cs)
// ---------------------------------------------------------------------------

pub type SendModeFn =
    Arc<dyn Fn(String) -> Pin<Box<dyn Future<Output = bool> + Send>> + Send + Sync>;
pub type RequestStatusFn = Arc<dyn Fn() + Send + Sync>;
pub type ChangedCallback = Arc<dyn Fn() + Send + Sync>;

struct QuickModeInner {
    requested: Option<String>,
    error_key: Option<String>,
    sent: Option<String>,
    unconfirmed: Option<String>,
    receipt: Option<oneshot::Sender<bool>>,
    session: u64,
    running: bool,
    on_changed: Vec<ChangedCallback>,
}

/// Tracks quick-menu mode intent until a service snapshot confirms the setting.
///
/// Mirrors `app/NekoDrop.Core/Settings/QuickModeSelection.cs`:
/// - Rapid edits coalesce so intermediate modes are skipped once the in-flight
///   acknowledgement completes.
/// - Snapshots arriving before a write completes do not prematurely confirm it.
/// - Disconnect invalidates the session so stale in-flight completions are ignored.
#[derive(Clone)]
pub struct QuickModeSelection {
    inner: Arc<Mutex<QuickModeInner>>,
    send: SendModeFn,
    request_status: RequestStatusFn,
    confirm_timeout: Duration,
}

impl QuickModeSelection {
    pub const DEFAULT_CONFIRM_TIMEOUT: Duration = Duration::from_secs(5);

    pub fn new(send: SendModeFn, request_status: RequestStatusFn) -> Self {
        Self::with_timeout(send, request_status, Self::DEFAULT_CONFIRM_TIMEOUT)
    }

    pub fn with_timeout(
        send: SendModeFn,
        request_status: RequestStatusFn,
        confirm_timeout: Duration,
    ) -> Self {
        Self {
            inner: Arc::new(Mutex::new(QuickModeInner {
                requested: None,
                error_key: None,
                sent: None,
                unconfirmed: None,
                receipt: None,
                session: 0,
                running: false,
                on_changed: Vec::new(),
            })),
            send,
            request_status,
            confirm_timeout,
        }
    }

    pub fn requested(&self) -> Option<String> {
        self.inner.lock().unwrap().requested.clone()
    }

    pub fn error_key(&self) -> Option<String> {
        self.inner.lock().unwrap().error_key.clone()
    }

    pub fn on_changed(&self, callback: ChangedCallback) {
        self.inner.lock().unwrap().on_changed.push(callback);
    }

    fn notify_changed(&self) {
        let callbacks = self.inner.lock().unwrap().on_changed.clone();
        for cb in callbacks {
            cb();
        }
    }

    /// Requests a new mode. Starts the background apply loop if not already running.
    pub fn select(&self, mode: impl Into<String>) {
        let mode = mode.into();
        let spawn_session = {
            let mut st = self.inner.lock().unwrap();
            st.requested = Some(mode);
            st.error_key = None;
            st.unconfirmed = None;
            if st.running {
                None
            } else {
                st.running = true;
                Some(st.session)
            }
        };
        self.notify_changed();

        if let Some(session) = spawn_session {
            let this = self.clone();
            tokio::spawn(async move {
                this.apply(session).await;
            });
        }
    }

    /// Records a mode observed in a live service status snapshot.
    pub fn observe(&self, mode: &str) {
        let changed = {
            let mut st = self.inner.lock().unwrap();
            if st.sent.as_deref() == Some(mode) {
                if let Some(tx) = st.receipt.take() {
                    let _ = tx.send(true);
                }
            }
            if st.unconfirmed.as_deref() == Some(mode) {
                st.error_key = None;
                st.unconfirmed = None;
                true
            } else {
                false
            }
        };
        if changed {
            self.notify_changed();
        }
    }

    /// Invalidates any in-flight write on IPC disconnect.
    pub fn disconnected(&self) {
        {
            let mut st = self.inner.lock().unwrap();
            st.session = st.session.wrapping_add(1);
            st.running = false;
            if let Some(tx) = st.receipt.take() {
                let _ = tx.send(false);
            }
            st.sent = None;
            st.unconfirmed = None;
            st.error_key = if st.requested.is_some() {
                Some("mode.notSent".to_string())
            } else {
                None
            };
            st.requested = None;
        }
        self.notify_changed();
    }

    async fn apply(&self, session: u64) {
        loop {
            let target = {
                let mut st = self.inner.lock().unwrap();
                if st.session != session {
                    return;
                }
                match st.requested.clone() {
                    Some(t) => t,
                    None => {
                        st.running = false;
                        return;
                    }
                }
            };

            let written = (self.send)(target.clone()).await;

            let mut error: Option<&'static str> = None;
            let receipt_rx = {
                let mut st = self.inner.lock().unwrap();
                if st.session != session {
                    return;
                }
                if !written {
                    error = Some("mode.notSent");
                    None
                } else {
                    let (tx, rx) = oneshot::channel();
                    st.sent = Some(target.clone());
                    st.receipt = Some(tx);
                    Some(rx)
                }
            };

            if let Some(rx) = receipt_rx {
                // Ask on the same pipe for a fresh status snapshot even if an
                // automatic broadcast already arrived before the write completed.
                (self.request_status)();
                match tokio::time::timeout(self.confirm_timeout, rx).await {
                    Ok(Ok(_confirmed)) => {}
                    Ok(Err(_closed)) => {}
                    Err(_elapsed) => {
                        error = Some("mode.notConfirmed");
                    }
                }
            }

            let should_notify = {
                let mut st = self.inner.lock().unwrap();
                if st.session != session {
                    return;
                }
                st.sent = None;
                st.receipt = None;
                if st.requested.as_deref() != Some(target.as_str()) {
                    // A newer selection arrived while waiting; loop to send it.
                    continue;
                }
                st.requested = None;
                st.error_key = error.map(str::to_string);
                st.unconfirmed = if error == Some("mode.notConfirmed") {
                    Some(target)
                } else {
                    None
                };
                true
            };

            if should_notify {
                self.notify_changed();
            }
        }
    }
}

// ---------------------------------------------------------------------------
// ReceivedText (ReceivedText.cs + URL/text classification & safe .txt naming)
// ---------------------------------------------------------------------------

/// Maximum cumulative byte budget for reading a batch of received text/note files.
pub const MAX_RECEIVED_TEXT_BYTES: usize = 8 * 1024 * 1024;

/// Classification of received plain text payload.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum ReceivedTextKind {
    Url(String),
    Text(String),
}

/// Pure text / Apple Notes extraction and classification helpers matching `ReceivedText.cs`.
pub struct ReceivedText;

impl ReceivedText {
    /// Classifies received text as either a single sendable web URL or plain text.
    /// Returns `None` when the text is empty or whitespace-only.
    pub fn classify(raw: &str) -> Option<ReceivedTextKind> {
        let trimmed = raw.trim();
        if trimmed.is_empty() {
            return None;
        }
        if is_sendable_url(trimmed) {
            Some(ReceivedTextKind::Url(trimmed.to_string()))
        } else {
            Some(ReceivedTextKind::Text(raw.to_string()))
        }
    }

    /// Generates a safe `.txt` filename from received text (first non-empty line,
    /// falling back to `fallback_stem` or `"note"`).
    pub fn safe_txt_name(text: &str, fallback_stem: &str) -> String {
        let first_line = text
            .lines()
            .map(str::trim)
            .find(|line| !line.is_empty())
            .unwrap_or("");
        let seed = if first_line.is_empty() {
            let fb = fallback_stem.trim();
            if fb.is_empty() { "note" } else { fb }
        } else {
            first_line
        };
        let clipped: String = seed
            .chars()
            .take(64)
            .map(|ch| if ch == '/' || ch == '\\' { '_' } else { ch })
            .collect();
        let mut sanitized = sanitize_incoming_name(&clipped);
        if sanitized.len() >= 4 && sanitized[sanitized.len() - 4..].eq_ignore_ascii_case(".txt") {
            return sanitized;
        }
        sanitized.push_str(".txt");
        sanitized
    }

    /// Reads a batch of `.txt` / `.notesairdropdocument` files (up to
    /// [`MAX_RECEIVED_TEXT_BYTES`] total), returning `None` if any file is not a
    /// supported regular text/note file, is empty, contains NUL bytes, or fails to decode.
    pub fn try_read_batch<P: AsRef<Path>>(paths: &[P]) -> Option<String> {
        let mut contents = Vec::new();
        let mut remaining = MAX_RECEIVED_TEXT_BYTES;
        for path in paths {
            let text = Self::try_read_file(path.as_ref(), &mut remaining)?;
            contents.push(text);
        }
        if contents.is_empty() {
            return None;
        }
        #[cfg(windows)]
        let sep = "\r\n\r\n";
        #[cfg(not(windows))]
        let sep = "\n\n";
        Some(contents.join(sep))
    }

    fn try_read_file(path: &Path, remaining_bytes: &mut usize) -> Option<String> {
        let ext = path.extension().and_then(|e| e.to_str())?;
        let is_note = ext.eq_ignore_ascii_case("notesairdropdocument");
        if !is_note && !ext.eq_ignore_ascii_case("txt") {
            return None;
        }

        let meta = fs::symlink_metadata(path).ok()?;
        if meta.is_dir() || is_reparse_point(&meta) {
            return None;
        }

        let len = usize::try_from(meta.len()).ok()?;
        if len == 0 || len > *remaining_bytes {
            return None;
        }

        let bytes = fs::read(path).ok()?;
        if bytes.is_empty() || bytes.len() > *remaining_bytes {
            return None;
        }

        let text = if is_note {
            Self::read_note_text(&bytes)?
        } else {
            decode_text_with_bom(&bytes)?
        };

        if text.is_empty() || text.contains('\0') {
            return None;
        }
        *remaining_bytes -= bytes.len();
        Some(text)
    }

    /// Extracts UTF-8 note text from an Apple `.notesairdropdocument` protobuf payload:
    /// unwraps four nested field-1 messages, reads field-2 UTF-8 text, and strips `\u{FFFC}`.
    pub fn read_note_text(document: &[u8]) -> Option<String> {
        let mut body = document;
        for _ in 0..4 {
            body = read_protobuf_bytes_field(body, 1)?;
        }
        let text_bytes = read_protobuf_bytes_field(body, 2)?;
        let text = std::str::from_utf8(text_bytes).ok()?;
        Some(text.replace('\u{FFFC}', ""))
    }
}

fn decode_text_with_bom(bytes: &[u8]) -> Option<String> {
    if let Some(rest) = bytes.strip_prefix(&[0xEF, 0xBB, 0xBF]) {
        return std::str::from_utf8(rest).ok().map(str::to_string);
    }
    if let Some(rest) = bytes.strip_prefix(&[0xFF, 0xFE]) {
        if rest.len() % 2 != 0 {
            return None;
        }
        let units: Vec<u16> = rest
            .chunks_exact(2)
            .map(|c| u16::from_le_bytes([c[0], c[1]]))
            .collect();
        return String::from_utf16(&units).ok();
    }
    if let Some(rest) = bytes.strip_prefix(&[0xFE, 0xFF]) {
        if rest.len() % 2 != 0 {
            return None;
        }
        let units: Vec<u16> = rest
            .chunks_exact(2)
            .map(|c| u16::from_be_bytes([c[0], c[1]]))
            .collect();
        return String::from_utf16(&units).ok();
    }
    std::str::from_utf8(bytes).ok().map(str::to_string)
}

fn read_protobuf_bytes_field<'a>(mut message: &'a [u8], field_number: u32) -> Option<&'a [u8]> {
    let mut found: Option<&'a [u8]> = None;
    while !message.is_empty() {
        let tag = read_varint(&mut message)?;
        if tag < 8 || tag > u32::MAX as u64 {
            return None;
        }
        match tag & 7 {
            0 => {
                read_varint(&mut message)?;
            }
            1 => {
                if message.len() < 8 {
                    return None;
                }
                message = &message[8..];
            }
            2 => {
                let len = usize::try_from(read_varint(&mut message)?).ok()?;
                if len > message.len() {
                    return None;
                }
                let payload = &message[..len];
                message = &message[len..];
                if (tag >> 3) as u32 == field_number {
                    found = Some(payload);
                }
            }
            5 => {
                if message.len() < 4 {
                    return None;
                }
                message = &message[4..];
            }
            _ => return None,
        }
    }
    found
}

fn read_varint(bytes: &mut &[u8]) -> Option<u64> {
    let mut value = 0u64;
    let mut shift = 0u32;
    while shift <= 63 && !bytes.is_empty() {
        let next = bytes[0];
        *bytes = &bytes[1..];
        if shift == 63 && next > 1 {
            return None;
        }
        value |= ((next & 0x7F) as u64) << shift;
        if (next & 0x80) == 0 {
            return Some(value);
        }
        shift += 7;
    }
    None
}

// ---------------------------------------------------------------------------
// SendRules (SendRules.cs)
// ---------------------------------------------------------------------------

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum SendProblemKind {
    Folder,
    Missing,
    NotRegular,
    Unreadable,
    SameName,
    TooManyAttachments,
    TooLarge,
}

/// One file-type validation failure with localization keys matching `SendRules.cs`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct SendProblem {
    pub kind: SendProblemKind,
    pub name: String,
    pub title_key: &'static str,
    pub lead_key: &'static str,
    pub body_key: &'static str,
}

/// Optional validation limits for [`SendRules::check_with_limits`].
#[derive(Debug, Clone, Copy, Default)]
pub struct SendCheckOptions {
    pub max_attachments: Option<usize>,
    pub max_file_bytes: Option<u64>,
    pub reject_symlinks: bool,
}

/// Preflight send validation matching `app/NekoDrop.Core/Transfers/SendRules.cs`.
pub struct SendRules;

impl SendRules {
    pub fn is_sendable_url(value: &str) -> bool {
        is_sendable_url(value)
    }

    /// Display name for a staged file path or URL, matching `SendRules.Name`.
    pub fn name(path: &str) -> String {
        if path.is_empty() {
            return String::new();
        }
        if Self::is_sendable_url(path) {
            return TransferHistory::short_url_label(path);
        }
        let trimmed = trim_trailing_separators_preserving_root(path);
        match trimmed.rsplit(['\\', '/']).next() {
            Some(leaf) if !leaf.is_empty() => leaf.to_string(),
            _ => path.to_string(),
        }
    }

    /// First reason the selected paths cannot be sent, or `None` when all are
    /// regular files or sendable web URLs.
    pub fn check<S: AsRef<str>>(paths: &[S]) -> Option<SendProblem> {
        Self::check_with_limits(paths, SendCheckOptions::default())
    }

    /// Same as [`Self::check`], with optional attachment count, symlink, and
    /// per-file size limits.
    pub fn check_with_limits<S: AsRef<str>>(
        paths: &[S],
        options: SendCheckOptions,
    ) -> Option<SendProblem> {
        if paths.is_empty() {
            return None;
        }
        if let Some(max) = options.max_attachments {
            if paths.len() > max {
                return Some(SendProblem {
                    kind: SendProblemKind::TooManyAttachments,
                    name: paths.len().to_string(),
                    title_key: "send.fileTitle",
                    lead_key: "send.tooManyLead",
                    body_key: "send.tooManyBody",
                });
            }
        }

        let mut regular = Vec::with_capacity(paths.len());
        for raw in paths {
            let path = raw.as_ref();
            if Self::is_sendable_url(path) {
                continue;
            }
            if Self::is_device_path(path) {
                return Some(Self::not_regular_problem(path));
            }
            let p = Path::new(path);
            if options.reject_symlinks {
                if let Ok(sym) = fs::symlink_metadata(p) {
                    if is_reparse_point(&sym) {
                        return Some(Self::not_regular_problem(path));
                    }
                }
            }
            match fs::metadata(p) {
                Ok(meta) => {
                    if meta.is_dir() {
                        return Some(Self::folder_problem(path));
                    }
                    if !meta.is_file() {
                        return Some(Self::not_regular_problem(path));
                    }
                    if let Some(max_bytes) = options.max_file_bytes {
                        if meta.len() > max_bytes {
                            return Some(SendProblem {
                                kind: SendProblemKind::TooLarge,
                                name: Self::name(path),
                                title_key: "send.fileTitle",
                                lead_key: "send.tooLargeLead",
                                body_key: "send.tooLargeBody",
                            });
                        }
                    }
                    regular.push(path);
                }
                Err(_) => return Some(Self::problem_for(path)),
            }
        }
        Self::same_name_problem(&regular)
    }

    /// Explains an engine rejection reason using the same rules as preflight [`Self::check`].
    pub fn from_engine<S: AsRef<str>>(reason: &str, paths: &[S]) -> Option<SendProblem> {
        let list: Vec<&str> = paths.iter().map(AsRef::as_ref).collect();
        match reason {
            "not_a_file" => {
                if let Some(folder) = list.iter().copied().find(|p| Path::new(p).is_dir()) {
                    return Some(Self::folder_problem(folder));
                }
                let target = list
                    .iter()
                    .copied()
                    .find(|p| !Path::new(p).is_file())
                    .or_else(|| list.first().copied())?;
                Some(Self::problem_for(target))
            }
            "same_name" => Self::same_name_problem(&list),
            "unreadable" => Some(Self::unreadable_problem(list.first().copied().unwrap_or(""))),
            _ => None,
        }
    }

    /// Localization key for the compact failure status line, matching `SendRules.FailureStatus`.
    pub fn failure_status_key(reason: &str) -> &'static str {
        match reason {
            "not_a_file" | "not_a_link" => "send.unsupportedType",
            "same_name" => "send.sameNameShort",
            "unreadable" => "send.unreadableShort",
            "mta_v1_receive_only" => "dev.mtaV1",
            _ => "send.genericFailure",
        }
    }

    /// Recognizes Windows device paths, named pipes, volume paths, and reserved
    /// DOS device names (`CON`, `PRN`, `AUX`, `NUL`, `COM1`..`COM9`, `LPT1`..`LPT9`, etc.).
    pub fn is_device_path(path: &str) -> bool {
        if path.starts_with(r"\\.\")
            || starts_with_ignore_ascii_case(path, r"\\?\GLOBALROOT\")
            || starts_with_ignore_ascii_case(path, r"\\?\Volume{")
        {
            return true;
        }
        let name = Self::name(path);
        let stem = name.split('.').next().unwrap_or("");
        stem.eq_ignore_ascii_case("CON")
            || stem.eq_ignore_ascii_case("PRN")
            || stem.eq_ignore_ascii_case("AUX")
            || stem.eq_ignore_ascii_case("NUL")
            || stem.eq_ignore_ascii_case("CONIN$")
            || stem.eq_ignore_ascii_case("CONOUT$")
            || stem.eq_ignore_ascii_case("CLOCK$")
            || is_numbered_device(stem, "COM", 1, 9)
            || is_numbered_device(stem, "LPT", 1, 9)
    }

    fn problem_for(path: &str) -> SendProblem {
        let p = Path::new(path);
        if p.is_dir() {
            return Self::folder_problem(path);
        }
        if Self::is_device_path(path) {
            return Self::not_regular_problem(path);
        }
        match fs::metadata(p) {
            Ok(meta) => {
                if meta.is_dir() {
                    Self::folder_problem(path)
                } else {
                    Self::not_regular_problem(path)
                }
            }
            Err(err) => match err.kind() {
                io::ErrorKind::NotFound => Self::missing_problem(path),
                io::ErrorKind::PermissionDenied => Self::unreadable_problem(path),
                _ => Self::not_regular_problem(path),
            },
        }
    }

    fn folder_problem(path: &str) -> SendProblem {
        SendProblem {
            kind: SendProblemKind::Folder,
            name: Self::name(path),
            title_key: "send.folderTitle",
            lead_key: "send.folderLead",
            body_key: "send.unsupportedType",
        }
    }

    fn missing_problem(path: &str) -> SendProblem {
        SendProblem {
            kind: SendProblemKind::Missing,
            name: Self::name(path),
            title_key: "send.fileTitle",
            lead_key: "send.missingLead",
            body_key: "send.missingBody",
        }
    }

    fn not_regular_problem(path: &str) -> SendProblem {
        SendProblem {
            kind: SendProblemKind::NotRegular,
            name: Self::name(path),
            title_key: "send.fileTitle",
            lead_key: "send.notRegularLead",
            body_key: "send.unsupportedType",
        }
    }

    fn unreadable_problem(path: &str) -> SendProblem {
        SendProblem {
            kind: SendProblemKind::Unreadable,
            name: Self::name(path),
            title_key: "send.fileTitle",
            lead_key: "send.unreadableLead",
            body_key: "send.unreadableBody",
        }
    }

    fn same_name_problem(paths: &[&str]) -> Option<SendProblem> {
        let mut seen = HashSet::new();
        for &path in paths {
            let name = Self::name(path);
            if name.is_empty() {
                continue;
            }
            if !seen.insert(name.to_lowercase()) {
                return Some(SendProblem {
                    kind: SendProblemKind::SameName,
                    name,
                    title_key: "send.sameTitle",
                    lead_key: "send.sameLead",
                    body_key: "send.sameNameBody",
                });
            }
        }
        None
    }
}

fn starts_with_ignore_ascii_case(s: &str, prefix: &str) -> bool {
    s.len() >= prefix.len() && s[..prefix.len()].eq_ignore_ascii_case(prefix)
}

fn is_numbered_device(stem: &str, prefix: &str, first: u8, last: u8) -> bool {
    if stem.len() != prefix.len() + 1 || !starts_with_ignore_ascii_case(stem, prefix) {
        return false;
    }
    let digit = stem.as_bytes()[prefix.len()];
    digit >= b'0' + first && digit <= b'0' + last
}

fn trim_trailing_separators_preserving_root(path: &str) -> &str {
    // Preserve drive roots like `C:\` or POSIX `/`
    if path == "/" || path == "\\" {
        return path;
    }
    let bytes = path.as_bytes();
    if bytes.len() == 3 && bytes[0].is_ascii_alphabetic() && bytes[1] == b':' && (bytes[2] == b'\\' || bytes[2] == b'/') {
        return path;
    }
    path.trim_end_matches(['\\', '/'])
}

fn is_reparse_point(meta: &fs::Metadata) -> bool {
    #[cfg(windows)]
    {
        use std::os::windows::fs::MetadataExt;
        const FILE_ATTRIBUTE_REPARSE_POINT: u32 = 0x0400;
        (meta.file_attributes() & FILE_ATTRIBUTE_REPARSE_POINT) != 0
    }
    #[cfg(not(windows))]
    {
        meta.file_type().is_symlink()
    }
}

// ---------------------------------------------------------------------------
// DownloadMarker (DownloadMarker.cs)
// ---------------------------------------------------------------------------

/// Windows Mark-of-the-Web (`Zone.Identifier` NTFS alternate data stream, `ZoneId=3`).
///
/// Mirrors `app/NekoDrop.Core/Transfers/DownloadMarker.cs`.
pub struct DownloadMarker;

impl DownloadMarker {
    pub const ZONE_CONTENT: &'static str = "[ZoneTransfer]\r\nZoneId=3\r\n";

    /// Best-effort Mark-of-the-Web tagger for a received file or directory tree.
    ///
    /// - When `root_folder` is provided, refuses to mark anything outside it.
    /// - Never traverses or marks reparse points (symlinks/junctions).
    /// - Silently ignored on filesystems without NTFS ADS (e.g. FAT32/exFAT) or
    ///   inaccessible paths.
    pub fn mark_path(path: impl AsRef<Path>, root_folder: Option<&Path>) {
        let path = path.as_ref();
        if path.as_os_str().is_empty() {
            return;
        }
        if let Some(root) = root_folder {
            if !MediaTypes::is_inside_folder(path, root) {
                return;
            }
        }
        let Ok(meta) = fs::symlink_metadata(path) else {
            return;
        };
        if is_reparse_point(&meta) {
            return;
        }
        if meta.is_dir() {
            Self::mark_directory(path, root_folder);
        } else {
            Self::mark_file(path);
        }
    }

    fn mark_directory(dir: &Path, root_folder: Option<&Path>) {
        let mut stack = vec![dir.to_path_buf()];
        while let Some(current) = stack.pop() {
            let Ok(entries) = fs::read_dir(&current) else {
                continue;
            };
            for entry in entries.flatten() {
                let entry_path = entry.path();
                if let Some(root) = root_folder {
                    if !MediaTypes::is_inside_folder(&entry_path, root) {
                        continue;
                    }
                }
                let Ok(meta) = fs::symlink_metadata(&entry_path) else {
                    continue;
                };
                if is_reparse_point(&meta) {
                    continue;
                }
                if meta.is_dir() {
                    stack.push(entry_path);
                } else {
                    Self::mark_file(&entry_path);
                }
            }
        }
    }

    fn mark_file(file_path: &Path) {
        #[cfg(windows)]
        {
            let mut ads = file_path.as_os_str().to_os_string();
            ads.push(":Zone.Identifier");
            let _ = fs::write(PathBuf::from(ads), Self::ZONE_CONTENT.as_bytes());
        }
        #[cfg(not(windows))]
        {
            let _ = file_path;
        }
    }

    /// Reads the `Zone.Identifier` ADS of a file on Windows (primarily for verification/tests).
    #[cfg(windows)]
    pub fn read_zone_identifier(file_path: impl AsRef<Path>) -> io::Result<String> {
        let mut ads = file_path.as_ref().as_os_str().to_os_string();
        ads.push(":Zone.Identifier");
        fs::read_to_string(PathBuf::from(ads))
    }
}

// ---------------------------------------------------------------------------
// FileTimestamps (FileTimestamps.cs)
// ---------------------------------------------------------------------------

/// Bundle of optional UTC timestamps for one file.
#[derive(Debug, Clone, Copy, Default, PartialEq, Eq)]
pub struct FileTimestampSet {
    pub created_utc: Option<SystemTime>,
    pub modified_utc: Option<SystemTime>,
    pub accessed_utc: Option<SystemTime>,
}

impl FileTimestampSet {
    pub fn has_any(self) -> bool {
        self.created_utc.is_some() || self.modified_utc.is_some() || self.accessed_utc.is_some()
    }

    /// Serializes present timestamps to `{ "mtime": ..., "ctime": ..., "atime": ... }`
    /// as Unix seconds (millisecond resolution), matching `FileTimestampSet.ToJson`.
    pub fn to_json(self) -> Map<String, Value> {
        let mut obj = Map::new();
        if let Some(m) = self.modified_utc.and_then(system_time_to_unix_secs_ms) {
            obj.insert("mtime".to_string(), Value::from(m));
        }
        if let Some(c) = self.created_utc.and_then(system_time_to_unix_secs_ms) {
            obj.insert("ctime".to_string(), Value::from(c));
        }
        if let Some(a) = self.accessed_utc.and_then(system_time_to_unix_secs_ms) {
            obj.insert("atime".to_string(), Value::from(a));
        }
        obj
    }
}

/// Preserves and restores original file timestamps (`CreationTime`, `LastWriteTime`,
/// `LastAccessTime`) across AirDrop, LocalSend, MTA ZIP headers (`0x000A` / `0x5455`),
/// and embedded QuickTime/MP4 `moov -> mvhd` capture metadata.
pub struct FileTimestamps;

impl FileTimestamps {
    /// 1980-01-01T00:00:00Z in Unix seconds.
    pub const MIN_VALID_UNIX_SECS: u64 = 315_532_800;
    /// 2100-01-01T00:00:00Z in Unix seconds.
    pub const MAX_UNIX_SECS: u64 = 4_102_444_800;
    /// Seconds between QuickTime/Mac epoch (1904-01-01) and Unix epoch (1970-01-01).
    pub const QUICKTIME_EPOCH_OFFSET_SECS: u64 = 2_082_844_800;
    /// Seconds between Windows FILETIME epoch (1601-01-01) and Unix epoch (1970-01-01).
    pub const FILETIME_UNIX_EPOCH_SECS: u64 = 11_644_473_600;
    pub const ZIP_NTFS_EXTRA_ID: u16 = 0x000A;
    pub const ZIP_EXTENDED_TIMESTAMP_ID: u16 = 0x5455;
    pub const ZIP_NTFS_EXTRA_TOTAL_BYTES: usize = 36;

    /// Rejects timestamps earlier than 1980-01-01Z or more than 2 days in the future.
    pub fn sanitize_utc(value: Option<SystemTime>) -> Option<SystemTime> {
        let dt = value?;
        let min = UNIX_EPOCH + Duration::from_secs(Self::MIN_VALID_UNIX_SECS);
        let max = SystemTime::now() + Duration::from_secs(2 * 86_400);
        if dt < min || dt > max {
            return None;
        }
        Some(dt)
    }

    pub fn from_unix_seconds(seconds: f64) -> Option<SystemTime> {
        if !seconds.is_finite()
            || seconds < Self::MIN_VALID_UNIX_SECS as f64
            || seconds > Self::MAX_UNIX_SECS as f64
        {
            return None;
        }
        let ms = (seconds * 1000.0).round();
        if ms < 0.0 {
            return None;
        }
        let dt = UNIX_EPOCH + Duration::from_millis(ms as u64);
        Self::sanitize_utc(Some(dt))
    }

    /// Parses an ISO-8601 UTC or offset timestamp (`YYYY-MM-DDTHH:MM:SS[.fff][Z|±HH:MM]`).
    pub fn parse_iso_utc(text: &str) -> Option<SystemTime> {
        let s = text.trim();
        if s.len() < 19 {
            return None;
        }
        let bytes = s.as_bytes();
        if bytes[4] != b'-'
            || bytes[7] != b'-'
            || (bytes[10] != b'T' && bytes[10] != b't' && bytes[10] != b' ')
            || bytes[13] != b':'
            || bytes[16] != b':'
        {
            return None;
        }
        let year: i32 = s[0..4].parse().ok()?;
        let month: u32 = s[5..7].parse().ok()?;
        let day: u32 = s[8..10].parse().ok()?;
        let hour: u32 = s[11..13].parse().ok()?;
        let minute: u32 = s[14..16].parse().ok()?;
        let second: u32 = s[17..19].parse().ok()?;
        if !(1..=12).contains(&month) || !(1..=31).contains(&day) || hour > 23 || minute > 59 || second > 59 {
            return None;
        }
        if day > days_in_month(year, month) {
            return None;
        }

        let mut rest = &s[19..];
        let mut millis: u64 = 0;
        if let Some(after_dot) = rest.strip_prefix('.') {
            let frac_len = after_dot
                .bytes()
                .take_while(u8::is_ascii_digit)
                .count();
            if frac_len == 0 {
                return None;
            }
            let frac = &after_dot[..frac_len];
            // Normalize fractional seconds to milliseconds.
            let mut scaled = 0u64;
            for i in 0..3 {
                scaled *= 10;
                if let Some(&b) = frac.as_bytes().get(i) {
                    scaled += (b - b'0') as u64;
                }
            }
            millis = scaled;
            rest = &after_dot[frac_len..];
        }

        let offset_secs: i64 = if rest.is_empty() || rest.eq_ignore_ascii_case("Z") {
            0
        } else if rest.starts_with('+') || rest.starts_with('-') {
            let sign = if rest.starts_with('+') { 1i64 } else { -1i64 };
            let tz = &rest[1..];
            let (oh, om) = if let Some((h, m)) = tz.split_once(':') {
                (h.parse::<i64>().ok()?, m.parse::<i64>().ok()?)
            } else if tz.len() == 4 {
                (tz[..2].parse::<i64>().ok()?, tz[2..].parse::<i64>().ok()?)
            } else if tz.len() == 2 {
                (tz.parse::<i64>().ok()?, 0)
            } else {
                return None;
            };
            if oh > 23 || om > 59 {
                return None;
            }
            sign * (oh * 3600 + om * 60)
        } else {
            return None;
        };

        let days = days_from_civil(year, month, day);
        let utc_secs = days * 86_400 + (hour as i64) * 3600 + (minute as i64) * 60 + (second as i64) - offset_secs;
        if utc_secs < 0 {
            return None;
        }
        let dt = UNIX_EPOCH + Duration::from_secs(utc_secs as u64) + Duration::from_millis(millis);
        Self::sanitize_utc(Some(dt))
    }

    pub fn from_filetime_ticks_utc(filetime_utc: i64) -> Option<SystemTime> {
        if filetime_utc <= 0 {
            return None;
        }
        let ticks = filetime_utc as u64;
        let epoch_ticks = Self::FILETIME_UNIX_EPOCH_SECS * 10_000_000;
        let unix_ticks = ticks.checked_sub(epoch_ticks)?;
        let secs = unix_ticks / 10_000_000;
        let nanos = ((unix_ticks % 10_000_000) * 100) as u32;
        Self::sanitize_utc(Some(UNIX_EPOCH + Duration::new(secs, nanos)))
    }

    pub fn to_filetime_ticks_utc(time: SystemTime) -> Option<i64> {
        let dur = time.duration_since(UNIX_EPOCH).ok()?;
        let ticks = (dur.as_secs() + Self::FILETIME_UNIX_EPOCH_SECS)
            .checked_mul(10_000_000)?
            .checked_add((dur.subsec_nanos() / 100) as u64)?;
        i64::try_from(ticks).ok()
    }

    /// Parses `{ "<filename>": { "ctime": ..., "mtime": ..., "atime": ... } }`
    /// into a lowercase-keyed map for case-insensitive lookup.
    pub fn parse_stored_event_times(times_obj: &Map<String, Value>) -> HashMap<String, FileTimestampSet> {
        let mut map = HashMap::new();
        for (name, node) in times_obj {
            if name.is_empty() {
                continue;
            }
            let Some(item) = node.as_object() else {
                continue;
            };
            let set = FileTimestampSet {
                created_utc: parse_json_time(item.get("ctime")),
                modified_utc: parse_json_time(item.get("mtime")),
                accessed_utc: parse_json_time(item.get("atime")),
            };
            if set.has_any() {
                map.insert(name.to_lowercase(), set);
            }
        }
        map
    }

    /// Resolves final `(created_utc, modified_utc, accessed_utc)`, matching `FileTimestamps.Resolve`.
    pub fn resolve(
        file_path: Option<&Path>,
        wire: FileTimestampSet,
        allow_media_fallback: bool,
    ) -> Option<(SystemTime, SystemTime, SystemTime)> {
        Self::resolve_with_image_reader(file_path, wire, allow_media_fallback, None)
    }

    /// Same as [`Self::resolve`], allowing an optional host-provided EXIF reader for images.
    pub fn resolve_with_image_reader(
        file_path: Option<&Path>,
        wire: FileTimestampSet,
        allow_media_fallback: bool,
        image_capture_reader: Option<&dyn Fn(&Path) -> Option<SystemTime>>,
    ) -> Option<(SystemTime, SystemTime, SystemTime)> {
        let crt = Self::sanitize_utc(wire.created_utc);
        let mut mtime = Self::sanitize_utc(wire.modified_utc);
        let acc = Self::sanitize_utc(wire.accessed_utc);

        let has_all_or_distinct = crt.is_some() || acc.is_some();
        let now = SystemTime::now();
        let looks_like_transcode_now = !has_all_or_distinct
            && mtime.is_some_and(|wm| abs_duration(now, wm) < Duration::from_secs(180));

        if allow_media_fallback {
            if let Some(path) = file_path.filter(|p| !p.as_os_str().is_empty()) {
                if (mtime.is_none() && !has_all_or_distinct) || looks_like_transcode_now {
                    if let Some(capture_utc) =
                        Self::try_read_media_capture_utc_with(path, image_capture_reader)
                    {
                        let should_override = match mtime {
                            None => true,
                            Some(wm) => wm
                                .duration_since(capture_utc)
                                .is_ok_and(|d| d > Duration::from_secs(180)),
                        };
                        if should_override {
                            mtime = Some(capture_utc);
                        }
                    }
                }
            }
        }

        let primary = mtime.or(crt).or(acc)?;
        let final_mod = mtime.unwrap_or(primary);
        let final_crt = crt.unwrap_or(final_mod);
        let final_acc = acc.unwrap_or(final_mod);
        Some((final_crt, final_mod, final_acc))
    }

    pub fn apply_received(
        file_path: impl AsRef<Path>,
        wire: FileTimestampSet,
        allow_media_fallback: bool,
    ) -> bool {
        Self::apply_received_with_image_reader(file_path, wire, allow_media_fallback, None)
    }

    pub fn apply_received_with_image_reader(
        file_path: impl AsRef<Path>,
        wire: FileTimestampSet,
        allow_media_fallback: bool,
        image_capture_reader: Option<&dyn Fn(&Path) -> Option<SystemTime>>,
    ) -> bool {
        let path = file_path.as_ref();
        if path.as_os_str().is_empty() || !path.is_file() {
            return false;
        }
        let Some((crt, mtime, acc)) =
            Self::resolve_with_image_reader(Some(path), wire, allow_media_fallback, image_capture_reader)
        else {
            return false;
        };
        Self::set_file_times_utc(path, crt, mtime, acc)
    }

    pub fn copy_from_file(source: impl AsRef<Path>, target: impl AsRef<Path>) -> bool {
        let src = source.as_ref();
        let dst = target.as_ref();
        if !src.is_file() || !dst.is_file() {
            return false;
        }
        let Ok(meta) = fs::metadata(src) else {
            return false;
        };
        let Ok(mtime) = meta.modified() else {
            return false;
        };
        let crt = meta.created().unwrap_or(mtime);
        let acc = meta.accessed().unwrap_or(mtime);
        Self::set_file_times_utc(dst, crt, mtime, acc)
    }

    /// Sets creation, last-write, and last-access timestamps on a file (or directory).
    pub fn set_file_times_utc(
        path: impl AsRef<Path>,
        created_utc: SystemTime,
        modified_utc: SystemTime,
        accessed_utc: SystemTime,
    ) -> bool {
        let path = path.as_ref();
        #[cfg(windows)]
        {
            if set_file_times_windows(path, created_utc, modified_utc, accessed_utc) {
                return true;
            }
        }
        #[cfg(not(windows))]
        let _ = created_utc;

        let Ok(file) = fs::OpenOptions::new().write(true).open(path) else {
            return false;
        };
        let times = fs::FileTimes::new()
            .set_modified(modified_utc)
            .set_accessed(accessed_utc);
        file.set_times(times).is_ok()
    }

    // ------------------------------------------------- Media capture timestamp

    pub fn try_read_media_capture_utc(path: impl AsRef<Path>) -> Option<SystemTime> {
        Self::try_read_media_capture_utc_with(path.as_ref(), None)
    }

    pub fn try_read_media_capture_utc_with(
        path: &Path,
        image_capture_reader: Option<&dyn Fn(&Path) -> Option<SystemTime>>,
    ) -> Option<SystemTime> {
        if MediaTypes::is_image(path) {
            return image_capture_reader.and_then(|f| f(path));
        }
        let ext = path.extension().and_then(|e| e.to_str())?;
        if ext.eq_ignore_ascii_case("mov")
            || ext.eq_ignore_ascii_case("mp4")
            || ext.eq_ignore_ascii_case("m4v")
        {
            return Self::try_read_quicktime_capture_utc(path);
        }
        None
    }

    pub fn try_read_quicktime_capture_utc(path: impl AsRef<Path>) -> Option<SystemTime> {
        let mut file = File::open(path).ok()?;
        Self::try_read_quicktime_capture_from_reader(&mut file)
    }

    /// Walks top-level ISO BMFF / QuickTime boxes to find `moov -> mvhd` and
    /// extract its `creation_time` (version 0 32-bit or version 1 64-bit).
    pub fn try_read_quicktime_capture_from_reader<R: Read + Seek>(r: &mut R) -> Option<SystemTime> {
        let len = r.seek(SeekFrom::End(0)).ok()?;
        let mut pos: u64 = 0;
        let mut hdr = [0u8; 16];

        for _ in 0..64 {
            if pos + 8 > len {
                break;
            }
            r.seek(SeekFrom::Start(pos)).ok()?;
            r.read_exact(&mut hdr[..8]).ok()?;
            let mut box_size = u32::from_be_bytes(hdr[0..4].try_into().ok()?) as u64;
            let box_type = u32::from_be_bytes(hdr[4..8].try_into().ok()?);
            let mut header_bytes: u64 = 8;

            if box_size == 1 {
                if pos + 16 > len {
                    return None;
                }
                r.read_exact(&mut hdr[8..16]).ok()?;
                box_size = u64::from_be_bytes(hdr[8..16].try_into().ok()?);
                header_bytes = 16;
            } else if box_size == 0 {
                box_size = len - pos;
            }

            if box_size < header_bytes || pos.checked_add(box_size)? > len {
                return None;
            }

            // 'moov' == 0x6D6F6F76
            if box_type == 0x6D6F_6F76 {
                let moov_end = pos + box_size;
                let mut child = pos + header_bytes;
                let mut mvhd = [0u8; 16];

                for _ in 0..64 {
                    if child + 8 > moov_end {
                        break;
                    }
                    r.seek(SeekFrom::Start(child)).ok()?;
                    r.read_exact(&mut hdr[..8]).ok()?;
                    let mut c_size = u32::from_be_bytes(hdr[0..4].try_into().ok()?) as u64;
                    let c_type = u32::from_be_bytes(hdr[4..8].try_into().ok()?);
                    let mut c_hdr: u64 = 8;

                    if c_size == 1 {
                        if child + 16 > moov_end {
                            return None;
                        }
                        r.read_exact(&mut hdr[8..16]).ok()?;
                        c_size = u64::from_be_bytes(hdr[8..16].try_into().ok()?);
                        c_hdr = 16;
                    } else if c_size == 0 {
                        c_size = moov_end - child;
                    }

                    if c_size < c_hdr || child.checked_add(c_size)? > moov_end {
                        return None;
                    }

                    // 'mvhd' == 0x6D766864
                    if c_type == 0x6D76_6864 {
                        let payload_len = c_size - c_hdr;
                        if payload_len < 8 {
                            return None;
                        }
                        let want = payload_len.min(16) as usize;
                        r.read_exact(&mut mvhd[..want]).ok()?;
                        let version = mvhd[0];
                        let mac_sec = if version == 1 && want >= 12 {
                            u64::from_be_bytes(mvhd[4..12].try_into().ok()?)
                        } else if version == 0 {
                            u32::from_be_bytes(mvhd[4..8].try_into().ok()?) as u64
                        } else {
                            0
                        };
                        if mac_sec <= Self::QUICKTIME_EPOCH_OFFSET_SECS {
                            return None;
                        }
                        return Self::from_unix_seconds(
                            (mac_sec - Self::QUICKTIME_EPOCH_OFFSET_SECS) as f64,
                        );
                    }
                    child += c_size;
                }
                return None;
            }
            pos += box_size;
        }
        None
    }

    // --------------------------------------------------------- ZIP timestamps

    /// Converts a UTC `SystemTime` into MS-DOS `(dos_time, dos_date)`.
    pub fn to_dos_date_time_utc(utc: SystemTime) -> (u16, u16) {
        let secs = match utc.duration_since(UNIX_EPOCH) {
            Ok(d) => d.as_secs() as i64,
            Err(_) => return (0, 0x0021),
        };
        let (mut year, mut month, mut day, mut hour, mut minute, mut second) =
            civil_from_unix_secs(secs);
        if year < 1980 {
            return (0, 0x0021);
        }
        if year > 2107 {
            year = 2107;
            month = 12;
            day = 31;
            hour = 23;
            minute = 59;
            second = 58;
        }
        let dos_date = (((year - 1980) as u16) << 9) | ((month as u16) << 5) | (day as u16);
        let dos_time = ((hour as u16) << 11) | ((minute as u16) << 5) | ((second / 2) as u16);
        (dos_time, dos_date)
    }

    /// Decodes MS-DOS `(dos_time, dos_date)` as UTC `SystemTime`.
    pub fn from_dos_date_time_utc(dos_time: u16, dos_date: u16) -> Option<SystemTime> {
        if dos_date == 0 || (dos_date == 0x0021 && dos_time == 0) {
            return None;
        }
        let year = (((dos_date >> 9) & 0x7F) as i32) + 1980;
        let month = ((dos_date >> 5) & 0x0F) as u32;
        let day = (dos_date & 0x1F) as u32;
        let hour = ((dos_time >> 11) & 0x1F) as u32;
        let minute = ((dos_time >> 5) & 0x3F) as u32;
        let second = ((dos_time & 0x1F) as u32 * 2).min(59);
        if !(1..=12).contains(&month) || !(1..=31).contains(&day) || hour > 23 || minute > 59 {
            return None;
        }
        if day > days_in_month(year, month) {
            return None;
        }
        let days = days_from_civil(year, month, day);
        let secs = days * 86_400 + (hour as i64) * 3600 + (minute as i64) * 60 + (second as i64);
        if secs < 0 {
            return None;
        }
        Self::sanitize_utc(Some(UNIX_EPOCH + Duration::from_secs(secs as u64)))
    }

    /// Encodes a 36-byte ZIP NTFS (`0x000A`) extra field carrying `mtime`, `atime`, and `ctime`.
    pub fn encode_zip_ntfs_extra_field(
        created_utc: SystemTime,
        modified_utc: SystemTime,
        accessed_utc: SystemTime,
    ) -> [u8; Self::ZIP_NTFS_EXTRA_TOTAL_BYTES] {
        let mut buf = [0u8; Self::ZIP_NTFS_EXTRA_TOTAL_BYTES];
        buf[0..2].copy_from_slice(&Self::ZIP_NTFS_EXTRA_ID.to_le_bytes());
        buf[2..4].copy_from_slice(&32u16.to_le_bytes());
        // bytes 4..8: reserved (0)
        buf[8..10].copy_from_slice(&0x0001u16.to_le_bytes()); // Tag 1: NTFS timestamps
        buf[10..12].copy_from_slice(&24u16.to_le_bytes());
        let m = Self::to_filetime_ticks_utc(modified_utc).unwrap_or(0);
        let a = Self::to_filetime_ticks_utc(accessed_utc).unwrap_or(0);
        let c = Self::to_filetime_ticks_utc(created_utc).unwrap_or(0);
        buf[12..20].copy_from_slice(&m.to_le_bytes());
        buf[20..28].copy_from_slice(&a.to_le_bytes());
        buf[28..36].copy_from_slice(&c.to_le_bytes());
        buf
    }

    /// Parses ZIP header DOS timestamps plus NTFS (`0x000A`) and Extended Timestamp (`0x5455`)
    /// extra fields, matching `FileTimestamps.ParseZipHeaderTimestamps`.
    pub fn parse_zip_header_timestamps(
        dos_time: u16,
        dos_date: u16,
        extra: &[u8],
    ) -> FileTimestampSet {
        let (mut ntfs_c, mut ntfs_m, mut ntfs_a) = (None, None, None);
        let (mut ut_c, mut ut_m, mut ut_a) = (None, None, None);

        let mut i = 0usize;
        while i + 4 <= extra.len() {
            let id = u16::from_le_bytes([extra[i], extra[i + 1]]);
            let sz = u16::from_le_bytes([extra[i + 2], extra[i + 3]]) as usize;
            i += 4;
            if i + sz > extra.len() {
                break;
            }
            let field = &extra[i..i + sz];
            if id == Self::ZIP_NTFS_EXTRA_ID && field.len() >= 32 {
                let mut pos = 4usize; // skip 4-byte reserved
                while pos + 4 <= field.len() {
                    let tag = u16::from_le_bytes([field[pos], field[pos + 1]]);
                    let tsz = u16::from_le_bytes([field[pos + 2], field[pos + 3]]) as usize;
                    pos += 4;
                    if pos + tsz > field.len() {
                        break;
                    }
                    if tag == 0x0001 && tsz >= 24 {
                        ntfs_m = Self::from_filetime_ticks_utc(i64::from_le_bytes(
                            field[pos..pos + 8].try_into().unwrap(),
                        ));
                        ntfs_a = Self::from_filetime_ticks_utc(i64::from_le_bytes(
                            field[pos + 8..pos + 16].try_into().unwrap(),
                        ));
                        ntfs_c = Self::from_filetime_ticks_utc(i64::from_le_bytes(
                            field[pos + 16..pos + 24].try_into().unwrap(),
                        ));
                        break;
                    }
                    pos += tsz;
                }
            } else if id == Self::ZIP_EXTENDED_TIMESTAMP_ID && field.len() >= 5 {
                let flags = field[0];
                let mut pos = 1usize;
                if (flags & 0x01) != 0 && pos + 4 <= field.len() {
                    ut_m = Self::from_unix_seconds(
                        i32::from_le_bytes(field[pos..pos + 4].try_into().unwrap()) as f64,
                    );
                    pos += 4;
                }
                if (flags & 0x02) != 0 && pos + 4 <= field.len() {
                    ut_a = Self::from_unix_seconds(
                        i32::from_le_bytes(field[pos..pos + 4].try_into().unwrap()) as f64,
                    );
                    pos += 4;
                }
                if (flags & 0x04) != 0 && pos + 4 <= field.len() {
                    ut_c = Self::from_unix_seconds(
                        i32::from_le_bytes(field[pos..pos + 4].try_into().unwrap()) as f64,
                    );
                }
            }
            i += sz;
        }

        let dos_m = Self::from_dos_date_time_utc(dos_time, dos_date);
        FileTimestampSet {
            created_utc: ntfs_c.or(ut_c),
            modified_utc: ntfs_m.or(ut_m).or(dos_m),
            accessed_utc: ntfs_a.or(ut_a),
        }
    }
}

#[cfg(windows)]
fn set_file_times_windows(
    path: &Path,
    created_utc: SystemTime,
    modified_utc: SystemTime,
    accessed_utc: SystemTime,
) -> bool {
    use std::os::windows::ffi::OsStrExt;
    use std::ptr;
    use windows_sys::Win32::Foundation::{CloseHandle, FILETIME, INVALID_HANDLE_VALUE};
    use windows_sys::Win32::Storage::FileSystem::{CreateFileW, SetFileTime};

    let (Some(c_ticks), Some(a_ticks), Some(m_ticks)) = (
        FileTimestamps::to_filetime_ticks_utc(created_utc),
        FileTimestamps::to_filetime_ticks_utc(accessed_utc),
        FileTimestamps::to_filetime_ticks_utc(modified_utc),
    ) else {
        return false;
    };

    let to_ft = |ticks: i64| {
        let u = ticks as u64;
        FILETIME {
            dwLowDateTime: (u & 0xFFFF_FFFF) as u32,
            dwHighDateTime: (u >> 32) as u32,
        }
    };
    let c_ft = to_ft(c_ticks);
    let a_ft = to_ft(a_ticks);
    let m_ft = to_ft(m_ticks);

    let wide: Vec<u16> = path
        .as_os_str()
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    const FILE_WRITE_ATTRIBUTES: u32 = 0x0100;
    const SHARE_ALL: u32 = 0x0000_0001 | 0x0000_0002 | 0x0000_0004;
    const OPEN_EXISTING: u32 = 3;
    const FILE_FLAG_BACKUP_SEMANTICS: u32 = 0x0200_0000;

    unsafe {
        let handle = CreateFileW(
            wide.as_ptr(),
            FILE_WRITE_ATTRIBUTES,
            SHARE_ALL,
            ptr::null(),
            OPEN_EXISTING,
            FILE_FLAG_BACKUP_SEMANTICS,
            ptr::null_mut(),
        );
        if handle == INVALID_HANDLE_VALUE || handle.is_null() {
            return false;
        }
        let ok = SetFileTime(handle, &c_ft, &a_ft, &m_ft) != 0;
        CloseHandle(handle);
        ok
    }
}

fn system_time_to_unix_secs_ms(time: SystemTime) -> Option<f64> {
    let dur = time.duration_since(UNIX_EPOCH).ok()?;
    let ms = dur.as_millis() as f64;
    Some(ms / 1000.0)
}

fn parse_json_time(node: Option<&Value>) -> Option<SystemTime> {
    match node? {
        Value::Number(n) => {
            if let Some(f) = n.as_f64() {
                FileTimestamps::from_unix_seconds(f)
            } else {
                None
            }
        }
        Value::String(s) => FileTimestamps::parse_iso_utc(s),
        _ => None,
    }
}

fn abs_duration(a: SystemTime, b: SystemTime) -> Duration {
    a.duration_since(b)
        .or_else(|_| b.duration_since(a))
        .unwrap_or_default()
}

// Howard Hinnant's civil calendar helpers (UTC).
fn days_from_civil(year: i32, month: u32, day: u32) -> i64 {
    let y = (year as i64) - if month <= 2 { 1 } else { 0 };
    let era = y.div_euclid(400);
    let yoe = (y - era * 400) as u64;
    let m = month as u64;
    let d = day as u64;
    let doy = (153 * (if m > 2 { m - 3 } else { m + 9 }) + 2) / 5 + d - 1;
    let doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
    era * 146_097 + (doe as i64) - 719_468
}

fn civil_from_unix_secs(secs: i64) -> (i32, u32, u32, u32, u32, u32) {
    let days = secs.div_euclid(86_400);
    let rem = secs.rem_euclid(86_400);
    let hour = (rem / 3600) as u32;
    let minute = ((rem % 3600) / 60) as u32;
    let second = (rem % 60) as u32;

    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z - era * 146_097;
    let yoe = (doe - doe / 1_460 + doe / 36_524 - doe / 146_096) / 365;
    let y = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = (doy - (153 * mp + 2) / 5 + 1) as u32;
    let month = (if mp < 10 { mp + 3 } else { mp - 9 }) as u32;
    let year = (if month <= 2 { y + 1 } else { y }) as i32;
    (year, month, day, hour, minute, second)
}

fn days_in_month(year: i32, month: u32) -> u32 {
    match month {
        1 | 3 | 5 | 7 | 8 | 10 | 12 => 31,
        4 | 6 | 9 | 11 => 30,
        2 => {
            if (year % 4 == 0 && year % 100 != 0) || (year % 400 == 0) {
                29
            } else {
                28
            }
        }
        _ => 0,
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::Cursor;
    use std::sync::atomic::{AtomicUsize, Ordering};
    use tokio::sync::Notify;

    fn test_temp_dir(prefix: &str) -> tempfile::TempDir {
        let base = PathBuf::from(env!("CARGO_MANIFEST_DIR")).join("../../target/test-tmp");
        fs::create_dir_all(&base).expect("create target/test-tmp");
        tempfile::Builder::new()
            .prefix(prefix)
            .tempdir_in(&base)
            .expect("create tempdir inside target/test-tmp")
    }

    fn utc_time(y: i32, mo: u32, d: u32, h: u32, mi: u32, s: u32) -> SystemTime {
        let days = days_from_civil(y, mo, d);
        let secs = (days * 86_400 + h as i64 * 3600 + mi as i64 * 60 + s as i64) as u64;
        UNIX_EPOCH + Duration::from_secs(secs)
    }

    fn assert_same_second(actual: SystemTime, expected: SystemTime, label: &str) {
        let diff = abs_duration(actual, expected);
        assert!(
            diff <= Duration::from_millis(1500),
            "{label}: expected diff <= 1.5s, got {diff:?}"
        );
    }

    #[test]
    fn media_types_classifies_extensions_and_live_photo_pairs() {
        assert!(MediaTypes::is_image("IMG_0001.HEIC"));
        assert!(MediaTypes::is_image("photo.webp"));
        assert!(!MediaTypes::is_image("clip.mov"));

        assert!(MediaTypes::is_toast_previewable("banner.PNG"));
        assert!(!MediaTypes::is_toast_previewable("IMG_0001.HEIC"));
        assert!(!MediaTypes::is_toast_previewable("pic.webp"));

        assert!(MediaTypes::is_heic("IMG_0001.heif"));
        assert!(!MediaTypes::is_heic("IMG_0001.jpg"));

        assert!(MediaTypes::is_motion("IMG_0001.MOV"));
        assert!(MediaTypes::is_motion("video.mp4"));
        assert!(!MediaTypes::is_motion("movie.mkv"));
        assert!(MediaTypes::is_video("movie.mkv"));

        assert!(MediaTypes::is_archive("bundle.tar.gz"));
        assert!(MediaTypes::is_archive("backup.7z"));
        assert_eq!(MediaTypes::classify("notes.pdf"), MediaCategory::Document);
        assert_eq!(MediaTypes::classify("song.flac"), MediaCategory::Audio);
        assert_eq!(MediaTypes::classify("app.bin"), MediaCategory::Other);

        assert!(MediaTypes::is_live_photo_pair(
            r"C:\Drop\IMG_1234.HEIC",
            r"C:\Drop\img_1234.mov"
        ));
        assert!(!MediaTypes::is_live_photo_pair(
            r"C:\Drop\IMG_1234.HEIC",
            r"C:\Drop\IMG_9999.MOV"
        ));
        assert!(!MediaTypes::is_live_photo_pair(
            r"C:\Drop\a\IMG_1234.HEIC",
            r"C:\Drop\b\IMG_1234.MOV"
        ));
    }

    #[test]
    fn media_types_folder_boundary_blocks_escape_and_sibling_prefixes() {
        let tmp = test_temp_dir("boundary-");
        let root = tmp.path().join("drop");
        let sibling = tmp.path().join("drop-other");
        fs::create_dir_all(&root).unwrap();
        fs::create_dir_all(&sibling).unwrap();

        assert!(MediaTypes::is_inside_folder(root.join("a.jpg"), &root));
        assert!(MediaTypes::is_inside_folder(root.join("sub").join("b.jpg"), &root));
        assert!(!MediaTypes::is_inside_folder(&root, &root));
        assert!(!MediaTypes::is_inside_folder(root.join("..").join("outside.txt"), &root));
        assert!(!MediaTypes::is_inside_folder(sibling.join("a.jpg"), &root));
    }

    #[test]
    fn receive_folders_defaults_and_router_work() {
        let default = ReceiveFolders::default_folder();
        assert!(default.is_absolute());
        assert_eq!(default.file_name().and_then(|s| s.to_str()), Some("nekodrop"));

        // Legacy default follows Windows Downloads default.
        let legacy = ReceiveFolders::legacy_default();
        assert_eq!(
            ReceiveFolders::resolve_effective(Some(&legacy.to_string_lossy())),
            default
        );
        assert_eq!(ReceiveFolders::resolve_effective(None), default);

        // Explicit custom folder survives.
        let custom = r"D:\Backup\downloads";
        assert_eq!(
            ReceiveFolders::resolve_effective(Some(custom)),
            PathBuf::from(custom)
        );

        // Per-device / per-category / fallback routing.
        let mut router = ReceiveFolderRouter::new(r"D:\Drop");
        router.set_device_folder("iPhone 15", r"D:\FromPhone");
        router.set_category_folder(MediaCategory::Archive, r"D:\Archives");
        router.group_by_device = true;
        router.group_by_category = true;

        assert_eq!(
            router.resolve_for("photo.heic", Some("iphone 15")),
            PathBuf::from(r"D:\FromPhone")
        );
        assert_eq!(
            router.resolve_for("backup.zip", Some("MacBook")),
            PathBuf::from(r"D:\Archives")
        );
        assert_eq!(
            router.resolve_for("photo.heic", Some("MacBook/Pro")),
            PathBuf::from(r"D:\Drop").join("Pro").join("Images")
        );
        assert_eq!(
            router.resolve_for("unknown.dat", None),
            PathBuf::from(r"D:\Drop").join("Other")
        );
    }

    #[tokio::test]
    async fn quick_mode_selection_coalesces_rapid_edits_and_ignores_pre_write_observe() {
        let writes = Arc::new(Mutex::new(Vec::<String>::new()));
        let status_requests = Arc::new(AtomicUsize::new(0));
        let first_requested = Arc::new(Notify::new());
        let second_requested = Arc::new(Notify::new());
        let confirmed = Arc::new(Notify::new());

        let holder: Arc<Mutex<Option<QuickModeSelection>>> = Arc::new(Mutex::new(None));

        let send_writes = writes.clone();
        let send_holder = holder.clone();
        let send: SendModeFn = Arc::new(move |mode: String| {
            let writes = send_writes.clone();
            let holder = send_holder.clone();
            Box::pin(async move {
                writes.lock().unwrap().push(mode.clone());
                // Buffered snapshot arrives before the write completes — must NOT confirm.
                if mode == "off" {
                    let sel = holder.lock().unwrap().clone();
                    if let Some(s) = sel {
                        s.observe(&mode);
                    }
                }
                true
            })
        });

        let req_count = status_requests.clone();
        let first_n = first_requested.clone();
        let second_n = second_requested.clone();
        let request_status: RequestStatusFn = Arc::new(move || {
            let n = req_count.fetch_add(1, Ordering::SeqCst) + 1;
            if n == 1 {
                first_n.notify_one();
            } else if n == 2 {
                second_n.notify_one();
            }
        });

        let selection = QuickModeSelection::with_timeout(send, request_status, Duration::from_secs(3));
        *holder.lock().unwrap() = Some(selection.clone());

        let conf_n = confirmed.clone();
        let sel_cb = selection.clone();
        selection.on_changed(Arc::new(move || {
            if sel_cb.requested().is_none() {
                conf_n.notify_one();
            }
        }));

        selection.select("off");
        first_requested.notified().await;
        assert_eq!(selection.requested().as_deref(), Some("off"));
        assert_eq!(status_requests.load(Ordering::SeqCst), 1);

        selection.select("ondemand");
        selection.select("concurrent");
        assert_eq!(selection.requested().as_deref(), Some("concurrent"));
        assert_eq!(*writes.lock().unwrap(), vec!["off"]);

        selection.observe("off");
        second_requested.notified().await;
        assert_eq!(*writes.lock().unwrap(), vec!["off", "concurrent"]);

        selection.observe("concurrent");
        confirmed.notified().await;
        assert_eq!(selection.requested(), None);
        assert_eq!(selection.error_key(), None);
    }

    #[tokio::test]
    async fn quick_mode_selection_disconnect_and_timeout() {
        // 1. Disconnect while write is pending cancels stale continuation.
        let gate = Arc::new(Mutex::new(None::<oneshot::Sender<bool>>));
        let (tx, rx) = oneshot::channel::<bool>();
        *gate.lock().unwrap() = Some(tx);
        let rx_slot = Arc::new(Mutex::new(Some(rx)));
        let writes = Arc::new(Mutex::new(Vec::<String>::new()));
        let status_requests = Arc::new(AtomicUsize::new(0));
        let write_started = Arc::new(Notify::new());

        let w_clone = writes.clone();
        let rx_clone = rx_slot.clone();
        let ws_clone = write_started.clone();
        let send: SendModeFn = Arc::new(move |mode: String| {
            let writes = w_clone.clone();
            let rx_slot = rx_clone.clone();
            let ws = ws_clone.clone();
            Box::pin(async move {
                writes.lock().unwrap().push(mode);
                ws.notify_one();
                let maybe_rx = rx_slot.lock().unwrap().take();
                match maybe_rx {
                    Some(rx) => rx.await.unwrap_or(false),
                    None => true,
                }
            })
        });

        let sr = status_requests.clone();
        let selection = QuickModeSelection::with_timeout(
            send,
            Arc::new(move || {
                sr.fetch_add(1, Ordering::SeqCst);
            }),
            Duration::from_millis(60),
        );

        selection.select("off");
        write_started.notified().await;
        selection.select("ondemand");
        selection.disconnected();
        selection.observe("concurrent");
        // Late completion on old connection.
        gate.lock().unwrap().take().unwrap().send(true).unwrap();
        tokio::task::yield_now().await;

        assert_eq!(selection.requested(), None);
        assert_eq!(selection.error_key().as_deref(), Some("mode.notSent"));
        assert_eq!(*writes.lock().unwrap(), vec!["off"]);
        assert_eq!(status_requests.load(Ordering::SeqCst), 0);

        // 2. Timeout sets mode.notConfirmed, which clears if a late snapshot matches.
        let done = Arc::new(Notify::new());
        let done_cb = done.clone();
        let sel_cb = selection.clone();
        selection.on_changed(Arc::new(move || {
            if sel_cb.error_key().as_deref() == Some("mode.notConfirmed") {
                done_cb.notify_one();
            }
        }));
        selection.select("concurrent");
        done.notified().await;
        assert_eq!(selection.error_key().as_deref(), Some("mode.notConfirmed"));

        selection.observe("concurrent");
        assert_eq!(selection.error_key(), None);
    }

    fn encode_protobuf_field(field_number: u32, payload: &[u8]) -> Vec<u8> {
        let mut out = Vec::new();
        let tag = ((field_number as u64) << 3) | 2;
        push_varint(&mut out, tag);
        push_varint(&mut out, payload.len() as u64);
        out.extend_from_slice(payload);
        out
    }

    fn push_varint(out: &mut Vec<u8>, mut v: u64) {
        loop {
            let mut b = (v & 0x7F) as u8;
            v >>= 7;
            if v != 0 {
                b |= 0x80;
            }
            out.push(b);
            if v == 0 {
                break;
            }
        }
    }

    #[test]
    fn received_text_reads_txt_notes_classifies_urls_and_names_safely() {
        assert_eq!(
            ReceivedText::classify("  https://example.com/a?b=1  "),
            Some(ReceivedTextKind::Url("https://example.com/a?b=1".to_string()))
        );
        assert_eq!(
            ReceivedText::classify("hello world"),
            Some(ReceivedTextKind::Text("hello world".to_string()))
        );
        assert_eq!(ReceivedText::classify("   \r\n "), None);

        assert_eq!(ReceivedText::safe_txt_name("Meeting: Q4/Plan?", "note"), "Meeting_ Q4_Plan_.txt");
        assert_eq!(ReceivedText::safe_txt_name("CON", "note"), "_CON.txt");
        assert_eq!(ReceivedText::safe_txt_name("   ", "clip"), "clip.txt");
        assert_eq!(ReceivedText::safe_txt_name("readme.txt", "note"), "readme.txt");

        let tmp = test_temp_dir("recv-text-");
        let txt_path = tmp.path().join("hello.txt");
        fs::write(&txt_path, "\u{FEFF}Hello from AirDrop").unwrap();

        // Build a valid 4-level protobuf .notesairdropdocument with object-replacement char.
        let inner = encode_protobuf_field(2, "Note\u{FFFC} body".as_bytes());
        let l3 = encode_protobuf_field(1, &inner);
        let l2 = encode_protobuf_field(1, &l3);
        let l1 = encode_protobuf_field(1, &l2);
        let doc = encode_protobuf_field(1, &l1);
        assert_eq!(ReceivedText::read_note_text(&doc).as_deref(), Some("Note body"));

        let note_path = tmp.path().join("shared.notesairdropdocument");
        fs::write(&note_path, &doc).unwrap();

        let batch = ReceivedText::try_read_batch(&[&txt_path, &note_path]).unwrap();
        assert!(batch.contains("Hello from AirDrop"));
        assert!(batch.contains("Note body"));

        // NUL byte rejected.
        let nul_path = tmp.path().join("bad.txt");
        fs::write(&nul_path, b"abc\0def").unwrap();
        assert_eq!(ReceivedText::try_read_batch(&[&nul_path]), None);

        // Unsupported extension rejected.
        let bin_path = tmp.path().join("data.bin");
        fs::write(&bin_path, b"hello").unwrap();
        assert_eq!(ReceivedText::try_read_batch(&[&bin_path]), None);
    }

    #[test]
    fn send_rules_validates_files_folders_urls_devices_duplicates_and_limits() {
        let tmp = test_temp_dir("send-rules-");
        let dir_a = tmp.path().join("a");
        let dir_b = tmp.path().join("b");
        fs::create_dir_all(&dir_a).unwrap();
        fs::create_dir_all(&dir_b).unwrap();

        let f1 = dir_a.join("photo.jpg");
        let f2 = dir_b.join("PHOTO.JPG");
        let f3 = dir_b.join("doc.pdf");
        fs::write(&f1, b"12345").unwrap();
        fs::write(&f2, b"12345").unwrap();
        fs::write(&f3, b"1234567890").unwrap();

        // Regular files + URLs pass.
        assert_eq!(
            SendRules::check(&[
                f1.to_string_lossy().as_ref(),
                f3.to_string_lossy().as_ref(),
                "https://example.com/share",
            ]),
            None
        );

        // Folder rejected.
        let folder_err = SendRules::check(&[dir_a.to_string_lossy().as_ref()]).unwrap();
        assert_eq!(folder_err.kind, SendProblemKind::Folder);

        // Missing file rejected.
        let missing = tmp.path().join("vanished.txt");
        let missing_err = SendRules::check(&[missing.to_string_lossy().as_ref()]).unwrap();
        assert_eq!(missing_err.kind, SendProblemKind::Missing);

        // Case-insensitive duplicate name rejected.
        let dup_err = SendRules::check(&[
            f1.to_string_lossy().as_ref(),
            f2.to_string_lossy().as_ref(),
        ])
        .unwrap();
        assert_eq!(dup_err.kind, SendProblemKind::SameName);

        // Device paths recognized.
        assert!(SendRules::is_device_path(r"\\.\pipe\nekodrop"));
        assert!(SendRules::is_device_path(r"\\?\GLOBALROOT\Device\Harddisk0"));
        assert!(SendRules::is_device_path("CON"));
        assert!(SendRules::is_device_path(r"C:\tmp\com9.txt"));
        assert!(!SendRules::is_device_path(r"C:\tmp\com10.txt"));
        let dev_err = SendRules::check(&[r"\\.\NUL"]).unwrap();
        assert_eq!(dev_err.kind, SendProblemKind::NotRegular);

        // Optional attachment count & size limits.
        let count_err = SendRules::check_with_limits(
            &[f1.to_string_lossy().as_ref(), f3.to_string_lossy().as_ref()],
            SendCheckOptions {
                max_attachments: Some(1),
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(count_err.kind, SendProblemKind::TooManyAttachments);

        let size_err = SendRules::check_with_limits(
            &[f3.to_string_lossy().as_ref()],
            SendCheckOptions {
                max_file_bytes: Some(8),
                ..Default::default()
            },
        )
        .unwrap();
        assert_eq!(size_err.kind, SendProblemKind::TooLarge);

        // Engine failure keys & URL name shortening.
        assert_eq!(SendRules::failure_status_key("mta_v1_receive_only"), "dev.mtaV1");
        assert_eq!(SendRules::name("https://example.com/a/b"), "example.com/a/b");
    }

    #[test]
    fn download_marker_and_file_timestamps_preserve_times_and_motw() {
        let tmp = test_temp_dir("motw-ts-");
        let root = tmp.path().join("drop");
        let sub = root.join("nested");
        fs::create_dir_all(&sub).unwrap();

        let single = root.join("single.txt");
        let nested_file = sub.join("inside.txt");
        let outside = tmp.path().join("outside.txt");
        fs::write(&single, b"hello").unwrap();
        fs::write(&nested_file, b"nested").unwrap();
        fs::write(&outside, b"outside").unwrap();

        DownloadMarker::mark_path(&root, Some(tmp.path()));
        // Marking an outside path relative to `root` must be skipped.
        DownloadMarker::mark_path(&outside, Some(&root));

        #[cfg(windows)]
        {
            if let Ok(zone) = DownloadMarker::read_zone_identifier(&single) {
                assert_eq!(zone, DownloadMarker::ZONE_CONTENT);
                assert_eq!(
                    DownloadMarker::read_zone_identifier(&nested_file).unwrap(),
                    DownloadMarker::ZONE_CONTENT
                );
            }
            assert!(DownloadMarker::read_zone_identifier(&outside).is_err());
        }

        // Single mtime aligns ctime, mtime, atime (surviving Zone.Identifier).
        let expected = utc_time(2023, 8, 15, 9, 30, 42);
        assert!(FileTimestamps::apply_received(
            &single,
            FileTimestampSet {
                modified_utc: Some(expected),
                ..Default::default()
            },
            false
        ));
        let meta = fs::metadata(&single).unwrap();
        assert_same_second(meta.modified().unwrap(), expected, "single mtime");
        #[cfg(windows)]
        {
            assert_same_second(meta.created().unwrap(), expected, "single ctime");
            assert_same_second(meta.accessed().unwrap(), expected, "single atime");
        }

        // Distinct ctime/mtime/atime + CopyFromFile.
        let triple = root.join("triple.bin");
        let cloned = root.join("cloned.bin");
        fs::write(&triple, [1u8, 2, 3]).unwrap();
        fs::write(&cloned, [1u8, 2, 3]).unwrap();
        let c_exp = utc_time(2022, 1, 10, 4, 5, 6);
        let m_exp = utc_time(2023, 5, 20, 11, 22, 33);
        let a_exp = utc_time(2024, 11, 3, 18, 44, 55);
        assert!(FileTimestamps::apply_received(
            &triple,
            FileTimestampSet {
                created_utc: Some(c_exp),
                modified_utc: Some(m_exp),
                accessed_utc: Some(a_exp),
            },
            false
        ));
        assert!(FileTimestamps::copy_from_file(&triple, &cloned));
        let cloned_meta = fs::metadata(&cloned).unwrap();
        assert_same_second(cloned_meta.modified().unwrap(), m_exp, "cloned mtime");
        #[cfg(windows)]
        {
            assert_same_second(cloned_meta.created().unwrap(), c_exp, "cloned ctime");
            assert_same_second(cloned_meta.accessed().unwrap(), a_exp, "cloned atime");
        }
    }

    #[test]
    fn file_timestamps_parses_quicktime_mvhd_zip_extra_iso_and_json() {
        let capture = utc_time(2023, 12, 25, 14, 0, 5);
        let mac_sec = (capture.duration_since(UNIX_EPOCH).unwrap().as_secs()
            + FileTimestamps::QUICKTIME_EPOCH_OFFSET_SECS) as u32;

        // Minimal MOV: ftyp (20) + moov (8 + mvhd 32 = 40)
        let mut mov = vec![0u8; 60];
        mov[0..4].copy_from_slice(&20u32.to_be_bytes());
        mov[4..12].copy_from_slice(b"ftypqt  ");
        mov[20..24].copy_from_slice(&40u32.to_be_bytes());
        mov[24..28].copy_from_slice(b"moov");
        mov[28..32].copy_from_slice(&32u32.to_be_bytes());
        mov[32..36].copy_from_slice(b"mvhd");
        mov[36] = 0; // version 0
        mov[40..44].copy_from_slice(&mac_sec.to_be_bytes());
        mov[44..48].copy_from_slice(&mac_sec.to_be_bytes());

        let parsed = FileTimestamps::try_read_quicktime_capture_from_reader(&mut Cursor::new(&mov))
            .expect("parse mvhd");
        assert_same_second(parsed, capture, "QuickTime mvhd");

        // ZIP NTFS 0x000A extra field round-trip.
        let c_exp = utc_time(2022, 1, 10, 4, 5, 6);
        let m_exp = utc_time(2023, 5, 20, 11, 22, 33);
        let a_exp = utc_time(2024, 11, 3, 18, 44, 55);
        let extra = FileTimestamps::encode_zip_ntfs_extra_field(c_exp, m_exp, a_exp);
        let (dos_t, dos_d) = FileTimestamps::to_dos_date_time_utc(m_exp);
        let parsed_zip = FileTimestamps::parse_zip_header_timestamps(dos_t, dos_d, &extra);
        assert_same_second(parsed_zip.created_utc.unwrap(), c_exp, "zip ctime");
        assert_same_second(parsed_zip.modified_utc.unwrap(), m_exp, "zip mtime");
        assert_same_second(parsed_zip.accessed_utc.unwrap(), a_exp, "zip atime");

        // ISO-8601 parsing with Z and explicit offset.
        let iso_z = FileTimestamps::parse_iso_utc("2024-03-18T06:15:20Z").unwrap();
        let iso_off = FileTimestamps::parse_iso_utc("2024-03-18T14:15:20+08:00").unwrap();
        assert_same_second(iso_z, iso_off, "ISO offset conversion");

        // Stored event JSON round-trip.
        let mut root = Map::new();
        root.insert(
            "Sample.DAT".to_string(),
            Value::Object(
                FileTimestampSet {
                    created_utc: Some(c_exp),
                    modified_utc: Some(m_exp),
                    accessed_utc: Some(a_exp),
                }
                .to_json(),
            ),
        );
        let rt = FileTimestamps::parse_stored_event_times(&root);
        let entry = rt.get("sample.dat").expect("case-insensitive key");
        assert_same_second(entry.created_utc.unwrap(), c_exp, "json ctime");
        assert_same_second(entry.modified_utc.unwrap(), m_exp, "json mtime");
        assert_same_second(entry.accessed_utc.unwrap(), a_exp, "json atime");
    }
}
