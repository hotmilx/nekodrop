// SPDX-License-Identifier: GPL-2.0-only
//! Rust microkernel daemon for NekoDrop (`nekodrop-service`).
//!
//! Modes:
//! - `--selftest`: runs offline hardware catalog, NPP-Radio v1 plugin host, parser, and state machine checks.
//! - `--console`: runs interactively in a console window serving `\\.\pipe\nekodrop`.
//! - `--dump-profiles`: prints all 35 built-in + loaded plugin hardware profiles as JSON.
//! - (default on Windows): registers with Windows Service Control Manager (`NekoDropService`).

#![allow(dead_code)]
mod awdl_policy;
mod card;
mod card_catalog;
mod config;
mod control_parser;
mod control_pipe;
mod passive_wake_gate;
mod process_runner;
mod radio_backends;
mod radio_plugin_host;
mod supervisor;
mod tap_mac;
mod wifi_selection;

use config::ServiceConfig;
use control_pipe::ControlPipeServer;
use radio_plugin_host::RadioPluginHost;
use std::path::PathBuf;
use std::sync::Arc;
use supervisor::Supervisor;
use tracing_subscriber::EnvFilter;

const SERVICE_NAME: &str = "NekoDropService";

fn default_config_path() -> PathBuf {
    let base = std::env::var_os("ProgramData")
        .map(PathBuf::from)
        .unwrap_or_else(|| PathBuf::from(r"C:\ProgramData"));
    base.join("nekodrop").join("service.json")
}

fn main() -> std::process::ExitCode {
    tracing_subscriber::fmt()
        .with_env_filter(EnvFilter::from_default_env().add_directive("info".parse().unwrap()))
        .init();

    let args: Vec<String> = std::env::args().skip(1).collect();
    if args.iter().any(|a| a == "--selftest") {
        return match run_selftest() {
            Ok(msg) => {
                println!("{msg}");
                std::process::ExitCode::SUCCESS
            }
            Err(e) => {
                eprintln!("nekodrop-service selftest failed: {e}");
                std::process::ExitCode::FAILURE
            }
        };
    }

    if args.iter().any(|a| a == "--dump-profiles") {
        let cfg = ServiceConfig::load(&default_config_path());
        let plugins = RadioPluginHost::load(
            &RadioPluginHost::default_root(),
            cfg.allow_unsigned_local_radio_plugins,
            None,
        );
        let sup = Supervisor::new(cfg, &plugins);
        let replies = sup.handle_command(0, &serde_json::json!({"do": "cards"}));
        if let Some(first) = replies.first() {
            println!("{}", serde_json::to_string_pretty(first).unwrap_or_default());
        }
        return std::process::ExitCode::SUCCESS;
    }

    if args.iter().any(|a| a == "--console") {
        let rt = tokio::runtime::Runtime::new().expect("tokio runtime");
        return match rt.block_on(run_service_loop(None)) {
            Ok(()) => std::process::ExitCode::SUCCESS,
            Err(e) => {
                tracing::error!("console service failed: {e}");
                std::process::ExitCode::FAILURE
            }
        };
    }

    if args.iter().any(|a| a == "--help" || a == "-h") {
        println!("Usage: nekodrop-service [--selftest | --console | --dump-profiles]");
        return std::process::ExitCode::SUCCESS;
    }

    #[cfg(windows)]
    {
        if let Err(e) = run_windows_service() {
            tracing::error!("Windows Service dispatcher failed (use --console for interactive mode): {e}");
            return std::process::ExitCode::FAILURE;
        }
        std::process::ExitCode::SUCCESS
    }
    #[cfg(not(windows))]
    {
        let rt = tokio::runtime::Runtime::new().expect("tokio runtime");
        let _ = rt.block_on(run_service_loop(None));
        std::process::ExitCode::SUCCESS
    }
}

async fn run_service_loop(
    external_stop: Option<tokio::sync::watch::Receiver<bool>>,
) -> std::io::Result<()> {
    let cfg_path = default_config_path();
    let cfg = ServiceConfig::load(&cfg_path);
    let plugins = RadioPluginHost::load(
        &RadioPluginHost::default_root(),
        cfg.allow_unsigned_local_radio_plugins,
        None,
    );
    tracing::info!(
        "nekodrop-service (rust) starting: {} built-in profiles, {} radio plugin(s), {} broken",
        card_catalog::builtin_profiles().len(),
        plugins.plugins.len(),
        plugins.broken.len()
    );

    let pipe = Arc::new(ControlPipeServer::new());
    let pipe_for_cb = pipe.clone();
    let sup = Arc::new(
        Supervisor::new(cfg, &plugins)
            .with_state_callback(Arc::new(move |snap| pipe_for_cb.broadcast_state(snap))),
    );

    let (stop_tx, stop_rx) = match external_stop {
        Some(rx) => (None, rx),
        None => {
            let (tx, rx) = tokio::sync::watch::channel(false);
            (Some(tx), rx)
        }
    };

    if let Some(tx) = stop_tx {
        tokio::spawn(async move {
            let _ = tokio::signal::ctrl_c().await;
            let _ = tx.send(true);
        });
    }

    #[cfg(windows)]
    {
        let sup_snap = sup.clone();
        let sup_cmd = sup.clone();
        let sup_disc = sup.clone();
        pipe.run(
            Arc::new(move || sup_snap.snapshot()),
            Arc::new(move |cid, cmd| sup_cmd.handle_command(cid, cmd)),
            Arc::new(move |cid| sup_disc.on_client_disconnect(cid)),
            stop_rx,
        )
        .await
    }
    #[cfg(not(windows))]
    {
        let _ = (sup, stop_rx);
        Ok(())
    }
}

