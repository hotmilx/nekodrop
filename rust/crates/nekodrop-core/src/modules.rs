// SPDX-License-Identifier: GPL-2.0-only
//! Built-in modules configuration, plugin dialog validation/rate-limiting, and
//! online store catalog verification/parsing, mirroring:
//! - `app/NekoDrop.Core/Modules/Modules.cs`
//! - `app/NekoDrop.Core/Modules/ModuleDialog.cs`
//! - `app/NekoDrop.Core/Modules/StoreCatalog.cs`

use crate::settings::Settings;
use nekodrop_contracts::plugin_manifest::PluginManifest;
use nekodrop_contracts::service_protocol::{
    sha256_file, sha256_hex, verify_ecdsa_p256, OFFICIAL_STORE_PUBLIC_KEYS,
};
use regex::Regex;
use serde::{Deserialize, Serialize};
use serde_json::{json, Map, Value};
use std::collections::HashSet;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::sync::{Mutex, OnceLock};
use thiserror::Error;

// ---------------------------------------------------------------------------
// Built-in Modules (`Modules.cs`)
// ---------------------------------------------------------------------------

/// Built-in optional module identifiers and views (`Modules.cs`).
pub struct Modules;

impl Modules {
    pub const QUICK_SHARE: &'static str = "quickshare";
    pub const HUAWEI: &'static str = "huaweishare";
    pub const XIAOMI: &'static str = "xiaomi";
    pub const LOCAL_SEND: &'static str = "localsend";
    pub const MTA: &'static str = "mta";
    pub const RELAY: &'static str = "relay";
    pub const CLASH: &'static str = "clash";
    pub const THEMES: &'static str = "themes";
    pub const DRAG_FLOAT: &'static str = "dragfloat";
    pub const FINDER: &'static str = "finder";
    pub const VIEW_RADAR: &'static str = "radar";
    pub const VIEW_LIST: &'static str = "list";
    pub const VIEW_GRID: &'static str = "grid";

    /// Device views in the UI switch's order.
    pub const VIEWS: &'static [&'static str] = &[Self::VIEW_RADAR, Self::VIEW_LIST, Self::VIEW_GRID];

    /// Every built-in optional module ID in canonical display/serialization order.
    pub const ALL: &'static [&'static str] = &[
        Self::QUICK_SHARE,
        Self::HUAWEI,
        Self::XIAOMI,
        Self::LOCAL_SEND,
        Self::MTA,
        Self::RELAY,
        Self::CLASH,
        Self::THEMES,
        Self::DRAG_FLOAT,
        Self::FINDER,
        Self::VIEW_RADAR,
        Self::VIEW_LIST,
        Self::VIEW_GRID,
    ];
}

/// Loaded enabled-module state from `{app}\modules.json`.
///
/// When `modules.json` is missing or unreadable (dev builds / legacy installs),
/// `managed` is `false` and every built-in module counts as enabled.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct EnabledModules {
    installed: Option<HashSet<String>>,
    managed: bool,
    clash_auto: bool,
}

impl Default for EnabledModules {
    fn default() -> Self {
        Self::unmanaged()
    }
}

impl EnabledModules {
    /// Unmanaged state (no `modules.json`): every built-in module is considered enabled.
    pub fn unmanaged() -> Self {
        Self {
            installed: None,
            managed: false,
            clash_auto: false,
        }
    }

    /// True when `modules.json` was loaded and parsed cleanly.
    pub fn is_managed(&self) -> bool {
        self.managed
    }

    /// True when Clash TUN switching was turned on automatically for this user.
    pub fn clash_auto(&self) -> bool {
        self.clash_auto
    }

    pub fn set_clash_auto(&mut self, on: bool) {
        self.clash_auto = on;
    }

    /// True when `module` is listed in `modules.json` (or the install is unmanaged).
    pub fn listed(&self, module: &str) -> bool {
        match &self.installed {
            None => true,
            Some(set) => set.contains(&module.to_ascii_lowercase()),
        }
    }

    /// True when `module` is active (listed in `modules.json`, or `clash` via `clash_auto`).
    pub fn has(&self, module: &str) -> bool {
        self.listed(module) || (module.eq_ignore_ascii_case(Modules::CLASH) && self.clash_auto)
    }

    /// Installed device views, in [`Modules::VIEWS`] order.
    pub fn installed_views(&self) -> Vec<&'static str> {
        Modules::VIEWS
            .iter()
            .copied()
            .filter(|v| self.has(v))
            .collect()
    }

    /// The view to show: `saved` if it is a known installed view, otherwise the first installed view.
    pub fn resolve_view(&self, saved: Option<&str>) -> &'static str {
        if let Some(s) = saved {
            if let Some(&view) = Modules::VIEWS.iter().find(|&&v| v == s) {
                if self.has(view) {
                    return view;
                }
            }
        }
        self.installed_views()
            .into_iter()
            .next()
            .unwrap_or(Modules::VIEW_RADAR)
    }

    /// Returns the canonical ordered list of enabled built-in module IDs.
    pub fn enabled_list(&self) -> Vec<&'static str> {
        Modules::ALL
            .iter()
            .copied()
            .filter(|m| self.has(m))
            .collect()
    }

    /// Turns off settings of modules that are not installed so disabled protocols
    /// never start.
    pub fn apply_to_settings(&self, settings: &mut Settings) {
        if !self.has(Modules::QUICK_SHARE) {
            settings.quick_share_on = false;
        }
        if !self.has(Modules::HUAWEI) {
            settings.huawei_share_on = false;
        }
        if !self.has(Modules::XIAOMI) {
            settings.xiaomi_share_on = false;
        }
        if !self.has(Modules::LOCAL_SEND) {
            settings.local_send_on = false;
        }
        if !self.has(Modules::MTA) {
            settings.mta_on = false;
        }
        if !self.has(Modules::RELAY) {
            settings.relay_on = false;
        }
        if !self.has(Modules::FINDER) {
            settings.finder_look = false;
        }
    }
}

