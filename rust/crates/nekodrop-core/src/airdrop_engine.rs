// SPDX-License-Identifier: GPL-2.0-only
//! AirDrop child-process supervisor managing `airdrop/engine.py`, mirroring
//! `app/NekoDrop.Core/Protocols/Engine.cs`.
//!
//! Communicates via newline-delimited JSON on stdin (`{"do": ...}`) and stdout
//! (event JSON objects), forwards stderr and non-JSON stdout lines to a log
//! channel, and enforces a graceful 3-second quit handshake before killing.

use crate::settings::Settings;
use base64::Engine as _;
use serde_json::{json, Map, Value};
use std::ffi::OsStr;
use std::fs;
use std::io;
use std::path::{Path, PathBuf};
use std::process::Stdio;
use std::sync::atomic::{AtomicBool, AtomicU64, Ordering};
use std::sync::Arc;
use std::time::Duration;
use thiserror::Error;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::process::{Child, ChildStdin, Command};
use tokio::sync::{mpsc, Mutex};
use tokio::task::JoinHandle;
use tracing::debug;
use uuid::Uuid;

/// Default graceful shutdown wait before force-killing `engine.py`.
pub const DEFAULT_STOP_GRACE: Duration = Duration::from_secs(3);
/// Maximum time to drain buffered stdout/stderr lines after process exit.
pub const DEFAULT_DRAIN_GRACE: Duration = Duration::from_secs(1);
/// Minimum and maximum raw bytes accepted for a send-file preview icon (`Engine.cs`).
pub const MIN_ICON_BYTES: usize = 16;
pub const MAX_ICON_BYTES: usize = 98_304;

static NEXT_INSTANCE_ID: AtomicU64 = AtomicU64::new(1);

#[derive(Debug, Error)]
pub enum AirdropError {
    #[error("Python not found")]
    PythonNotFound,
    #[error("airdrop\\engine.py not found")]
    ScriptNotFound,
    #[error("failed to prepare save folder or spawn engine: {0}")]
    Io(#[from] io::Error),
    #[error("the previous engine did not exit")]
    StopTimeout,
}

/// Snapshot of user settings captured before launching `airdrop/engine.py`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AirdropOptions {
    pub device_name: String,
    pub save_folder: PathBuf,
    pub ask: bool,
    pub service_id: String,
    pub media_format: String,
    pub apple_id_on: bool,
    pub receive: String,
    pub preserve_timestamps: bool,
    /// Optional Apple ID identity directory containing `certificate.der`,
    /// `key.pk8.der`, and `validation_record.cms`.
    pub identity_dir: Option<PathBuf>,
}

impl AirdropOptions {
    /// Captures options from [`Settings`], ensuring a 12-hex-char `service_id`.
    pub fn from_settings(
        settings: &mut Settings,
        preserve_timestamps: bool,
        identity_dir: Option<PathBuf>,
    ) -> Self {
        ensure_service_id(&mut settings.service_id);
        Self {
            device_name: settings.device_name.clone(),
            save_folder: PathBuf::from(&settings.save_folder),
            ask: settings.ask,
            service_id: settings.service_id.clone(),
            media_format: settings.media_format.clone(),
            apple_id_on: settings.apple_id_on,
            receive: settings.receive.clone(),
            preserve_timestamps,
            identity_dir,
        }
    }
}

/// Fully resolved child-process launch specification for `airdrop/engine.py`.
#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AirdropLaunchSpec {
    pub program: PathBuf,
    pub args: Vec<String>,
    pub working_dir: PathBuf,
    pub env: Vec<(String, String)>,
    pub save_folder: Option<PathBuf>,
}

/// Generates a random 12-character lowercase hex AirDrop mDNS service ID.
pub fn generate_service_id() -> String {
    let bytes = Uuid::new_v4();
    hex::encode(&bytes.as_bytes()[..6])
}

/// Ensures `service_id` is 12 characters long, generating a fresh one if not.
/// Returns `true` when `service_id` was regenerated.
pub fn ensure_service_id(service_id: &mut String) -> bool {
    if service_id.len() == 12 {
        false
    } else {
        *service_id = generate_service_id();
        true
    }
}

/// True when `identity_dir` holds all three required Apple ID identity files
/// (`certificate.der`, `key.pk8.der`, `validation_record.cms`).
pub fn has_apple_identity(identity_dir: &Path) -> bool {
    identity_dir.join("certificate.der").is_file()
        && identity_dir.join("key.pk8.der").is_file()
        && identity_dir.join("validation_record.cms").is_file()
}