#[cfg(windows)]
fn run_windows_service() -> windows_service::Result<()> {
    use std::ffi::OsString;
    use std::time::Duration;
    use windows_service::service::{
        ServiceControl, ServiceControlAccept, ServiceExitCode, ServiceState, ServiceStatus,
        ServiceType,
    };
    use windows_service::service_control_handler::{self, ServiceControlHandlerResult};
    use windows_service::{define_windows_service, service_dispatcher};

    define_windows_service!(ffi_service_main, my_service_main);

    fn my_service_main(_arguments: Vec<OsString>) {
        let (stop_tx, stop_rx) = tokio::sync::watch::channel(false);
        let status_handle = match service_control_handler::register(SERVICE_NAME, move |ev| {
            match ev {
                ServiceControl::Stop | ServiceControl::Shutdown => {
                    let _ = stop_tx.send(true);
                    ServiceControlHandlerResult::NoError
                }
                ServiceControl::Interrogate => ServiceControlHandlerResult::NoError,
                _ => ServiceControlHandlerResult::NotImplemented,
            }
        }) {
            Ok(h) => h,
            Err(_) => return,
        };

        let _ = status_handle.set_service_status(ServiceStatus {
            service_type: ServiceType::OWN_PROCESS,
            current_state: ServiceState::Running,
            controls_accepted: ServiceControlAccept::STOP | ServiceControlAccept::SHUTDOWN,
            exit_code: ServiceExitCode::Win32(0),
            checkpoint: 0,
            wait_hint: Duration::default(),
            process_id: None,
        });

        if let Ok(rt) = tokio::runtime::Runtime::new() {
            let _ = rt.block_on(run_service_loop(Some(stop_rx)));
        }

        let _ = status_handle.set_service_status(ServiceStatus {
            service_type: ServiceType::OWN_PROCESS,
            current_state: ServiceState::Stopped,
            controls_accepted: ServiceControlAccept::empty(),
            exit_code: ServiceExitCode::Win32(0),
            checkpoint: 0,
            wait_hint: Duration::default(),
            process_id: None,
        });
    }

    service_dispatcher::start(SERVICE_NAME, ffi_service_main)
}

fn run_selftest() -> Result<String, String> {
    let profiles = card_catalog::builtin_profiles();
    if profiles.len() != 35 {
        return Err(format!("expected 35 profiles, got {}", profiles.len()));
    }
    let ax210 = card_catalog::classify_instance_id(r"PCI\VEN_8086&DEV_2725&SUBSYS_00248086\4&1")
        .ok_or_else(|| "failed to classify AX210 profile".to_string())?;
    let launch = radio_backends::build_radio_launch(&radio_backends::RadioStart::new(ax210.clone(), 149));
    if launch.exe_name != "nekodrop-radio.exe" {
        return Err(format!("unexpected AX210 radio exe: {}", launch.exe_name));
    }
    let mut gate = passive_wake_gate::PassiveWakeGate::new();
    let now = std::time::Instant::now();
    if !gate.observe(now, false) {
        return Err("passive wake gate should trigger on first burst".into());
    }
    let mac = process_runner::stable_awdl_mac_from_parts("selftest-guid", 0x1234_5678, 1_700_000_000);
    if mac.len() != 17 || !mac.starts_with("02:") {
        return Err(format!("invalid stable AWDL MAC: {mac}"));
    }
    let _ = tap_mac::normalize_mac("aa-bb-cc-dd-ee-ff")
        .ok_or_else(|| "tap_mac normalize failed".to_string())?;
    if !wifi_selection::is_open("open") {
        return Err("wifi_selection::is_open(\"open\") returned false".into());
    }
    let sup = Supervisor::new(ServiceConfig::default(), &RadioPluginHost::default());
    sup.ingest_radio_line(r#"{"v":1,"event":"ready","channel":149}"#, now);
    if sup.snapshot()["radio"] != "on" || sup.snapshot()["channel"] != 149 {
        return Err("NPP-Radio v1 ready event did not update state".into());
    }
    sup.handle_command(1, &serde_json::json!({"do": "mode", "mode": "ondemand"}));
    if sup.snapshot()["effectiveMode"] != "ondemand" {
        return Err("mode transition failed".into());
    }
    Ok(format!(
        "nekodrop-service (rust) selftest passed ({} profiles, radio backends, PnP/MAC/Wi-Fi/wake/NPP-Radio v1 checks ok)",
        profiles.len()
    ))
}