/// Loads `{app}\modules.json`. Missing or unreadable files return an unmanaged
/// [`EnabledModules`] where every built-in module counts as enabled.
pub fn load_enabled_modules(path: &Path) -> EnabledModules {
    let Ok(text) = fs::read_to_string(path) else {
        return EnabledModules::unmanaged();
    };
    let Ok(root) = serde_json::from_str::<Value>(&text) else {
        return EnabledModules::unmanaged();
    };
    let Some(obj) = root.as_object() else {
        return EnabledModules::unmanaged();
    };
    let mut set = HashSet::new();
    if let Some(arr) = obj.get("modules").and_then(Value::as_array) {
        for item in arr {
            if let Some(s) = item.as_str() {
                let trimmed = s.trim();
                if !trimmed.is_empty() {
                    set.insert(trimmed.to_ascii_lowercase());
                }
            }
        }
    }
    if !Modules::VIEWS.iter().any(|v| set.contains(*v)) {
        set.insert(Modules::VIEW_RADAR.to_string());
    }
    EnabledModules {
        installed: Some(set),
        managed: true,
        clash_auto: false,
    }
}

/// Normalizes and atomically writes `{ "modules": [...] }` to `path` (`modules.json`).
///
/// Unknown module IDs are ignored, duplicates are removed, at least one view
/// (`radar` by default) is guaranteed, and IDs are written in [`Modules::ALL`] order.
/// Returns the ordered list written.
pub fn save_enabled_modules<S: AsRef<str>>(path: &Path, modules: &[S]) -> io::Result<Vec<String>> {
    let mut chosen: HashSet<String> = modules
        .iter()
        .map(|s| s.as_ref().trim().to_ascii_lowercase())
        .filter(|m| Modules::ALL.contains(&m.as_str()))
        .collect();
    if !Modules::VIEWS.iter().any(|v| chosen.contains(*v)) {
        chosen.insert(Modules::VIEW_RADAR.to_string());
    }
    let ordered: Vec<String> = Modules::ALL
        .iter()
        .filter(|m| chosen.contains(**m))
        .map(|m| (*m).to_string())
        .collect();

    if let Some(parent) = path.parent() {
        if !parent.as_os_str().is_empty() {
            fs::create_dir_all(parent)?;
        }
    }

    let payload = json!({ "modules": ordered });
    let text = serde_json::to_string(&payload)
        .map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;

    let mut tmp_os = path.as_os_str().to_os_string();
    tmp_os.push(".tmp");
    let tmp = PathBuf::from(tmp_os);
    fs::write(&tmp, text.as_bytes())?;
    if fs::rename(&tmp, path).is_err() {
        if path.exists() {
            fs::remove_file(path)?;
        }
        if let Err(err) = fs::rename(&tmp, path) {
            let _ = fs::remove_file(&tmp);
            return Err(err);
        }
    }
    Ok(ordered)
}

// ---------------------------------------------------------------------------
// ModuleDialog & ModuleDialogGate (`ModuleDialog.cs`)
// ---------------------------------------------------------------------------

/// Validation error returned when parsing a plugin's `show_dialog` RPC arguments.
#[derive(Debug, Clone, PartialEq, Eq, Error)]
#[error("{0}")]
pub struct ModuleDialogError(pub String);

/// Text box specification inside a [`ModuleDialog`].
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModuleDialogInput {
    pub label: String,
    pub value: String,
    pub max_length: usize,
}

/// What a module's `show_dialog` asks for, checked: plain text, one to three buttons,
/// at most one text box.
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ModuleDialog {
    pub title: String,
    pub text: String,
    pub buttons: Vec<String>,
    pub input: Option<ModuleDialogInput>,
}

impl ModuleDialog {
    pub const MAX_TITLE: usize = 64;
    pub const MAX_TEXT: usize = 1000;
    pub const MAX_BUTTONS: usize = 3;
    pub const MAX_BUTTON: usize = 24;
    pub const MAX_INPUT: usize = 200;

    /// Parses and sanitizes a `show_dialog` JSON object.
    /// When `buttons` is omitted, `buttons` is empty (the UI displays a single OK button).
    pub fn parse(args: &Map<String, Value>) -> Result<Self, ModuleDialogError> {
        let title = clean_line(str_field(args.get("title"), "title")?, Self::MAX_TITLE);
        if title.is_empty() {
            return Err(ModuleDialogError("title is missing".into()));
        }

        let mut buttons = Vec::new();
        if let Some(given) = args.get("buttons") {
            if !given.is_null() {
                let list = given.as_array().ok_or_else(|| {
                    ModuleDialogError(format!("buttons: 1 to {} texts", Self::MAX_BUTTONS))
                })?;
                if list.is_empty() || list.len() > Self::MAX_BUTTONS {
                    return Err(ModuleDialogError(format!(
                        "buttons: 1 to {} texts",
                        Self::MAX_BUTTONS
                    )));
                }
                for item in list {
                    let label = clean_line(str_field(Some(item), "buttons")?, Self::MAX_BUTTON);
                    if label.is_empty() {
                        return Err(ModuleDialogError("buttons: a text is empty".into()));
                    }
                    buttons.push(label);
                }
            }
        }

        let mut input = None;
        if let Some(box_val) = args.get("input") {
            if !box_val.is_null() {
                let obj = box_val
                    .as_object()
                    .ok_or_else(|| ModuleDialogError("input must be an object".into()))?;
                let mut max = Self::MAX_INPUT;
                if let Some(m) = obj.get("maxLength") {
                    if !m.is_null() {
                        let parsed = m
                            .as_i64()
                            .filter(|&v| v >= 1 && v <= Self::MAX_INPUT as i64)
                            .ok_or_else(|| {
                                ModuleDialogError(format!(
                                    "input.maxLength: 1 to {}",
                                    Self::MAX_INPUT
                                ))
                            })?;
                        max = parsed as usize;
                    }
                }
                let label = clean_line(str_field(obj.get("label"), "input.label")?, Self::MAX_TITLE);
                let value = clean_line(str_field(obj.get("value"), "input.value")?, max);
                input = Some(ModuleDialogInput {
                    label,
                    value,
                    max_length: max,
                });
            }
        }

        let text = sanitize_dialog_text(str_field(args.get("text"), "text")?, Self::MAX_TEXT, true);
        Ok(Self {
            title,
            text,
            buttons,
            input,
        })
    }