/// Locates the bundled Python (`{app_root}/python/python.exe`) or the first non-WindowsApps
/// Python executable on `PATH`.
pub fn find_python(app_root: &Path) -> Option<PathBuf> {
    let path_env = std::env::var_os("PATH");
    find_python_with_path(app_root, path_env.as_deref())
}

/// Testable variant of [`find_python`] accepting an explicit `PATH` value.
pub fn find_python_with_path(app_root: &Path, path_env: Option<&OsStr>) -> Option<PathBuf> {
    let bundled = app_root.join("python").join("python.exe");
    if bundled.is_file() {
        return Some(bundled);
    }

    let raw = path_env?;
    let exe_names: &[&str] = if cfg!(windows) {
        &["python.exe"]
    } else {
        &["python3", "python", "python.exe"]
    };

    for dir in std::env::split_paths(raw) {
        let dir_str = dir.to_string_lossy();
        let trimmed = dir_str.trim();
        if trimmed.is_empty() {
            continue;
        }
        let dir_path = Path::new(trimmed);
        for exe in exe_names {
            let candidate = dir_path.join(exe);
            let candidate_str = candidate.to_string_lossy();
            if candidate.is_file()
                && !candidate_str
                    .to_ascii_lowercase()
                    .contains("windowsapps")
            {
                return Some(candidate);
            }
        }
    }
    None
}

/// Locates `airdrop/engine.py` relative to `app_root` (bundled first, then dev checkout).
pub fn find_engine_script(app_root: &Path) -> Option<PathBuf> {
    let candidates = [
        app_root.join("airdrop").join("engine.py"),
        app_root
            .join("..")
            .join("..")
            .join("..")
            .join("..")
            .join("..")
            .join("third_party")
            .join("winawdl")
            .join("airdrop")
            .join("engine.py"),
    ];
    candidates.into_iter().find(|p| p.is_file())
}

/// Constructs CLI arguments and environment variables matching `Engine.Launch`.
pub fn build_launch_spec(
    app_root: &Path,
    python: PathBuf,
    script: PathBuf,
    options: &AirdropOptions,
    base_path_env: Option<&str>,
) -> AirdropLaunchSpec {
    let mut args = vec![
        "-u".to_string(),
        script.to_string_lossy().into_owned(),
        "--name".to_string(),
        options.device_name.clone(),
        "--outdir".to_string(),
        options.save_folder.to_string_lossy().into_owned(),
    ];
    if !options.ask {
        args.push("--take-all".to_string());
    }

    let mut env = Vec::new();
    let openssl = app_root.join("openssl");
    if openssl.is_dir() {
        let existing = base_path_env.unwrap_or("");
        let sep = if cfg!(windows) { ";" } else { ":" };
        let combined = if existing.is_empty() {
            openssl.to_string_lossy().into_owned()
        } else {
            format!("{}{sep}{existing}", openssl.to_string_lossy())
        };
        env.push(("PATH".to_string(), combined));
    }

    env.push(("PYTHONIOENCODING".to_string(), "utf-8".to_string()));
    env.push(("NEKODROP_SERVICE_ID".to_string(), options.service_id.clone()));
    env.push((
        "NEKODROP_PRESERVE_TIMESTAMPS".to_string(),
        if options.preserve_timestamps {
            "1".to_string()
        } else {
            "0".to_string()
        },
    ));
    if options.media_format == "original" {
        env.push(("NEKODROP_MEDIA_MODE".to_string(), "original".to_string()));
    }
    if options.apple_id_on {
        if let Some(dir) = options.identity_dir.as_deref() {
            if has_apple_identity(dir) {
                env.push((
                    "NEKODROP_IDENTITY".to_string(),
                    dir.to_string_lossy().into_owned(),
                ));
                env.push((
                    "NEKODROP_RECEIVE".to_string(),
                    if options.receive == "contacts" {
                        "contacts".to_string()
                    } else {
                        "everyone".to_string()
                    },
                ));
            }
        }
    }

    let working_dir = script
        .parent()
        .map(Path::to_path_buf)
        .unwrap_or_else(|| app_root.to_path_buf());

    AirdropLaunchSpec {
        program: python,
        args,
        working_dir,
        env,
        save_folder: Some(options.save_folder.clone()),
    }
}

