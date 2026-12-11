// SPDX-License-Identifier: GPL-2.0-only
//! Rust implementation of `nekodrop-flclash-link`: monitors `NekoDropService` station TAP state
//! over `\\.\pipe\nekodrop` and safely switches Clash/FlClash egress interface with lease rollback.

mod controller;
mod link_store;
mod station_monitor;

use controller::{ControllerApi, EgressReconciler, LoopbackController};
use link_store::LinkStore;
use station_monitor::StationMonitor;
use std::path::PathBuf;
use tracing_subscriber::EnvFilter;

#[tokio::main]
async fn main() -> std::process::ExitCode {
    tracing_subscriber::fmt()
        .with_env_filter(EnvFilter::from_default_env().add_directive("info".parse().unwrap()))
        .init();

    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.iter().any(|a| a == "--selftest") {
        return match run_selftest().await {
            Ok(()) => {
                println!("nekodrop-flclash-link (rust) selftest: ok");
                std::process::ExitCode::SUCCESS
            }
            Err(e) => {
                eprintln!("selftest failed: {e}");
                std::process::ExitCode::FAILURE
            }
        };
    }

    if args.iter().any(|a| a == "--help" || a == "-h") {
        println!("Usage: nekodrop-flclash-link [--selftest | --port <PORT> --secret <SECRET>]");
        return std::process::ExitCode::SUCCESS;
    }

    let mut port: u16 = 9090;
    let mut secret = String::new();
    let mut i = 0;
    while i < args.len() {
        match args[i].as_str() {
            "--port" if i + 1 < args.len() => {
                port = args[i + 1].parse().unwrap_or(9090);
                i += 2;
            }
            "--secret" if i + 1 < args.len() => {
                secret = args[i + 1].clone();
                i += 2;
            }
            _ => i += 1,
        }
    }

    if secret.is_empty() {
        if let Some((p, s)) = discover_flclash_controller() {
            port = p;
            secret = s;
        } else {
            tracing::warn!("no FlClash loopback controller found; pass --port and --secret");
            return std::process::ExitCode::FAILURE;
        }
    }

    let mut ctrl = match LoopbackController::new(port, secret, None) {
        Ok(c) => c,
        Err(e) => {
            tracing::error!("invalid controller config: {e}");
            return std::process::ExitCode::FAILURE;
        }
    };

    let store = LinkStore::new(LinkStore::default_directory(), "lease.json", "status.json");
    let mut reconciler = EgressReconciler::new(store);
    let monitor = std::sync::Arc::new(StationMonitor::new());
    let (stop_tx, stop_rx) = tokio::sync::watch::channel(false);

    #[cfg(windows)]
    let reader_task = {
        let mon = monitor.clone();
        tokio::spawn(async move { mon.read_states(stop_rx).await })
    };

    loop {
        let tap = monitor.read();
        if tap.known {
            if let Err(e) = reconciler
                .reconcile(&mut ctrl, tap.id, tap.alias.as_deref())
                .await
            {
                tracing::warn!("reconcile waiting: {e}");
            }
        }
        tokio::select! {
            _ = monitor.wait_change() => {}
            _ = tokio::signal::ctrl_c() => break,
        }
    }

    let _ = stop_tx.send(true);
    #[cfg(windows)]
    let _ = reader_task.await;
    let _ = reconciler.reconcile(&mut ctrl, None, None).await;
    std::process::ExitCode::SUCCESS
}

/// Reads FlClash's `shared_preferences.json` to locate an authenticated loopback external-controller.
fn discover_flclash_controller() -> Option<(u16, String)> {
    let appdata = std::env::var_os("APPDATA").map(PathBuf::from)?;
    let prefs_path = appdata
        .join("com.follow")
        .join("clash")
        .join("shared_preferences.json");
    let raw = std::fs::read_to_string(prefs_path).ok()?;
    let prefs: serde_json::Value = serde_json::from_str(&raw).ok()?;
    let flutter_cfg_str = prefs.get("flutter.config")?.as_str()?;
    let user: serde_json::Value = serde_json::from_str(flutter_cfg_str).ok()?;
    let patch = user.get("patchClashConfig")?;
    let endpoint = patch.get("external-controller")?.as_str()?;
    let addr: std::net::SocketAddr = endpoint.parse().ok()?;
    if !addr.ip().is_loopback() || addr.port() == 0 {
        return None;
    }
    let secret = patch.get("secret")?.as_str()?.to_string();
    if secret.is_empty() {
        return None;
    }
    Some((addr.port(), secret))
}

async fn run_selftest() -> Result<(), String> {
    struct MemCtrl(String);
    impl ControllerApi for MemCtrl {
        async fn get_interface(&mut self) -> Result<String, controller::ControllerError> {
            Ok(self.0.clone())
        }
        async fn set_interface(&mut self, name: &str) -> Result<(), controller::ControllerError> {
            self.0 = name.to_string();
            Ok(())
        }
    }

    let base = std::env::current_exe()
        .ok()
        .and_then(|p| p.parent().map(|d| d.to_path_buf()))
        .unwrap_or_else(std::env::temp_dir);
    let tmp = base.join(format!("nekodrop-flclash-selftest-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&tmp);
    let store = LinkStore::new(&tmp, "lease.json", "status.json");
    let mut rec = EgressReconciler::new(store);
    let mut ctrl = MemCtrl("Wi-Fi".into());
    rec.reconcile(&mut ctrl, Some(uuid::Uuid::new_v4()), Some("nekodrop"))
        .await
        .map_err(|e| e.to_string())?;
    if ctrl.0 != "nekodrop" {
        return Err("failed to switch to station interface".into());
    }
    rec.reconcile(&mut ctrl, None, None)
        .await
        .map_err(|e| e.to_string())?;
    let _ = std::fs::remove_dir_all(&tmp);
    if ctrl.0 != "Wi-Fi" {
        return Err("failed to restore previous interface".into());
    }
    Ok(())
}