    pub fn parse_value(value: &Value) -> Result<Self, ModuleDialogError> {
        let obj = value
            .as_object()
            .ok_or_else(|| ModuleDialogError("dialog args must be an object".into()))?;
        Self::parse(obj)
    }

    pub fn parse_json(json: &str) -> Result<Self, ModuleDialogError> {
        let value: Value = serde_json::from_str(json)
            .map_err(|e| ModuleDialogError(format!("invalid JSON: {e}")))?;
        Self::parse_value(&value)
    }
}

fn str_field<'a>(node: Option<&'a Value>, key: &str) -> Result<&'a str, ModuleDialogError> {
    match node {
        None | Some(Value::Null) => Ok(""),
        Some(Value::String(s)) => Ok(s.as_str()),
        Some(_) => Err(ModuleDialogError(format!("{key} must be text"))),
    }
}

fn clean_line(s: &str, max: usize) -> String {
    sanitize_dialog_text(s, max, false)
}

/// Strips control characters and Unicode bidirectional override/isolate characters
/// (`U+202A..=U+202E`, `U+2066..=U+2069`), normalizes CRLF, collapses newlines to
/// spaces when `allow_newlines` is `false`, trims whitespace, and caps length to `max`
/// UTF-16 code units without splitting scalar values.
pub fn sanitize_dialog_text(s: &str, max: usize, allow_newlines: bool) -> String {
    let normalized = s.replace("\r\n", "\n");
    let normalized = if allow_newlines {
        normalized
    } else {
        normalized.replace('\n', " ")
    };
    let filtered: String = normalized
        .chars()
        .filter(|&c| {
            c == '\n'
                || (!c.is_control()
                    && !matches!(c, '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}'))
        })
        .collect();
    let trimmed = filtered.trim();

    let mut out = String::with_capacity(trimmed.len().min(max));
    let mut utf16_len = 0usize;
    for ch in trimmed.chars() {
        let units = ch.len_utf16();
        if utf16_len + units > max {
            break;
        }
        out.push(ch);
        utf16_len += units;
    }
    out
}

#[derive(Debug, Default)]
struct GateState {
    open: bool,
    next: i64,
}

/// Keeps a module from flooding the screen: one dialog at a time, at most one a second,
/// and a 30-second cooldown after the user dismisses one without answering.
#[derive(Debug, Default)]
pub struct ModuleDialogGate {
    state: Mutex<GateState>,
}

impl ModuleDialogGate {
    pub const INTERVAL_MS: i64 = 1000;
    pub const AFTER_CLOSED_MS: i64 = 30_000;

    pub fn new() -> Self {
        Self::default()
    }

    /// Returns `Ok(())` when the dialog may open, or `Err("busy" | "too often")`.
    pub fn enter(&self, now_ms: i64) -> Result<(), &'static str> {
        let mut st = self.state.lock().unwrap();
        if st.open {
            return Err("busy");
        }
        if now_ms < st.next {
            return Err("too often");
        }
        st.open = true;
        st.next = now_ms + Self::INTERVAL_MS;
        Ok(())
    }

    /// Marks the currently open dialog as closed. If `answered` is `false`, applies the
    /// 30-second cooldown from `now_ms`.
    pub fn leave(&self, now_ms: i64, answered: bool) {
        let mut st = self.state.lock().unwrap();
        if !st.open {
            return;
        }
        st.open = false;
        if !answered {
            st.next = now_ms + Self::AFTER_CLOSED_MS;
        }
    }
}

// ---------------------------------------------------------------------------
// StoreCatalog (`StoreCatalog.cs`)
// ---------------------------------------------------------------------------

/// A module offered online: its manifest (`plugin.json`), download metadata, and provenance.
#[derive(Debug, Clone, PartialEq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct StoreEntry {
    pub manifest: PluginManifest,
    pub download: String,
    pub sha256: String,
    pub size: u64,
    /// `"official"` for the reviewed store, else `"owner/repo"`.
    pub source: String,
    /// True only for entries from the official index whose ECDSA P-256 signature verified.
    pub reviewed: bool,
    /// The module's own repository (`"owner/repo"`), or empty.
    pub repo: String,
}

/// A theme offered online (an entry of the index's `"themes"` list).
#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
#[serde(rename_all = "camelCase")]
pub struct ThemeEntry {
    pub id: String,
    pub name: String,
    pub author: String,
    pub version: String,
    pub preview: String,
    pub download: String,
    pub sha256: String,
    pub size: u64,
    pub source: String,
    pub reviewed: bool,
}

/// Combined result of verifying and parsing an online catalog index.
#[derive(Debug, Clone, Default)]
pub struct ParsedCatalog {
    pub entries: Vec<StoreEntry>,
    pub themes: Vec<ThemeEntry>,
    pub problems: Vec<String>,
}

#[derive(Debug, Error)]
pub enum StoreCatalogError {
    #[error("invalid JSON: {0}")]
    Json(#[from] serde_json::Error),
    #[error("invalid catalog signature")]
    BadSignature,
    #[error("catalog UTF-8 error: {0}")]
    Utf8(#[from] std::str::Utf8Error),
    #[error("{0}")]
    Format(String),
}

fn repo_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| {
        Regex::new(r"^[A-Za-z0-9](?:[A-Za-z0-9-]{0,38})/[A-Za-z0-9._-]{1,100}$")
            .expect("valid repo regex")
    })
}