/// Commands serialized as JSON lines to `airdrop/engine.py`'s stdin.
#[derive(Debug, Clone, PartialEq, Eq)]
pub enum AirdropCommand {
    Quit,
    Look {
        on: bool,
    },
    Answer {
        id: String,
        accept: bool,
    },
    Cancel {
        id: String,
    },
    SendFiles {
        id: String,
        peer: String,
        files: Vec<String>,
        icon: Option<Vec<u8>>,
    },
    SendUrls {
        id: String,
        peer: String,
        urls: Vec<String>,
    },
    Config {
        name: String,
        folder: String,
        ask: bool,
        preserve_timestamps: bool,
    },
}

impl AirdropCommand {
    pub fn accept(id: impl Into<String>) -> Self {
        Self::Answer {
            id: id.into(),
            accept: true,
        }
    }

    pub fn decline(id: impl Into<String>) -> Self {
        Self::Answer {
            id: id.into(),
            accept: false,
        }
    }

    /// Serializes this command into the exact JSON object wire format expected by `engine.py`.
    pub fn to_json(&self) -> Value {
        match self {
            Self::Quit => json!({ "do": "quit" }),
            Self::Look { on } => json!({ "do": "look", "on": on }),
            Self::Answer { id, accept } => {
                json!({ "do": "answer", "id": id, "accept": accept })
            }
            Self::Cancel { id } => json!({ "do": "cancel", "id": id }),
            Self::SendFiles {
                id,
                peer,
                files,
                icon,
            } => {
                let mut map = Map::new();
                map.insert("do".into(), Value::String("send".into()));
                map.insert("id".into(), Value::String(id.clone()));
                map.insert("peer".into(), Value::String(peer.clone()));
                map.insert(
                    "files".into(),
                    Value::Array(files.iter().cloned().map(Value::String).collect()),
                );
                if let Some(bytes) = icon {
                    if (MIN_ICON_BYTES..=MAX_ICON_BYTES).contains(&bytes.len()) {
                        let b64 = base64::engine::general_purpose::STANDARD.encode(bytes);
                        map.insert("icon".into(), Value::String(b64));
                    }
                }
                Value::Object(map)
            }
            Self::SendUrls { id, peer, urls } => {
                json!({ "do": "send", "id": id, "peer": peer, "urls": urls })
            }
            Self::Config {
                name,
                folder,
                ask,
                preserve_timestamps,
            } => json!({
                "do": "set",
                "name": name,
                "folder": folder,
                "ask": ask,
                "preserveTimestamps": preserve_timestamps,
            }),
        }
    }
}

/// One JSON object event emitted by `airdrop/engine.py` on stdout.
#[derive(Debug, Clone, PartialEq)]
pub struct AirdropEvent {
    pub instance_id: u64,
    pub payload: Map<String, Value>,
}

/// Async child-process supervisor for `airdrop/engine.py`.
pub struct AirdropEngine {
    instance_id: u64,
    child: Option<Child>,
    stdin: Arc<Mutex<Option<ChildStdin>>>,
    retiring: Arc<AtomicBool>,
    exited: Arc<AtomicBool>,
    events_rx: Option<mpsc::Receiver<AirdropEvent>>,
    logs_rx: Option<mpsc::Receiver<String>>,
    stdout_task: Option<JoinHandle<()>>,
    stderr_task: Option<JoinHandle<()>>,
    stop_grace: Duration,
    drain_grace: Duration,
}

impl AirdropEngine {
    /// Discovers Python + `airdrop/engine.py` under `app_root` and spawns the engine.
    pub fn start(app_root: &Path, options: &AirdropOptions) -> Result<Self, AirdropError> {
        let python = find_python(app_root).ok_or(AirdropError::PythonNotFound)?;
        let script = find_engine_script(app_root).ok_or(AirdropError::ScriptNotFound)?;
        let base_path = std::env::var("PATH").ok();
        let spec = build_launch_spec(app_root, python, script, options, base_path.as_deref());
        Self::start_with_spec(&spec)
    }

