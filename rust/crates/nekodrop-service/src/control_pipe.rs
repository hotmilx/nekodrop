// SPDX-License-Identifier: GPL-2.0-only
//! Async Windows Named Pipe control server (`\\.\pipe\nekodrop`).
//!
//! Security boundary: applies an explicit SDDL DACL granting `LocalSystem` full control,
//! `Interactive` users read/write, and explicitly denying `Network` logons (`D:(D;;GA;;;NU)(A;;GA;;;SY)(A;;GRGW;;;IU)`).
//! Each connected client gets a bounded outgoing channel (capacity 256, drop-oldest on saturation)
//! so a stalled reader can never block broadcasts to other clients.

use nekodrop_contracts::service_protocol;
use serde_json::Value;
use std::collections::VecDeque;
use std::sync::{Arc, Mutex};
use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
use tokio::sync::{broadcast, Notify};

/// Callback invoked for each JSON command line received from a client.
pub type CommandHandler = Arc<dyn Fn(u64, &Value) -> Vec<Value> + Send + Sync>;

/// Per-client bounded outgoing queue (drop-oldest, matching C# `BoundedChannelFullMode.DropOldest`).
struct ClientQueue {
    items: Mutex<VecDeque<String>>,
    notify: Notify,
    cap: usize,
}

impl ClientQueue {
    fn new(cap: usize) -> Self {
        Self {
            items: Mutex::new(VecDeque::with_capacity(cap)),
            notify: Notify::new(),
            cap,
        }
    }

    fn push(&self, line: String) {
        let mut q = self.items.lock().unwrap();
        if q.len() >= self.cap {
            q.pop_front();
        }
        q.push_back(line);
        drop(q);
        self.notify.notify_one();
    }

    async fn pop(&self) -> String {
        loop {
            if let Some(item) = self.items.lock().unwrap().pop_front() {
                return item;
            }
            self.notify.notified().await;
        }
    }
}

pub struct ControlPipeServer {
    pipe_path: String,
    state_tx: broadcast::Sender<String>,
    log_tx: broadcast::Sender<String>,
}

impl ControlPipeServer {
    pub fn new() -> Self {
        Self::with_path(service_protocol::CONTROL_PIPE_PATH)
    }

    pub fn with_path(pipe_path: impl Into<String>) -> Self {
        let (state_tx, _) = broadcast::channel(64);
        let (log_tx, _) = broadcast::channel(256);
        Self {
            pipe_path: pipe_path.into(),
            state_tx,
            log_tx,
        }
    }

    pub fn broadcast_state(&self, snapshot: &Value) {
        let _ = self.state_tx.send(snapshot.to_string());
    }

    pub fn broadcast_log(&self, line: &str) {
        let msg = serde_json::json!({
            "event": service_protocol::events::LOG,
            "line": line,
        });
        let _ = self.log_tx.send(msg.to_string());
    }

    /// Runs the named pipe accept loop until `stop` becomes `true`.
    #[cfg(windows)]
    pub async fn run(
        self: Arc<Self>,
        initial_snapshot: Arc<dyn Fn() -> Value + Send + Sync>,
        on_command: CommandHandler,
        on_disconnect: Arc<dyn Fn(u64) + Send + Sync>,
        mut stop: tokio::sync::watch::Receiver<bool>,
    ) -> std::io::Result<()> {
        let mut next_client_id: u64 = 1;
        let mut first = true;

        while !*stop.borrow() {
            let server = create_secured_pipe(&self.pipe_path, first)?;
            first = false;

            tokio::select! {
                res = server.connect() => {
                    res?;
                }
                _ = stop.changed() => {
                    break;
                }
            }

            let client_id = next_client_id;
            next_client_id += 1;
            let me = self.clone();
            let snap = initial_snapshot();
            let cmd_cb = on_command.clone();
            let disc_cb = on_disconnect.clone();
            let client_stop = stop.clone();

            tokio::spawn(async move {
                me.serve_client(server, client_id, snap, cmd_cb, disc_cb, client_stop)
                    .await;
            });
        }
        Ok(())
    }

    #[cfg(windows)]
    async fn serve_client(
        &self,
        pipe: tokio::net::windows::named_pipe::NamedPipeServer,
        client_id: u64,
        initial_snapshot: Value,
        on_command: CommandHandler,
        on_disconnect: Arc<dyn Fn(u64) + Send + Sync>,
        mut stop: tokio::sync::watch::Receiver<bool>,
    ) {
        let (rd, mut wr) = tokio::io::split(pipe);
        let queue = Arc::new(ClientQueue::new(256));
        queue.push(initial_snapshot.to_string());

        let mut state_rx = self.state_tx.subscribe();
        let mut log_rx = self.log_tx.subscribe();
        let wants_logs = Arc::new(std::sync::atomic::AtomicBool::new(false));

        let q_writer = queue.clone();
        let mut writer_stop = stop.clone();
        let write_task = tokio::spawn(async move {
            loop {
                tokio::select! {
                    line = q_writer.pop() => {
                        let mut bytes = line.into_bytes();
                        bytes.push(b'\n');
                        if tokio::time::timeout(
                            std::time::Duration::from_secs(5),
                            wr.write_all(&bytes)
                        ).await.is_err() {
                            break;
                        }
                    }
                    _ = writer_stop.changed() => break,
                }
            }
        });

        let q_bcast = queue.clone();
        let logs_flag = wants_logs.clone();
        let mut bcast_stop = stop.clone();
        let bcast_task = tokio::spawn(async move {
            loop {
                tokio::select! {
                    res = state_rx.recv() => {
                        if let Ok(line) = res { q_bcast.push(line); }
                    }
                    res = log_rx.recv() => {
                        if let Ok(line) = res {
                            if logs_flag.load(std::sync::atomic::Ordering::Relaxed) {
                                q_bcast.push(line);
                            }
                        }
                    }
                    _ = bcast_stop.changed() => break,
                }
            }
        });

        let mut reader = BufReader::new(rd);
        let mut line = String::new();
        loop {
            line.clear();
            tokio::select! {
                res = reader.read_line(&mut line) => {
                    match res {
                        Ok(0) | Err(_) => break,
                        Ok(_) => {
                            if let Ok(val) = serde_json::from_str::<Value>(line.trim()) {
                                if val.get("do").and_then(|v| v.as_str()) == Some(service_protocol::commands::LOGS) {
                                    let on = val.get("on").and_then(|v| v.as_bool()).unwrap_or(true);
                                    wants_logs.store(on, std::sync::atomic::Ordering::Relaxed);
                                    continue;
                                }
                                for reply in on_command(client_id, &val) {
                                    queue.push(reply.to_string());
                                }
                            }
                        }
                    }
                }
                _ = stop.changed() => break,
            }
        }

        on_disconnect(client_id);
        write_task.abort();
        bcast_task.abort();
    }
}