fn hex64_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^[0-9a-f]{64}$").expect("valid sha256 regex"))
}

fn theme_id_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^[a-z0-9][a-z0-9_-]{0,47}$").expect("valid theme id regex"))
}

fn is_https_url(url: &str) -> bool {
    let Some(rest) = url.get(.."https://".len()).and_then(|scheme| {
        scheme
            .eq_ignore_ascii_case("https://")
            .then(|| &url["https://".len()..])
    }) else {
        return false;
    };
    let host = rest.split(['/', '?', '#']).next().unwrap_or("");
    !host.is_empty()
        && !url.chars().any(|c| c.is_whitespace() || c.is_control())
}

fn parse_bounded_size(val: Option<&Value>, max: u64) -> Option<u64> {
    match val {
        None | Some(Value::Null) => Some(0),
        Some(v) => v.as_u64().filter(|&n| n <= max),
    }
}

fn strip_ascii_prefix_ignore_case<'a>(s: &'a str, prefix: &str) -> Option<&'a str> {
    if s.len() >= prefix.len()
        && s.get(..prefix.len())
            .is_some_and(|head| head.eq_ignore_ascii_case(prefix))
    {
        Some(&s[prefix.len()..])
    } else {
        None
    }
}

fn strip_ascii_suffix_ignore_case<'a>(s: &'a str, suffix: &str) -> Option<&'a str> {
    if s.len() >= suffix.len()
        && s.get(s.len() - suffix.len()..)
            .is_some_and(|tail| tail.eq_ignore_ascii_case(suffix))
    {
        Some(&s[..s.len() - suffix.len()])
    } else {
        None
    }
}

/// Online plugin/theme store index parser, verifier, and package validator (`StoreCatalog.cs`).
pub struct StoreCatalog;

impl StoreCatalog {
    pub const OFFICIAL_REPO: &'static str = "zheznanohana/nekodrop-store";
    pub const OFFICIAL: &'static str = "official";
    /// Maximum `.nekoplugin` package size (`PluginInstaller.MaxPackageBytes`, 512 MiB).
    pub const MAX_PACKAGE_BYTES: u64 = 512 * 1024 * 1024;
    /// Maximum `.nekotheme` package size (`ThemeFormat.MaxZipPackBytes`, 16 MiB).
    pub const MAX_THEME_PACK_BYTES: u64 = 16 * 1024 * 1024;