    /// Spawns the engine from an explicit [`AirdropLaunchSpec`].
    pub fn start_with_spec(spec: &AirdropLaunchSpec) -> Result<Self, AirdropError> {
        if let Some(save_folder) = &spec.save_folder {
            if !save_folder.as_os_str().is_empty() {
                fs::create_dir_all(save_folder)?;
            }
        }

        let mut cmd = Command::new(&spec.program);
        cmd.args(&spec.args)
            .current_dir(&spec.working_dir)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .kill_on_drop(true);

        for (k, v) in &spec.env {
            cmd.env(k, v);
        }

        #[cfg(windows)]
        {
            const CREATE_NO_WINDOW: u32 = 0x0800_0000;
            cmd.creation_flags(CREATE_NO_WINDOW);
        }

        let mut child = cmd.spawn()?;
        let stdin = child.stdin.take();
        let stdout = child.stdout.take();
        let stderr = child.stderr.take();

        let instance_id = NEXT_INSTANCE_ID.fetch_add(1, Ordering::Relaxed);
        let retiring = Arc::new(AtomicBool::new(false));
        let exited = Arc::new(AtomicBool::new(false));

        let (events_tx, events_rx) = mpsc::channel::<AirdropEvent>(256);
        let (logs_tx, logs_rx) = mpsc::channel::<String>(256);

        let stdout_task = stdout.map(|out| {
            let events_tx = events_tx.clone();
            let logs_tx = logs_tx.clone();
            tokio::spawn(async move {
                let mut reader = BufReader::new(out).lines();
                while let Ok(Some(line)) = reader.next_line().await {
                    let trimmed = line.trim();
                    if trimmed.is_empty() {
                        continue;
                    }
                    match serde_json::from_str::<Value>(trimmed) {
                        Ok(Value::Object(payload)) => {
                            let _ = events_tx
                                .send(AirdropEvent {
                                    instance_id,
                                    payload,
                                })
                                .await;
                        }
                        _ => {
                            debug!(target: "airdrop_engine", "{line}");
                            let _ = logs_tx.send(line).await;
                        }
                    }
                }
            })
        });

        let stderr_task = stderr.map(|err| {
            let logs_tx = logs_tx.clone();
            tokio::spawn(async move {
                let mut reader = BufReader::new(err).lines();
                while let Ok(Some(line)) = reader.next_line().await {
                    debug!(target: "airdrop_engine::stderr", "{line}");
                    let _ = logs_tx.send(line).await;
                }
            })
        });

        Ok(Self {
            instance_id,
            child: Some(child),
            stdin: Arc::new(Mutex::new(stdin)),
            retiring,
            exited,
            events_rx: Some(events_rx),
            logs_rx: Some(logs_rx),
            stdout_task,
            stderr_task,
            stop_grace: DEFAULT_STOP_GRACE,
            drain_grace: DEFAULT_DRAIN_GRACE,
        })
    }

    /// Overrides the graceful-stop timeout (defaults to 3 seconds).
    pub fn with_stop_grace(mut self, grace: Duration) -> Self {
        self.stop_grace = grace;
        self
    }

    pub fn instance_id(&self) -> u64 {
        self.instance_id
    }

    pub fn is_current(&self, instance_id: u64) -> bool {
        !self.retiring.load(Ordering::Acquire) && self.instance_id == instance_id
    }

    pub fn is_retiring(&self, instance_id: u64) -> bool {
        self.retiring.load(Ordering::Acquire) && self.instance_id == instance_id
    }

    /// True while the child process has not been retired and has not yet exited.
    pub fn is_running(&mut self) -> bool {
        if self.retiring.load(Ordering::Acquire) || self.exited.load(Ordering::Acquire) {
            return false;
        }
        let Some(child) = self.child.as_mut() else {
            return false;
        };
        match child.try_wait() {
            Ok(None) => true,
            Ok(Some(_)) | Err(_) => {
                self.exited.store(true, Ordering::Release);
                false
            }
        }
    }

    /// Takes ownership of the async JSON event receiver channel.
    pub fn take_events(&mut self) -> Option<mpsc::Receiver<AirdropEvent>> {
        self.events_rx.take()
    }

    /// Takes ownership of the async stderr / non-JSON stdout log receiver channel.
    pub fn take_logs(&mut self) -> Option<mpsc::Receiver<String>> {
        self.logs_rx.take()
    }

    /// Receives the next JSON event if the channel has not been taken.
    pub async fn recv_event(&mut self) -> Option<AirdropEvent> {
        self.events_rx.as_mut()?.recv().await
    }

    /// Receives the next log line if the channel has not been taken.
    pub async fn recv_log(&mut self) -> Option<String> {
        self.logs_rx.as_mut()?.recv().await
    }

