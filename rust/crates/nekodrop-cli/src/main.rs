// SPDX-License-Identifier: GPL-2.0-only
//! Headless Rust CLI runner for NekoDrop backend diagnostics, manifest validation, and live service queries.

use nekodrop_contracts::plugin_manifest::PluginManifest;
use nekodrop_contracts::radio_manifest::RadioPluginManifest;
use nekodrop_contracts::service_protocol;
use nekodrop_core::plugin_host::PluginHost;
use std::path::Path;
use std::time::Duration;

#[tokio::main]
async fn main() -> std::process::ExitCode {
    let args: Vec<String> = std::env::args().skip(1).collect();
    match args.first().map(String::as_str) {
        Some("status") => cmd_status().await,
        Some("verify-manifests") => {
            let root = args.get(1).map(String::as_str).unwrap_or(".");
            cmd_verify_manifests(Path::new(root))
        }
        Some("plugins") => {
            let root = args.get(1).map(String::as_str).unwrap_or(".");
            cmd_plugins(Path::new(root))
        }
        Some("selftest") => cmd_selftest(),
        _ => {
            println!("Usage: nekodrop-cli <status | verify-manifests [repo-root] | plugins <dir> | selftest>");
            std::process::ExitCode::SUCCESS
        }
    }
}

async fn cmd_status() -> std::process::ExitCode {
    #[cfg(windows)]
    {
        match nekodrop_core::service_link::fetch_one_shot_state(
            service_protocol::CONTROL_PIPE_PATH,
            Duration::from_secs(3),
        )
        .await
        {
            Ok(state) => {
                println!(
                    "{}",
                    serde_json::to_string_pretty(&state).unwrap_or_default()
                );
                std::process::ExitCode::SUCCESS
            }
            Err(e) => {
                eprintln!("Cannot query NekoDropService: {e}");
                std::process::ExitCode::FAILURE
            }
        }
    }
    #[cfg(not(windows))]
    {
        eprintln!("Windows named pipe status not supported on this OS");
        std::process::ExitCode::FAILURE
    }
}

fn cmd_verify_manifests(root: &Path) -> std::process::ExitCode {
    let mut errors = 0usize;
    let mut radio_ok = 0usize;
    for dir in ["iwxradio", "mtradio", "mtkradio", "rtw89radio"] {
        let p = root.join(dir).join("radio.json");
        match std::fs::read_to_string(&p)
            .map_err(|e| e.to_string())
            .and_then(|s| RadioPluginManifest::parse(&s).map_err(|e| e.to_string()))
        {
            Ok(m) => {
                radio_ok += 1;
                println!("OK radio  : {} ({} hw entries)", m.id, m.hardware.len());
            }
            Err(e) => {
                errors += 1;
                eprintln!("FAIL radio {}: {e}", p.display());
            }
        }
    }

    let mut module_ok = 0usize;
    let mod_root = root.join("app").join("client").join("modules");
    if let Ok(entries) = std::fs::read_dir(&mod_root) {
        let mut dirs: Vec<_> = entries.filter_map(|e| e.ok().map(|e| e.path())).collect();
        dirs.sort();
        for d in dirs {
            let p = d.join("plugin.json");
            if !p.exists() {
                continue;
            }
            match std::fs::read_to_string(&p)
                .map_err(|e| e.to_string())
                .and_then(|s| PluginManifest::parse(&s, true).map_err(|e| e.to_string()))
            {
                Ok(m) => {
                    module_ok += 1;
                    println!("OK module : {} (api={}, kind={})", m.id, m.api, m.kind);
                }
                Err(e) => {
                    errors += 1;
                    eprintln!("FAIL module {}: {e}", p.display());
                }
            }
        }
    }

    println!("Verified {radio_ok} radio manifests and {module_ok} built-in module manifests ({errors} errors).");
    if errors == 0 {
        std::process::ExitCode::SUCCESS
    } else {
        std::process::ExitCode::FAILURE
    }
}

fn cmd_plugins(root: &Path) -> std::process::ExitCode {
    let host = PluginHost::load(root);
    println!("Loaded {} plugin(s), {} broken.", host.engines.len(), host.broken.len());
    for e in &host.engines {
        println!(
            "  {} v{} (api={}, kind={}, sendsUrls={}, dynamicNet={})",
            e.manifest.id,
            e.manifest.version,
            e.manifest.api,
            e.manifest.kind,
            e.sends_urls(),
            e.supports_dynamic_network()
        );
    }
    for (folder, err) in &host.broken {
        eprintln!("  BROKEN {folder}: {err}");
    }
    std::process::ExitCode::SUCCESS
}

fn cmd_selftest() -> std::process::ExitCode {
    if nekodrop_core::identity::normalize_email(" Test@Example.COM ") != "test@example.com" {
        eprintln!("nekodrop-cli selftest failed: identity::normalize_email");
        return std::process::ExitCode::FAILURE;
    }
    if !nekodrop_core::networking::is_private_ipv4(std::net::Ipv4Addr::new(192, 168, 1, 10)) {
        eprintln!("nekodrop-cli selftest failed: networking::is_private_ipv4");
        return std::process::ExitCode::FAILURE;
    }
    let sid = nekodrop_core::airdrop_engine::generate_service_id();
    if sid.len() != 12 {
        eprintln!("nekodrop-cli selftest failed: airdrop_engine::generate_service_id");
        return std::process::ExitCode::FAILURE;
    }
    let mod_count = nekodrop_core::modules::Modules::ALL.len();
    println!(
        "nekodrop-cli (rust) selftest: ok ({mod_count} core modules, identity/net/engine checks ok)"
    );
    std::process::ExitCode::SUCCESS
}