    /// Trusted ECDSA P-256 SubjectPublicKeyInfo (base64) keys for the official store index.
    pub fn public_keys() -> &'static [&'static str] {
        OFFICIAL_STORE_PUBLIC_KEYS
    }

    /// Normalizes a user-supplied GitHub repository name or URL to `"owner/repo"`, or `None`.
    pub fn normalize_repo(text: &str) -> Option<String> {
        let mut t = text.trim().trim_end_matches('/');
        for prefix in ["https://github.com/", "http://github.com/", "github.com/"] {
            if let Some(stripped) = strip_ascii_prefix_ignore_case(t, prefix) {
                t = stripped;
                break;
            }
        }
        if let Some(stripped) = strip_ascii_suffix_ignore_case(t, ".git") {
            t = stripped;
        }
        if repo_regex().is_match(t) && !t.contains("..") {
            Some(t.to_string())
        } else {
            None
        }
    }

    /// Verifies that `signatures` (one base64 DER ECDSA-SHA256 signature per line)
    /// contains a valid signature over `data` from at least one trusted P-256 public key.
    pub fn verify(data: &[u8], signatures: &str, public_keys: Option<&[&str]>) -> bool {
        verify_ecdsa_p256(data, signatures, public_keys)
    }

    /// Verifies an official store `index.json` payload against `signatures` and parses
    /// both its plugin entries and theme entries.
    pub fn verify_official_index(
        index_bytes: &[u8],
        signatures: &str,
        public_keys: Option<&[&str]>,
    ) -> Result<ParsedCatalog, StoreCatalogError> {
        if !Self::verify(index_bytes, signatures, public_keys) {
            return Err(StoreCatalogError::BadSignature);
        }
        let text = std::str::from_utf8(index_bytes)?;
        let mut problems = Vec::new();
        let entries = Self::parse_index(text, Self::OFFICIAL, true, &mut problems)?;
        let themes = Self::parse_themes(text, Self::OFFICIAL, true, &mut problems)?;
        Ok(ParsedCatalog {
            entries,
            themes,
            problems,
        })
    }

    /// Parses an `index.json`'s `"plugins"` array. Invalid entries are recorded in `problems`
    /// and skipped; entries with unknown `"type"` values (future kinds) are skipped quietly.
    pub fn parse_index(
        json: &str,
        source: &str,
        reviewed: bool,
        problems: &mut Vec<String>,
    ) -> Result<Vec<StoreEntry>, StoreCatalogError> {
        let root: Value = serde_json::from_str(json)?;
        let Some(obj) = root.as_object() else {
            return Err(StoreCatalogError::Format(
                "index.json has no plugins list".into(),
            ));
        };
        let has_plugins = obj.get("plugins").is_some_and(Value::is_array);
        let has_themes = obj.get("themes").is_some_and(Value::is_array);
        if !has_plugins && !has_themes {
            return Err(StoreCatalogError::Format(
                "index.json has no plugins list".into(),
            ));
        }

        let mut list: Vec<StoreEntry> = Vec::new();
        let Some(plugins) = obj.get("plugins").and_then(Value::as_array) else {
            return Ok(list);
        };

        for node in plugins {
            let Some(o) = node.as_object() else {
                problems.push("an entry has no manifest".into());
                continue;
            };
            if let Some(kind) = o.get("type").and_then(Value::as_str) {
                if kind != "plugin" {
                    continue;
                }
            }
            let Some(manifest_val) = o.get("manifest").filter(|v| v.is_object()) else {
                problems.push("an entry has no manifest".into());
                continue;
            };
            let manifest = match PluginManifest::parse(&manifest_val.to_string(), false) {
                Ok(m) => m,
                Err(e) => {
                    problems.push(e.to_string());
                    continue;
                }
            };
            let download = o.get("download").and_then(Value::as_str).unwrap_or("");
            let sha = o
                .get("sha256")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_ascii_lowercase();
            let size = match parse_bounded_size(o.get("size"), Self::MAX_PACKAGE_BYTES) {
                Some(n) => n,
                None => {
                    problems.push(format!("{}: size", manifest.id));
                    continue;
                }
            };
            let repo = o
                .get("repo")
                .and_then(Value::as_str)
                .and_then(Self::normalize_repo)
                .unwrap_or_default();

            if !is_https_url(download) {
                problems.push(format!("{}: the download must be an https link", manifest.id));
                continue;
            }
            if !Self::is_valid_sha256(&sha) {
                problems.push(format!("{}: no SHA-256", manifest.id));
                continue;
            }
            if list.iter().any(|e| e.manifest.id == manifest.id) {
                continue;
            }
            list.push(StoreEntry {
                manifest,
                download: download.to_string(),
                sha256: sha,
                size,
                source: source.to_string(),
                reviewed,
                repo,
            });
        }

        Ok(list)
    }

    /// Parses an `index.json`'s `"themes"` array. Bad entries are reported to `problems` and
    /// skipped; entries with `"type"` != `"theme"` are skipped quietly.
    pub fn parse_themes(
        json: &str,
        source: &str,
        reviewed: bool,
        problems: &mut Vec<String>,
    ) -> Result<Vec<ThemeEntry>, StoreCatalogError> {
        let root: Value = serde_json::from_str(json)?;
        let Some(themes) = root
            .as_object()
            .and_then(|o| o.get("themes"))
            .and_then(Value::as_array)
        else {
            return Ok(Vec::new());
        };

        let mut list: Vec<ThemeEntry> = Vec::new();
        for node in themes {
            let Some(o) = node.as_object() else {
                problems.push("a theme entry is not an object".into());
                continue;
            };
            let kind = o.get("type").and_then(Value::as_str).unwrap_or("theme");
            if kind != "theme" {
                continue;
            }
            let id = o.get("id").and_then(Value::as_str).unwrap_or("");
            if !theme_id_regex().is_match(id) {
                problems.push(format!("theme '{id}': bad id"));
                continue;
            }
            let name = o.get("name").and_then(Value::as_str).unwrap_or("").trim();
            if name.is_empty() || name.chars().count() > 80 {
                problems.push(format!("theme {id}: name"));
                continue;
            }
            let author = o.get("author").and_then(Value::as_str).unwrap_or("").trim();
            let version = o.get("version").and_then(Value::as_str).unwrap_or("").trim();
            let download = o.get("download").and_then(Value::as_str).unwrap_or("");
            let preview = o.get("preview").and_then(Value::as_str).unwrap_or("");
            let sha = o
                .get("sha256")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_ascii_lowercase();
            let size = match parse_bounded_size(o.get("size"), Self::MAX_THEME_PACK_BYTES) {
                Some(n) => n,
                None => {
                    problems.push(format!("theme {id}: size"));
                    continue;
                }
            };

            if !is_https_url(download) {
                problems.push(format!("theme {id}: the download must be an https link"));
                continue;
            }
            if !preview.is_empty() && !is_https_url(preview) {
                problems.push(format!("theme {id}: the preview must be an https link"));
                continue;
            }
            if !Self::is_valid_sha256(&sha) {
                problems.push(format!("theme {id}: no SHA-256"));
                continue;
            }
            if list.iter().any(|e| e.id == id) {
                continue;
            }
            list.push(ThemeEntry {
                id: id.to_string(),
                name: name.to_string(),
                author: author.to_string(),
                version: version.to_string(),
                preview: preview.to_string(),
                download: download.to_string(),
                sha256: sha,
                size,
                source: source.to_string(),
                reviewed,
            });
        }
        Ok(list)
    }

    /// Parses a third-party module GitHub repository (`plugin.json` + latest GitHub release JSON).
    pub fn parse_module_repo(
        repo: &str,
        plugin_json: &str,
        release_json: &str,
    ) -> Result<StoreEntry, StoreCatalogError> {
        let manifest = PluginManifest::parse(plugin_json, false)
            .map_err(|e| StoreCatalogError::Format(e.to_string()))?;
        let release: Value = serde_json::from_str(release_json)?;
        let Some(assets) = release
            .as_object()
            .and_then(|o| o.get("assets"))
            .and_then(Value::as_array)
        else {
            return Err(StoreCatalogError::Format(format!("{repo}: no release")));
        };

        for asset in assets.iter().filter_map(Value::as_object) {
            let name = asset.get("name").and_then(Value::as_str).unwrap_or("");
            if strip_ascii_suffix_ignore_case(name, ".nekoplugin").is_none() {
                continue;
            }
            let digest = asset.get("digest").and_then(Value::as_str).unwrap_or("");
            let Some(raw_hex) = strip_ascii_prefix_ignore_case(digest, "sha256:") else {
                return Err(StoreCatalogError::Format(format!(
                    "{repo}: the release gives no SHA-256 for {name}"
                )));
            };
            let sha = raw_hex.to_ascii_lowercase();
            if !Self::is_valid_sha256(&sha) {
                return Err(StoreCatalogError::Format(format!(
                    "{repo}: the release gives no SHA-256 for {name}"
                )));
            }
            let url = asset
                .get("browser_download_url")
                .and_then(Value::as_str)
                .unwrap_or("");
            if strip_ascii_prefix_ignore_case(url, "https://github.com/").is_none() {
                return Err(StoreCatalogError::Format(format!("{repo}: download link")));
            }
            let Some(size) = parse_bounded_size(asset.get("size"), Self::MAX_PACKAGE_BYTES) else {
                return Err(StoreCatalogError::Format(format!("{repo}: size")));
            };
            return Ok(StoreEntry {
                manifest,
                download: url.to_string(),
                sha256: sha,
                size,
                source: repo.to_string(),
                reviewed: false,
                repo: repo.to_string(),
            });
        }

        Err(StoreCatalogError::Format(format!(
            "{repo}: the latest release has no .nekoplugin"
        )))
    }

    /// Finds a plugin package entry by plugin ID.
    pub fn find_package<'a>(entries: &'a [StoreEntry], id: &str) -> Option<&'a StoreEntry> {
        entries.iter().find(|e| e.manifest.id == id)
    }

    /// Finds a theme package entry by theme ID.
    pub fn find_theme<'a>(themes: &'a [ThemeEntry], id: &str) -> Option<&'a ThemeEntry> {
        themes.iter().find(|t| t.id == id)
    }

    /// True when `hex` is a valid 64-character hexadecimal SHA-256 string (case-insensitive).
    pub fn is_valid_sha256(hex: &str) -> bool {
        hex64_regex().is_match(&hex.to_ascii_lowercase())
    }

    /// Verifies that `data`'s SHA-256 matches `expected_hex` (case-insensitive 64-char hex).
    pub fn verify_bytes_sha256(data: &[u8], expected_hex: &str) -> bool {
        let expected = expected_hex.trim().to_ascii_lowercase();
        Self::is_valid_sha256(&expected) && sha256_hex(data) == expected
    }

    /// Verifies that a file on disk matches `expected_hex` (case-insensitive 64-char hex).
    pub fn verify_file_sha256(path: &Path, expected_hex: &str) -> io::Result<bool> {
        let expected = expected_hex.trim().to_ascii_lowercase();
        if !Self::is_valid_sha256(&expected) {
            return Ok(false);
        }
        Ok(sha256_file(path)? == expected)
    }

    /// Builds the official store submission issue URL for `manifest` and its package `sha256`.
    pub fn submit_url(manifest: &PluginManifest, sha256: &str) -> String {
        fn percent_encode(s: &str) -> String {
            let mut out = String::with_capacity(s.len());
            for &b in s.as_bytes() {
                if b.is_ascii_alphanumeric() || matches!(b, b'-' | b'_' | b'.' | b'~') {
                    out.push(b as char);
                } else {
                    out.push_str(&format!("%{b:02X}"));
                }
            }
            out
        }
        let title = format!("Submit {} {}", manifest.id, manifest.version);
        format!(
            "https://github.com/{}/issues/new?template=submit.yml&title={}&id={}&version={}&sha256={}",
            Self::OFFICIAL_REPO,
            percent_encode(&title),
            percent_encode(&manifest.id),
            percent_encode(&manifest.version),
            sha256,
        )
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine as _;
    use p256::ecdsa::{signature::Signer, DerSignature, SigningKey};
    use p256::pkcs8::EncodePublicKey;

    fn test_dir(name: &str) -> PathBuf {
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("../../target/test-tmp")
            .join(format!("modules-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).expect("create modules test directory");
        dir
    }

    const V2_PLUGIN_JSON: &str = r#"{
      "api": 2,
      "id": "org.example.echo",
      "name": { "en": "Echo Share", "zh": "回声互传" },
      "description": "A sample",
      "version": "1.0.0",
      "kind": "transport",
      "category": "protocol",
      "minNekodrop": "2.0.0",
      "entry": { "type": "python", "script": "bridge.py" },
      "permissions": ["lan", "send-files", "notify"],
      "firewall": ["tcp:49152-49160", "udp:5683"],
      "publisher": "Example"
    }"#;

    // ---- Modules tests ----

    #[test]
    fn modules_constants_and_unmanaged_default() {
        assert_eq!(Modules::ALL.len(), 13);
        assert_eq!(Modules::VIEWS, &["radar", "list", "grid"]);

        let dir = test_dir("missing-file");
        let state = load_enabled_modules(&dir.join("modules.json"));
        assert!(!state.is_managed());
        for m in Modules::ALL {
            assert!(state.has(m), "unmanaged install should enable {m}");
        }
        assert_eq!(state.resolve_view(Some("grid")), "grid");
    }

    #[test]
    fn load_and_save_enabled_modules_round_trip_and_view_fallback() {
        let dir = test_dir("round-trip");
        let path = dir.join("modules.json");

        // Saving without any view must force "radar" in and keep Modules::ALL order.
        let saved = save_enabled_modules(&path, &["themes", "QuickShare", "unknown", "themes"])
            .expect("save modules.json");
        assert_eq!(saved, vec!["quickshare", "themes", "radar"]);

        let mut loaded = load_enabled_modules(&path);
        assert!(loaded.is_managed());
        assert!(loaded.has(Modules::QUICK_SHARE));
        assert!(loaded.has(Modules::THEMES));
        assert!(loaded.has(Modules::VIEW_RADAR));
        assert!(!loaded.has(Modules::HUAWEI));
        assert!(!loaded.has(Modules::CLASH));
        assert_eq!(loaded.installed_views(), vec!["radar"]);
        assert_eq!(loaded.resolve_view(Some("list")), "radar");
        assert_eq!(loaded.resolve_view(Some("radar")), "radar");

        // clash_auto turns on Clash without listing it in modules.json.
        loaded.set_clash_auto(true);
        assert!(loaded.has(Modules::CLASH));
        assert!(!loaded.listed(Modules::CLASH));

        // apply_to_settings disables uninstalled modules.
        let mut settings = Settings::default();
        settings.quick_share_on = true;
        settings.huawei_share_on = true;
        settings.finder_look = true;
        loaded.apply_to_settings(&mut settings);
        assert!(settings.quick_share_on);
        assert!(!settings.huawei_share_on);
        assert!(!settings.finder_look);

        // Corrupt JSON falls back to unmanaged (everything enabled).
        fs::write(&path, "{ not valid json").unwrap();
        let broken = load_enabled_modules(&path);
        assert!(!broken.is_managed());
        assert!(broken.has(Modules::HUAWEI));
    }

    // ---- ModuleDialog & ModuleDialogGate tests (matching PluginSelfTest.cs) ----

    fn dialog_error(json: &str) -> String {
        match ModuleDialog::parse_json(json) {
            Ok(_) => String::new(),
            Err(e) => e.to_string(),
        }
    }

    #[test]
    fn module_dialog_parsing_and_sanitization() {
        let ask = ModuleDialog::parse_json(
            r#"{"title": " Pair\nnow? ", "text": "a\r\nb\u202Ec\u0007\u2066d\u2069", "buttons": ["No", "Yes"], "input": {"label": "Code", "maxLength": 6, "value": "12345678"}}"#,
        )
        .expect("valid dialog");
        assert_eq!(ask.title, "Pair now?");
        assert_eq!(ask.text, "a\nbcd");
        assert_eq!(ask.buttons, vec!["No", "Yes"]);
        assert_eq!(
            ask.input,
            Some(ModuleDialogInput {
                label: "Code".into(),
                value: "123456".into(),
                max_length: 6,
            })
        );

        assert_eq!(dialog_error(r#"{"title": "x"}"#), "");
        assert_eq!(dialog_error(r#"{"text": "x"}"#), "title is missing");

        assert!(!dialog_error(r#"{"title": "x", "buttons": []}"#).is_empty());
        assert!(!dialog_error(r#"{"title": "x", "buttons": ["1", "2", "3", "4"]}"#).is_empty());
        assert!(!dialog_error(r#"{"title": "x", "buttons": [" "]}"#).is_empty());
        assert!(!dialog_error(r#"{"title": "x", "buttons": "OK"}"#).is_empty());

        assert!(!dialog_error(r#"{"title": 1}"#).is_empty());
        assert!(!dialog_error(r#"{"title": "x", "input": true}"#).is_empty());
        assert!(!dialog_error(r#"{"title": "x", "input": {"maxLength": 0}}"#).is_empty());
        assert!(!dialog_error(r#"{"title": "x", "input": {"maxLength": 201}}"#).is_empty());

        let long_args = json!({
            "title": "x".repeat(99),
            "text": "y".repeat(5000),
        });
        let cut = ModuleDialog::parse_value(&long_args).unwrap();
        assert_eq!(cut.title.len(), ModuleDialog::MAX_TITLE);
        assert_eq!(cut.text.len(), ModuleDialog::MAX_TEXT);
    }

    #[test]
    fn module_dialog_gate_rate_limits() {
        let gate = ModuleDialogGate::new();
        assert_eq!(gate.enter(5000), Ok(()));
        assert_eq!(gate.enter(9000), Err("busy"));

        gate.leave(5100, true);
        assert_eq!(gate.enter(5200), Err("too often"));
        assert_eq!(gate.enter(6000), Ok(()));

        gate.leave(7000, false);
        assert_eq!(gate.enter(36_000), Err("too often"));
        assert_eq!(gate.enter(37_000), Ok(()));
    }

    // ---- StoreCatalog tests (matching PluginSelfTest.cs) ----

    #[test]
    fn store_catalog_signature_verification_official_and_synthetic_p256() {
        let signed = b"nekodrop-store selftest\n";
        let primary_sig = "MEUCIQDbCc/SNFMUBy93+EqKf35LV8oSpFMGAFp2QIftCKoh3AIgONigVMAWqDK5Au2Wsq31Da77pBNI3d9iSLPSpIMefWo=";
        let backup_sig = "MEQCICAmL4FVQfJy/NJ05DNxB2SQ6lZm3ZJ65oRb9OviH3ElAiASX0ZkEOIgK7mu7qvJgwv7BvYZZTbDhRbaGZU/lt/g4w==";

        assert!(StoreCatalog::verify(signed, primary_sig, None));
        assert!(!StoreCatalog::verify(b"nekodrop-store selftesT\n", primary_sig, None));
        assert!(!StoreCatalog::verify(signed, "bm90IGEgc2lnbmF0dXJl", None));
        assert!(StoreCatalog::verify(signed, backup_sig, None));
        assert!(StoreCatalog::verify(
            signed,
            &format!("bm90IGEgc2lnbmF0dXJl\n{backup_sig}\n"),
            None
        ));
        assert!(!StoreCatalog::verify(
            signed,
            backup_sig,
            Some(&[StoreCatalog::public_keys()[0]])
        ));
        assert_eq!(StoreCatalog::public_keys().len(), 2);

        // Fresh P-256 keypair signing a complete official index JSON.
        let signing_key = SigningKey::from_slice(&[7u8; 32]).unwrap();
        let spki_der = signing_key
            .verifying_key()
            .to_public_key_der()
            .unwrap();
        let pub_b64 = base64::engine::general_purpose::STANDARD.encode(spki_der.as_bytes());
        let sha = "a".repeat(64);
        let index_json = format!(
            r#"{{ "format": 1, "plugins": [
                {{ "manifest": {V2_PLUGIN_JSON}, "download": "https://github.com/x/y/releases/download/t/a.nekoplugin", "sha256": "{sha}", "size": 42 }}
            ] }}"#
        );
        let sig: DerSignature = signing_key.sign(index_json.as_bytes());
        let sig_b64 = base64::engine::general_purpose::STANDARD.encode(sig.as_bytes());

        let parsed = StoreCatalog::verify_official_index(
            index_json.as_bytes(),
            &sig_b64,
            Some(&[pub_b64.as_str()]),
        )
        .expect("verified official index");
        assert_eq!(parsed.entries.len(), 1);
        assert!(parsed.entries[0].reviewed);
        assert_eq!(
            StoreCatalog::find_package(&parsed.entries, "org.example.echo")
                .map(|e| e.size),
            Some(42)
        );

        assert!(matches!(
            StoreCatalog::verify_official_index(
                b"tampered",
                &sig_b64,
                Some(&[pub_b64.as_str()]),
            ),
            Err(StoreCatalogError::BadSignature)
        ));
    }

    #[test]
    fn store_catalog_normalize_repo_and_parse_index_themes_and_module_repo() {
        assert_eq!(
            StoreCatalog::normalize_repo("https://github.com/someone/my-module.git").as_deref(),
            Some("someone/my-module")
        );
        assert_eq!(
            StoreCatalog::normalize_repo("github.com/Owner/Repo/").as_deref(),
            Some("Owner/Repo")
        );
        assert_eq!(StoreCatalog::normalize_repo("../evil"), None);
        assert_eq!(StoreCatalog::normalize_repo("a/b/c"), None);

        let a64 = "a".repeat(64);
        let c64 = "c".repeat(64);
        let index = format!(
            r#"{{ "format": 1, "plugins": [
              {{ "manifest": {V2_PLUGIN_JSON}, "download": "https://github.com/x/y/releases/download/t/a.nekoplugin", "sha256": "{a64}", "size": 10 }},
              {{ "manifest": {V2_PLUGIN_JSON}, "download": "http://insecure/a.nekoplugin", "sha256": "{a64}" }},
              {{ "manifest": {{ "id": "bad" }} }}
            ] }}"#
        );
        let mut problems = Vec::new();
        let listed = StoreCatalog::parse_index(&index, StoreCatalog::OFFICIAL, true, &mut problems)
            .expect("parse index");
        assert_eq!(listed.len(), 1);
        assert!(listed[0].reviewed);
        assert_eq!(listed[0].manifest.id, "org.example.echo");
        assert_eq!(problems.len(), 2);

        let with_themes = format!(
            r#"{{ "format": 1, "plugins": [
              {{ "type": "something-new", "anything": 1 }},
              {{ "manifest": {V2_PLUGIN_JSON}, "download": "https://github.com/x/y/releases/download/t/a.nekoplugin", "sha256": "{a64}", "size": 10 }}
            ], "themes": [
              {{ "type": "theme", "id": "sakura", "name": "Sakura", "author": "someone", "version": "1.0",
                 "preview": "https://raw.githubusercontent.com/zheznanohana/nekodrop-store/main/themes/sakura/preview.png",
                 "download": "https://raw.githubusercontent.com/zheznanohana/nekodrop-store/main/themes/sakura/sakura.nekotheme",
                 "sha256": "{c64}", "size": 1234 }},
              {{ "type": "theme", "id": "Bad Id", "name": "x", "download": "https://a/b", "sha256": "{c64}" }},
              {{ "type": "theme", "id": "insecure", "name": "x", "download": "http://a/b", "sha256": "{c64}" }},
              {{ "type": "palette", "id": "later-kind" }}
            ] }}"#
        );
        problems.clear();
        let mods = StoreCatalog::parse_index(&with_themes, StoreCatalog::OFFICIAL, true, &mut problems)
            .unwrap();
        assert_eq!(mods.len(), 1);
        assert!(problems.is_empty());

        let themes =
            StoreCatalog::parse_themes(&with_themes, StoreCatalog::OFFICIAL, true, &mut problems)
                .unwrap();
        assert_eq!(themes.len(), 1);
        assert_eq!(themes[0].id, "sakura");
        assert_eq!(themes[0].sha256, c64);
        assert!(themes[0].reviewed);
        assert!(themes[0].preview.ends_with("preview.png"));
        assert_eq!(problems.len(), 2);
        assert!(StoreCatalog::find_theme(&themes, "sakura").is_some());
        assert!(StoreCatalog::find_theme(&themes, "missing").is_none());

        // Themes-only catalog is valid for parse_index (returns 0 plugins).
        let mut p2 = Vec::new();
        assert!(StoreCatalog::parse_index(r#"{ "themes": [] }"#, "a/b", false, &mut p2)
            .unwrap()
            .is_empty());
        assert!(StoreCatalog::parse_themes(&index, StoreCatalog::OFFICIAL, true, &mut p2)
            .unwrap()
            .is_empty());

        // Module repository release parsing.
        let b64_upper = "B".repeat(64);
        let release = format!(
            r#"{{ "assets": [ {{ "name": "x.nekoplugin", "browser_download_url": "https://github.com/a/b/releases/download/v1/x.nekoplugin", "size": 5, "digest": "sha256:{b64_upper}" }} ] }}"#
        );
        let from_repo =
            StoreCatalog::parse_module_repo("a/b", V2_PLUGIN_JSON, &release).unwrap();
        assert!(!from_repo.reviewed);
        assert_eq!(from_repo.source, "a/b");
        assert_eq!(from_repo.sha256, "b".repeat(64));
    }

    #[test]
    fn store_catalog_sha256_validation_bytes_and_file() {
        let payload = b"nekodrop package payload";
        let digest = sha256_hex(payload);
        assert!(StoreCatalog::verify_bytes_sha256(payload, &digest));
        assert!(StoreCatalog::verify_bytes_sha256(
            payload,
            &digest.to_ascii_uppercase()
        ));
        assert!(!StoreCatalog::verify_bytes_sha256(b"tampered", &digest));
        assert!(!StoreCatalog::verify_bytes_sha256(payload, "not-hex"));

        let dir = test_dir("sha256");
        let file = dir.join("pkg.nekoplugin");
        fs::write(&file, payload).unwrap();
        assert!(StoreCatalog::verify_file_sha256(&file, &digest).unwrap());
        assert!(!StoreCatalog::verify_file_sha256(&file, &"0".repeat(64)).unwrap());
    }
}