    /// Writes a raw JSON command line to the engine's stdin.
    pub async fn send_raw(&self, command: &Value) -> bool {
        if self.retiring.load(Ordering::Acquire) || self.exited.load(Ordering::Acquire) {
            return false;
        }
        let line = format!("{command}\n");
        let mut guard = self.stdin.lock().await;
        if self.retiring.load(Ordering::Acquire) || self.exited.load(Ordering::Acquire) {
            return false;
        }
        let Some(stdin) = guard.as_mut() else {
            return false;
        };
        if stdin.write_all(line.as_bytes()).await.is_err() {
            return false;
        }
        stdin.flush().await.is_ok()
    }

    /// Sends a typed [`AirdropCommand`] to the engine's stdin.
    pub async fn send_command(&self, command: &AirdropCommand) -> bool {
        self.send_raw(&command.to_json()).await
    }

    pub async fn look(&self, on: bool) -> bool {
        self.send_command(&AirdropCommand::Look { on }).await
    }

    pub async fn answer(&self, id: &str, accept: bool) -> bool {
        self.send_command(&AirdropCommand::Answer {
            id: id.to_string(),
            accept,
        })
        .await
    }

    pub async fn accept(&self, id: &str) -> bool {
        self.answer(id, true).await
    }

    pub async fn decline(&self, id: &str) -> bool {
        self.answer(id, false).await
    }

    pub async fn cancel(&self, id: &str) -> bool {
        self.send_command(&AirdropCommand::Cancel { id: id.to_string() })
            .await
    }

    pub async fn send_files(
        &self,
        id: &str,
        peer: &str,
        files: &[String],
        file_icon: Option<&[u8]>,
    ) -> bool {
        self.send_command(&AirdropCommand::SendFiles {
            id: id.to_string(),
            peer: peer.to_string(),
            files: files.to_vec(),
            icon: file_icon.map(|b| b.to_vec()),
        })
        .await
    }

    pub async fn send_urls(&self, id: &str, peer: &str, urls: &[String]) -> bool {
        self.send_command(&AirdropCommand::SendUrls {
            id: id.to_string(),
            peer: peer.to_string(),
            urls: urls.to_vec(),
        })
        .await
    }

    pub async fn apply_config(
        &self,
        name: &str,
        folder: &str,
        ask: bool,
        preserve_timestamps: bool,
    ) -> bool {
        self.send_command(&AirdropCommand::Config {
            name: name.to_string(),
            folder: folder.to_string(),
            ask,
            preserve_timestamps,
        })
        .await
    }

    pub async fn apply_settings(&self, settings: &Settings, preserve_timestamps: bool) -> bool {
        self.apply_config(
            &settings.device_name,
            &settings.save_folder,
            settings.ask,
            preserve_timestamps,
        )
        .await
    }

    /// Retires the running engine, sends `{"do":"quit"}` without letting a backed-up
    /// stdin pipe delay the 3-second deadline, falls back to killing the process, and
    /// drains stdout/stderr for up to 1 second.
    pub async fn stop(&mut self) -> Result<bool, AirdropError> {
        let Some(mut child) = self.child.take() else {
            return Ok(false);
        };
        self.retiring.store(true, Ordering::Release);

        let already_exited = matches!(child.try_wait(), Ok(Some(_)));
        if !already_exited {
            let stdin_arc = Arc::clone(&self.stdin);
            let quit_task = tokio::spawn(async move {
                let mut guard = stdin_arc.lock().await;
                if let Some(mut stdin) = guard.take() {
                    let _ = stdin.write_all(b"{\"do\":\"quit\"}\n").await;
                    let _ = stdin.flush().await;
                }
            });

            if tokio::time::timeout(self.stop_grace, child.wait())
                .await
                .is_err()
            {
                let _ = child.kill().await;
                if tokio::time::timeout(self.stop_grace, child.wait())
                    .await
                    .is_err()
                {
                    quit_task.abort();
                    return Err(AirdropError::StopTimeout);
                }
            }

            let _ = tokio::time::timeout(Duration::from_millis(200), quit_task).await;
        } else {
            let _ = self.stdin.lock().await.take();
        }

        self.exited.store(true, Ordering::Release);

        if let Some(task) = self.stdout_task.take() {
            let _ = tokio::time::timeout(self.drain_grace, task).await;
        }
        if let Some(task) = self.stderr_task.take() {
            let _ = tokio::time::timeout(self.drain_grace, task).await;
        }

        Ok(true)
    }
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::ffi::OsString;

    fn test_dir(name: &str) -> PathBuf {
        let dir = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("../../target/test-tmp")
            .join(format!("airdrop-engine-{name}-{}", std::process::id()));
        let _ = fs::remove_dir_all(&dir);
        fs::create_dir_all(&dir).expect("create airdrop_engine test directory");
        dir
    }