/// Creates a tokio `NamedPipeServer` with an explicit Win32 SDDL security descriptor:
/// Deny Network (`NU`), Allow LocalSystem (`SY`) Full, Allow Interactive (`IU`) Read/Write.
#[cfg(windows)]
fn create_secured_pipe(
    path: &str,
    first_instance: bool,
) -> std::io::Result<tokio::net::windows::named_pipe::NamedPipeServer> {
    use std::ffi::OsStr;
    use std::os::windows::ffi::OsStrExt;
    use tokio::net::windows::named_pipe::ServerOptions;
    use windows_sys::Win32::Foundation::LocalFree;
    use windows_sys::Win32::Security::Authorization::ConvertStringSecurityDescriptorToSecurityDescriptorW;
    use windows_sys::Win32::Security::{PSECURITY_DESCRIPTOR, SECURITY_ATTRIBUTES};

    // Deny Network, Allow LocalSystem Full, Allow Interactive Read/Write (+ ReadControl)
    const SDDL: &str = "D:(D;;GA;;;NU)(A;;GA;;;SY)(A;;GRGWRCRC;;;IU)";
    let wide: Vec<u16> = OsStr::new(SDDL)
        .encode_wide()
        .chain(std::iter::once(0))
        .collect();

    let mut sd: PSECURITY_DESCRIPTOR = std::ptr::null_mut();
    let ok = unsafe {
        ConvertStringSecurityDescriptorToSecurityDescriptorW(
            wide.as_ptr(),
            1, // SDDL_REVISION_1
            &mut sd,
            std::ptr::null_mut(),
        )
    };
    if ok == 0 || sd.is_null() {
        return Err(std::io::Error::last_os_error());
    }

    let mut sa = SECURITY_ATTRIBUTES {
        nLength: std::mem::size_of::<SECURITY_ATTRIBUTES>() as u32,
        lpSecurityDescriptor: sd,
        bInheritHandle: 0,
    };

    let mut opts = ServerOptions::new();
    opts.first_pipe_instance(first_instance)
        .in_buffer_size(4096)
        .out_buffer_size(4096)
        .reject_remote_clients(true);

    let result = unsafe { opts.create_with_security_attributes_raw(path, &mut sa as *mut _ as *mut _) };
    unsafe {
        LocalFree(sd);
    }
    result
}

#[cfg(test)]
mod tests {
    use super::*;

    #[tokio::test]
    async fn bounded_queue_drops_oldest_on_overflow() {
        let q = ClientQueue::new(2);
        q.push("a".into());
        q.push("b".into());
        q.push("c".into());
        assert_eq!(q.pop().await, "b");
        assert_eq!(q.pop().await, "c");
    }

    #[cfg(windows)]
    #[tokio::test]
    async fn secured_named_pipe_round_trip() {
        use tokio::io::{AsyncBufReadExt, AsyncWriteExt, BufReader};
        use tokio::net::windows::named_pipe::ClientOptions;

        let pipe_name = format!(r"\\.\pipe\nekodrop-rust-test-{}", uuid::Uuid::new_v4());
        let srv = Arc::new(ControlPipeServer::with_path(&pipe_name));
        let (stop_tx, stop_rx) = tokio::sync::watch::channel(false);

        let srv_task = {
            let s = srv.clone();
            tokio::spawn(async move {
                let _ = s
                    .run(
                        Arc::new(|| serde_json::json!({"event":"state","radio":"off"})),
                        Arc::new(|_, cmd| {
                            if cmd.get("do").and_then(|v| v.as_str()) == Some("status") {
                                vec![serde_json::json!({"event":"state","radio":"on","channel":149})]
                            } else {
                                vec![]
                            }
                        }),
                        Arc::new(|_| {}),
                        stop_rx,
                    )
                    .await;
            })
        };

        // Wait briefly for server pipe creation
        tokio::time::sleep(std::time::Duration::from_millis(60)).await;
        let client = ClientOptions::new()
            .read(true)
            .write(true)
            .open(&pipe_name)
            .expect("connect to secured pipe");
        let (rd, mut wr) = tokio::io::split(client);
        let mut reader = BufReader::new(rd);

        let mut first = String::new();
        reader.read_line(&mut first).await.unwrap();
        assert!(first.contains(r#""radio":"off""#));

        wr.write_all(b"{\"do\":\"status\"}\n").await.unwrap();
        let mut second = String::new();
        reader.read_line(&mut second).await.unwrap();
        assert!(second.contains(r#""channel":149"#));

        let _ = stop_tx.send(true);
        let _ = srv_task.await;
    }
}
