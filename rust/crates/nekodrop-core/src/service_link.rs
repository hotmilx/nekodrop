// SPDX-License-Identifier: GPL-2.0-only
//! Async client link to `NekoDropService` over `\\.\pipe\nekodrop` with server SID trust verification.

use nekodrop_contracts::{pipe_trust, service_protocol};
use serde_json::{json, Value};
use std::time::Duration;
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{mpsc, watch};

pub struct ServiceLink {
    cmd_tx: mpsc::Sender<Value>,
    state_rx: watch::Receiver<Option<Value>>,
    connected_rx: watch::Receiver<bool>,
    stop_tx: watch::Sender<bool>,
}

impl ServiceLink {
    pub fn connect_default() -> Self {
        Self::connect(service_protocol::CONTROL_PIPE_PATH)
    }

    pub fn connect(pipe_path: impl Into<String>) -> Self {
        let pipe_path = pipe_path.into();
        let (cmd_tx, mut cmd_rx) = mpsc::channel::<Value>(64);
        let (state_tx, state_rx) = watch::channel::<Option<Value>>(None);
        let (conn_tx, connected_rx) = watch::channel::<bool>(false);
        let (stop_tx, mut stop_rx) = watch::channel::<bool>(false);

        #[cfg(windows)]
        tokio::spawn(async move {
            use std::os::windows::io::AsRawHandle;
            use tokio::net::windows::named_pipe::ClientOptions;

            while !*stop_rx.borrow() {
                match ClientOptions::new().read(true).write(true).open(&pipe_path) {
                    Ok(pipe) => {
                        if !pipe_trust::is_trusted_pipe_server_handle(pipe.as_raw_handle()) {
                            let _ = conn_tx.send(false);
                            tokio::select! {
                                _ = tokio::time::sleep(Duration::from_secs(1)) => {},
                                _ = stop_rx.changed() => break,
                            }
                            continue;
                        }

                        let _ = conn_tx.send(true);
                        let (rd, mut wr) = tokio::io::split(pipe);
                        let _ = wr
                            .write_all(
                                format!("{}\n", json!({"do": service_protocol::commands::CLIENT_OPEN}))
                                    .as_bytes(),
                            )
                            .await;

                        let mut reader = BufReader::new(rd);
                        let mut line = String::new();
                        loop {
                            line.clear();
                            tokio::select! {
                                res = reader.read_line(&mut line) => {
                                    match res {
                                        Ok(0) | Err(_) => break,
                                        Ok(_) => {
                                            if let Ok(v) = serde_json::from_str::<Value>(line.trim()) {
                                                if v.get("event").and_then(|e| e.as_str()) == Some(service_protocol::events::STATE) {
                                                    let _ = state_tx.send(Some(v));
                                                }
                                            }
                                        }
                                    }
                                }
                                Some(cmd) = cmd_rx.recv() => {
                                    let bytes = format!("{cmd}\n");
                                    if wr.write_all(bytes.as_bytes()).await.is_err() {
                                        break;
                                    }
                                }
                                _ = stop_rx.changed() => return,
                            }
                        }
                        let _ = conn_tx.send(false);
                    }
                    Err(_) => {
                        let _ = conn_tx.send(false);
                    }
                }
                tokio::select! {
                    _ = tokio::time::sleep(Duration::from_millis(800)) => {},
                    _ = stop_rx.changed() => break,
                }
            }
        });

        #[cfg(not(windows))]
        let _ = (pipe_path, cmd_rx, state_tx, conn_tx, stop_rx);

        Self {
            cmd_tx,
            state_rx,
            connected_rx,
            stop_tx,
        }
    }

    pub fn last_state(&self) -> Option<Value> {
        self.state_rx.borrow().clone()
    }

    pub fn is_connected(&self) -> bool {
        *self.connected_rx.borrow()
    }

    pub fn subscribe_state(&self) -> watch::Receiver<Option<Value>> {
        self.state_rx.clone()
    }

    pub async fn send_command(&self, cmd: Value) -> bool {
        self.cmd_tx.send(cmd).await.is_ok()
    }

    pub async fn wake(&self) -> bool {
        self.send_command(json!({"do": service_protocol::commands::WAKE}))
            .await
    }

    pub async fn set_mode(&self, mode: &str) -> bool {
        self.send_command(json!({"do": service_protocol::commands::MODE, "mode": mode}))
            .await
    }

    pub fn stop(&self) {
        let _ = self.stop_tx.send(true);
    }
}

/// Fetches a single one-shot state snapshot directly from `\\.\pipe\nekodrop` (for CLI `status`).
#[cfg(windows)]
pub async fn fetch_one_shot_state(pipe_path: &str, timeout: Duration) -> std::io::Result<Value> {
    use std::os::windows::io::AsRawHandle;
    use tokio::net::windows::named_pipe::ClientOptions;

    tokio::time::timeout(timeout, async {
        let pipe = ClientOptions::new().read(true).write(false).open(pipe_path)?;
        if !pipe_trust::is_trusted_pipe_server_handle(pipe.as_raw_handle()) {
            return Err(std::io::Error::new(
                std::io::ErrorKind::PermissionDenied,
                "untrusted pipe server owner",
            ));
        }
        let mut reader = BufReader::new(pipe);
        let mut line = String::new();
        reader.read_line(&mut line).await?;
        serde_json::from_str(line.trim())
            .map_err(|e| std::io::Error::new(std::io::ErrorKind::InvalidData, e))
    })
    .await
    .map_err(|_| std::io::Error::new(std::io::ErrorKind::TimedOut, "service pipe timeout"))?
}