    #[test]
    fn service_id_generation_and_preservation() {
        let mut id = String::new();
        assert!(ensure_service_id(&mut id));
        assert_eq!(id.len(), 12);
        assert!(id.chars().all(|c| c.is_ascii_hexdigit() && !c.is_ascii_uppercase()));

        let existing = id.clone();
        assert!(!ensure_service_id(&mut id));
        assert_eq!(id, existing);

        let mut bad = "short".to_string();
        assert!(ensure_service_id(&mut bad));
        assert_eq!(bad.len(), 12);
    }

    #[test]
    fn python_and_script_discovery_respects_bundled_and_skips_windowsapps() {
        let root = test_dir("discovery");
        let fake_apps = root.join("Microsoft").join("WindowsApps");
        let fake_py_dir = root.join("py312");
        fs::create_dir_all(&fake_apps).unwrap();
        fs::create_dir_all(&fake_py_dir).unwrap();
        fs::write(fake_apps.join("python.exe"), b"").unwrap();
        fs::write(fake_py_dir.join("python.exe"), b"").unwrap();

        let path_val = std::env::join_paths([&fake_apps, &fake_py_dir]).unwrap();
        let found = find_python_with_path(&root, Some(&path_val)).expect("python on PATH");
        assert_eq!(found, fake_py_dir.join("python.exe"));

        // Bundled python takes precedence over PATH.
        let bundled_dir = root.join("python");
        fs::create_dir_all(&bundled_dir).unwrap();
        let bundled_py = bundled_dir.join("python.exe");
        fs::write(&bundled_py, b"").unwrap();
        assert_eq!(
            find_python_with_path(&root, Some(&path_val)),
            Some(bundled_py)
        );

        // WindowsApps-only PATH yields None when bundled python is absent.
        let empty_root = test_dir("discovery-none");
        let only_apps = OsString::from(fake_apps.as_os_str());
        assert_eq!(find_python_with_path(&empty_root, Some(&only_apps)), None);

        // Engine script discovery.
        assert_eq!(find_engine_script(&root), None);
        let airdrop_dir = root.join("airdrop");
        fs::create_dir_all(&airdrop_dir).unwrap();
        let script = airdrop_dir.join("engine.py");
        fs::write(&script, b"").unwrap();
        assert_eq!(find_engine_script(&root), Some(script));
    }

    #[test]
    fn build_launch_spec_matches_engine_cs_cli_and_env() {
        let root = test_dir("launch-spec");
        let openssl_dir = root.join("openssl");
        let id_dir = root.join("identity");
        fs::create_dir_all(&openssl_dir).unwrap();
        fs::create_dir_all(&id_dir).unwrap();
        fs::write(id_dir.join("certificate.der"), b"cert").unwrap();
        fs::write(id_dir.join("key.pk8.der"), b"key").unwrap();
        fs::write(id_dir.join("validation_record.cms"), b"cms").unwrap();

        let script = root.join("airdrop").join("engine.py");
        let opts = AirdropOptions {
            device_name: "Studio PC".into(),
            save_folder: root.join("Downloads"),
            ask: false,
            service_id: "0123456789ab".into(),
            media_format: "original".into(),
            apple_id_on: true,
            receive: "contacts".into(),
            preserve_timestamps: true,
            identity_dir: Some(id_dir.clone()),
        };

        let spec = build_launch_spec(
            &root,
            root.join("python").join("python.exe"),
            script.clone(),
            &opts,
            Some(r"C:\Windows\System32"),
        );

        assert_eq!(spec.args[0], "-u");
        assert_eq!(spec.args[1], script.to_string_lossy());
        assert_eq!(spec.args[2], "--name");
        assert_eq!(spec.args[3], "Studio PC");
        assert_eq!(spec.args[4], "--outdir");
        assert_eq!(spec.args[5], opts.save_folder.to_string_lossy());
        assert_eq!(spec.args[6], "--take-all");
        assert_eq!(spec.working_dir, root.join("airdrop"));

        let env_map: std::collections::HashMap<_, _> = spec.env.into_iter().collect();
        assert_eq!(env_map.get("PYTHONIOENCODING").map(String::as_str), Some("utf-8"));
        assert_eq!(
            env_map.get("NEKODROP_SERVICE_ID").map(String::as_str),
            Some("0123456789ab")
        );
        assert_eq!(
            env_map.get("NEKODROP_PRESERVE_TIMESTAMPS").map(String::as_str),
            Some("1")
        );
        assert_eq!(
            env_map.get("NEKODROP_MEDIA_MODE").map(String::as_str),
            Some("original")
        );
        assert_eq!(
            env_map.get("NEKODROP_IDENTITY").map(String::as_str),
            Some(id_dir.to_string_lossy().as_ref())
        );
        assert_eq!(
            env_map.get("NEKODROP_RECEIVE").map(String::as_str),
            Some("contacts")
        );
        assert!(env_map
            .get("PATH")
            .unwrap()
            .starts_with(openssl_dir.to_string_lossy().as_ref()));

        // With ask=true, compatible media, apple_id_on=false: no --take-all, no media/identity env.
        let opts2 = AirdropOptions {
            ask: true,
            media_format: "compatible".into(),
            apple_id_on: false,
            preserve_timestamps: false,
            ..opts
        };
        let spec2 = build_launch_spec(&root, PathBuf::from("python.exe"), script, &opts2, None);
        assert!(!spec2.args.contains(&"--take-all".to_string()));
        let env2: std::collections::HashMap<_, _> = spec2.env.into_iter().collect();
        assert_eq!(
            env2.get("NEKODROP_PRESERVE_TIMESTAMPS").map(String::as_str),
            Some("0")
        );
        assert!(!env2.contains_key("NEKODROP_MEDIA_MODE"));
        assert!(!env2.contains_key("NEKODROP_IDENTITY"));
    }

    #[test]
    fn command_serialization_matches_wire_protocol() {
        assert_eq!(AirdropCommand::Quit.to_json(), json!({"do": "quit"}));
        assert_eq!(
            AirdropCommand::Look { on: true }.to_json(),
            json!({"do": "look", "on": true})
        );
        assert_eq!(
            AirdropCommand::accept("req1").to_json(),
            json!({"do": "answer", "id": "req1", "accept": true})
        );
        assert_eq!(
            AirdropCommand::decline("req2").to_json(),
            json!({"do": "answer", "id": "req2", "accept": false})
        );
        assert_eq!(
            AirdropCommand::Cancel { id: "tx1".into() }.to_json(),
            json!({"do": "cancel", "id": "tx1"})
        );
        assert_eq!(
            AirdropCommand::SendUrls {
                id: "u1".into(),
                peer: "iphone".into(),
                urls: vec!["https://example.org".into()],
            }
            .to_json(),
            json!({"do": "send", "id": "u1", "peer": "iphone", "urls": ["https://example.org"]})
        );
        assert_eq!(
            AirdropCommand::Config {
                name: "Desk".into(),
                folder: r"C:\Drop".into(),
                ask: true,
                preserve_timestamps: false,
            }
            .to_json(),
            json!({"do": "set", "name": "Desk", "folder": r"C:\Drop", "ask": true, "preserveTimestamps": false})
        );

        // SendFiles icon is included iff 16..=98_304 bytes.
        let small = AirdropCommand::SendFiles {
            id: "f1".into(),
            peer: "p1".into(),
            files: vec!["a.txt".into()],
            icon: Some(vec![1u8; 8]),
        }
        .to_json();
        assert!(small.get("icon").is_none());

        let valid_icon = vec![0xABu8; 32];
        let with_icon = AirdropCommand::SendFiles {
            id: "f2".into(),
            peer: "p1".into(),
            files: vec!["a.txt".into()],
            icon: Some(valid_icon.clone()),
        }
        .to_json();
        assert_eq!(
            with_icon.get("icon").and_then(Value::as_str),
            Some(base64::engine::general_purpose::STANDARD.encode(&valid_icon).as_str())
        );

        let too_big = AirdropCommand::SendFiles {
            id: "f3".into(),
            peer: "p1".into(),
            files: vec!["a.txt".into()],
            icon: Some(vec![0u8; MAX_ICON_BYTES + 1]),
        }
        .to_json();
        assert!(too_big.get("icon").is_none());
    }

    #[cfg(windows)]
    fn cmd_script_spec(dir: &Path, name: &str, body: &str) -> AirdropLaunchSpec {
        let script = dir.join(name);
        fs::write(&script, body).expect("write mock cmd script");
        AirdropLaunchSpec {
            program: PathBuf::from(r"C:\Windows\System32\cmd.exe"),
            args: vec!["/d".into(), "/c".into(), script.to_string_lossy().into_owned()],
            working_dir: dir.to_path_buf(),
            env: Vec::new(),
            save_folder: None,
        }
    }

    #[cfg(windows)]
    #[tokio::test]
    async fn engine_supervises_json_events_stderr_logs_and_graceful_quit() {
        let dir = test_dir("supervise-graceful");
        let bat = concat!(
            "@echo off\r\n",
            "setlocal enabledelayedexpansion\r\n",
            "echo engine booting 1>&2\r\n",
            "echo plain stdout log\r\n",
            "echo {\"event\":\"ready\"}\r\n",
            ":loop\r\n",
            "set \"line=\"\r\n",
            "set /p \"line=\"\r\n",
            "if not defined line exit /b 0\r\n",
            "echo !line! | findstr /C:\"quit\" >nul\r\n",
            "if !errorlevel! equ 0 (\r\n",
            "    echo {\"event\":\"bye\"}\r\n",
            "    exit /b 0\r\n",
            ")\r\n",
            "echo !line! | findstr /C:\"look\" >nul\r\n",
            "if !errorlevel! equ 0 (\r\n",
            "    echo {\"event\":\"ack\",\"do\":\"look\"}\r\n",
            "    goto :loop\r\n",
            ")\r\n",
            "echo !line! | findstr /C:\"answer\" >nul\r\n",
            "if !errorlevel! equ 0 (\r\n",
            "    echo {\"event\":\"ack\",\"do\":\"answer\"}\r\n",
            "    goto :loop\r\n",
            ")\r\n",
            "goto :loop\r\n",
        );
        let mut engine = AirdropEngine::start_with_spec(&cmd_script_spec(&dir, "mock_engine.cmd", bat))
            .expect("spawn mock engine");
        let id = engine.instance_id();
        assert!(engine.is_current(id));
        assert!(!engine.is_retiring(id));
        assert!(engine.is_running());

        let ev1 = tokio::time::timeout(Duration::from_secs(10), engine.recv_event())
            .await
            .expect("ready timeout")
            .expect("ready event");
        assert_eq!(ev1.instance_id, id);
        assert_eq!(ev1.payload.get("event").and_then(Value::as_str), Some("ready"));

        assert!(engine.look(true).await);
        let ev2 = tokio::time::timeout(Duration::from_secs(5), engine.recv_event())
            .await
            .expect("ack timeout")
            .expect("ack event");
        assert_eq!(ev2.payload.get("do").and_then(Value::as_str), Some("look"));

        assert!(engine.accept("req-1").await);
        let ev3 = tokio::time::timeout(Duration::from_secs(5), engine.recv_event())
            .await
            .expect("answer ack timeout")
            .expect("answer ack event");
        assert_eq!(ev3.payload.get("do").and_then(Value::as_str), Some("answer"));

        // Graceful quit should exit cleanly and drain the final {"event":"bye"} event.
        assert!(engine.stop().await.expect("graceful stop"));
        assert!(!engine.is_running());
        assert!(engine.is_retiring(id));
        assert!(!engine.look(false).await, "commands rejected once retiring");

        let mut logs = Vec::new();
        while let Some(l) = engine.recv_log().await {
            logs.push(l);
        }
        assert!(logs.iter().any(|l| l.contains("engine booting")));
        assert!(logs.iter().any(|l| l.contains("plain stdout log")));

        let mut remaining_events = Vec::new();
        while let Some(e) = engine.recv_event().await {
            remaining_events.push(e);
        }
        assert!(remaining_events
            .iter()
            .any(|e| e.payload.get("event").and_then(Value::as_str) == Some("bye")));
    }

    #[cfg(windows)]
    #[tokio::test]
    async fn engine_kills_unresponsive_child_after_grace_timeout() {
        let dir = test_dir("supervise-kill");
        let bat = "@echo off\r\necho {\"event\":\"stuck\"}\r\n:spin\r\ngoto :spin\r\n";
        let mut engine =
            AirdropEngine::start_with_spec(&cmd_script_spec(&dir, "stubborn_engine.cmd", bat))
                .expect("spawn stubborn engine")
                .with_stop_grace(Duration::from_millis(300));

        let ev = tokio::time::timeout(Duration::from_secs(10), engine.recv_event())
            .await
            .expect("stuck event timeout")
            .expect("stuck event");
        assert_eq!(ev.payload.get("event").and_then(Value::as_str), Some("stuck"));

        let started = std::time::Instant::now();
        assert!(engine.stop().await.expect("kill fallback should succeed"));
        assert!(started.elapsed() < Duration::from_secs(4));
        assert!(!engine.is_running());
    }
}
