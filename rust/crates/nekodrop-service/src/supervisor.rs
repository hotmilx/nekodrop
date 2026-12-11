// SPDX-License-Identifier: GPL-2.0-only
//! Core `Supervisor` state machine for `nekodrop-service`.
//!
//! Manages operating mode (`concurrent` / `ondemand` / `off`), effective mode downgrade
//! for on-demand-only adapters, radio & Wi-Fi state snapshots (100% wire-compatible with
//! C# `NekoDropService` over `\\.\pipe\nekodrop`), control command handling, and radio event
//! ingestion via `RadioControlParser`.

use crate::awdl_policy::{AwdlChannelPolicy, RxDeafDetector, TxStallDetector};
use crate::card_catalog::{builtin_profiles, AdapterCapabilities, AdapterProfile};
use crate::config::{NetMode, ServiceConfig};
use crate::control_parser::{parse_radio_line, RadioControlEvent};
use crate::passive_wake_gate::PassiveWakeGate;
use crate::radio_backends;
use crate::radio_plugin_host::RadioPluginHost;
use nekodrop_contracts::service_protocol::{commands, events};
use serde_json::{json, Value};
use std::collections::HashSet;
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub enum RadioState {
    Off,
    Starting,
    On,
    Error,
}

impl RadioState {
    pub fn as_str(self) -> &'static str {
        match self {
            RadioState::Off => "off",
            RadioState::Starting => "starting",
            RadioState::On => "on",
            RadioState::Error => "error",
        }
    }
}

pub struct SupervisorInner {
    pub config: ServiceConfig,
    pub state: RadioState,
    pub mode_changing: bool,
    pub channel: i32,
    pub detail: String,
    pub wifi: String,
    pub ssid: String,
    pub wifi_error: String,
    pub concurrent_fallback: String,
    pub scanning: bool,
    pub card_name: String,
    pub active_profile: Option<AdapterProfile>,
    pub caps: AdapterCapabilities,
    pub profiles: Vec<AdapterProfile>,
    pub visible_panels: HashSet<u64>,
    pub tx_stall: TxStallDetector,
    pub rx_deaf: RxDeafDetector,
    pub passive_wake_gate: PassiveWakeGate,
    pub rx_to_us: i64,
    pub rx_awdl: i64,
    pub awdl_attached: bool,
    pub last_use: Instant,
    pub last_data: Instant,
    pub last_awdl_heard: Instant,
    pub started_at: Instant,
}

impl SupervisorInner {
    pub fn effective_mode(&self) -> NetMode {
        if self.config.paused_after_quit {
            return NetMode::Off;
        }
        match self.config.mode {
            NetMode::Concurrent if !self.caps.supports_concurrent_wifi => NetMode::OnDemand,
            NetMode::Concurrent if !self.concurrent_fallback.is_empty() => NetMode::OnDemand,
            other => other,
        }
    }

    pub fn snapshot(&self) -> Value {
        let supported_options: Vec<&str> = match &self.active_profile {
            Some(profile) => radio_backends::supported_options(profile).to_wire_names(),
            None => {
                let mut v = Vec::new();
                if self.caps.supports_fast_send {
                    v.push("highThroughput");
                }
                if self.caps.supports_concurrent_wifi {
                    v.push("dataPlaneAccel");
                }
                v
            }
        };
        json!({
            "event": events::STATE,
            "radio": self.state.as_str(),
            "mode": self.config.mode.as_wire_str(),
            "modeChanging": self.mode_changing,
            "stationRetained": false,
            "effectiveMode": self.effective_mode().as_wire_str(),
            "channel": self.channel,
            "country": self.config.country,
            "fastUnlock": self.config.fast_unlock,
            "coexPlan": self.config.coex_plan,
            "pinChannel": self.config.pin_channel,
            "highThroughput": self.config.high_throughput,
            "dataPlaneAccel": self.config.data_plane_accel,
            "stationWifi6": self.config.station_wifi6,
            "supportedOptions": supported_options,
            "keepWindowsMac": self.config.keep_windows_mac,
            "quickReleaseOnDemand": self.config.quick_release_ondemand,
            "idleSeconds": self.config.idle_seconds,
            "card": self.card_name,
            "manualCard": self.config.manual_card,
            "manualModel": self.config.manual_model,
            "wifi": self.wifi,
            "stationTapId": self.config.station_tap_id.map(|u| u.to_string()).unwrap_or_default(),
            "detail": self.detail,
            "deaf": self.rx_deaf.is_deaf(),
            "ssid": self.ssid,
            "scanning": self.scanning,
            "wifiError": self.wifi_error,
            "concurrentFallback": self.concurrent_fallback,
            "networks": [],
            "known": [],
        })
    }
}

pub struct Supervisor {
    inner: Arc<Mutex<SupervisorInner>>,
    on_state_change: Option<Arc<dyn Fn(&Value) + Send + Sync>>,
}

impl Supervisor {
    pub fn new(config: ServiceConfig, plugin_host: &RadioPluginHost) -> Self {
        let mut profiles = builtin_profiles();
        profiles.extend(plugin_host.all_profiles());
        let now = Instant::now();
        let inner = SupervisorInner {
            config,
            state: RadioState::Off,
            mode_changing: false,
            channel: 0,
            detail: String::new(),
            wifi: String::new(),
            ssid: String::new(),
            wifi_error: String::new(),
            concurrent_fallback: String::new(),
            scanning: false,
            card_name: String::new(),
            active_profile: None,
            caps: AdapterCapabilities::INTEL_DEFAULT,
            profiles,
            visible_panels: HashSet::new(),
            tx_stall: TxStallDetector::new(),
            rx_deaf: RxDeafDetector::new(),
            passive_wake_gate: PassiveWakeGate::new(),
            rx_to_us: 0,
            rx_awdl: 0,
            awdl_attached: false,
            last_use: now,
            last_data: now,
            last_awdl_heard: now,
            started_at: now,
        };
        Self {
            inner: Arc::new(Mutex::new(inner)),
            on_state_change: None,
        }
    }

    pub fn with_state_callback(mut self, cb: Arc<dyn Fn(&Value) + Send + Sync>) -> Self {
        self.on_state_change = Some(cb);
        self
    }

    pub fn snapshot(&self) -> Value {
        self.inner.lock().unwrap().snapshot()
    }

    pub fn profile_count(&self) -> usize {
        self.inner.lock().unwrap().profiles.len()
    }

    fn emit_change(&self, snap: &Value) {
        if let Some(cb) = &self.on_state_change {
            cb(snap);
        }
    }

    /// Processes one JSON command from a control-pipe client and returns direct replies.
    pub fn handle_command(&self, client_id: u64, cmd: &Value) -> Vec<Value> {
        let action = cmd.get("do").and_then(|v| v.as_str()).unwrap_or("");
        let mut broadcast_snap: Option<Value> = None;
        let mut direct_replies = Vec::new();

        {
            let mut st = self.inner.lock().unwrap();
            match action {
                commands::STATUS => {
                    direct_replies.push(st.snapshot());
                }
                commands::CLIENT_OPEN => {
                    if st.config.paused_after_quit {
                        st.config.paused_after_quit = false;
                        broadcast_snap = Some(st.snapshot());
                    } else {
                        direct_replies.push(st.snapshot());
                    }
                }
                commands::CLIENT_QUIT => {
                    st.config.paused_after_quit = true;
                    st.state = RadioState::Off;
                    st.wifi.clear();
                    st.visible_panels.remove(&client_id);
                    let snap = st.snapshot();
                    broadcast_snap = Some(snap);
                    direct_replies.push(json!({"event": events::CLIENT_QUIT, "ok": true}));
                }
                commands::PANEL_VISIBLE => {
                    let vis = cmd.get("visible").and_then(|v| v.as_bool()).unwrap_or(false);
                    if vis {
                        st.visible_panels.insert(client_id);
                        st.last_use = Instant::now();
                    } else {
                        st.visible_panels.remove(&client_id);
                    }
                }
                commands::TOUCH | commands::WAKE => {
                    st.last_use = Instant::now();
                    if st.config.paused_after_quit && action == commands::WAKE {
                        st.config.paused_after_quit = false;
                    }
                    broadcast_snap = Some(st.snapshot());
                }
                commands::STOP => {
                    st.state = RadioState::Off;
                    st.wifi.clear();
                    broadcast_snap = Some(st.snapshot());
                }
                commands::MODE => {
                    if let Some(m) = cmd
                        .get("mode")
                        .and_then(|v| v.as_str())
                        .and_then(NetMode::parse_wire)
                    {
                        st.config.mode = m;
                        st.config.paused_after_quit = false;
                        st.concurrent_fallback.clear();
                        if m == NetMode::Off {
                            st.state = RadioState::Off;
                            st.wifi.clear();
                        }
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::PIN_CHANNEL => {
                    if let Some(ch) = cmd.get("channel").and_then(|v| v.as_i64()) {
                        st.config.pin_channel = ch as i32;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::FAST_UNLOCK => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.fast_unlock = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::COEX_PLAN => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.coex_plan = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::HIGH_THROUGHPUT => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.high_throughput = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::DATA_PLANE_ACCEL => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.data_plane_accel = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::STATION_WIFI6 => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.station_wifi6 = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::KEEP_WINDOWS_MAC => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.keep_windows_mac = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::QUICK_RELEASE_ONDEMAND => {
                    if let Some(v) = cmd.get("on").and_then(|v| v.as_bool()) {
                        st.config.quick_release_ondemand = v;
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::IDLE_SECONDS => {
                    if let Some(sec) = cmd.get("seconds").and_then(|v| v.as_i64()) {
                        st.config.idle_seconds = (sec as i32).clamp(15, 3600);
                        broadcast_snap = Some(st.snapshot());
                    }
                }
                commands::CARDS => {
                    let list: Vec<Value> = st
                        .profiles
                        .iter()
                        .map(|p| {
                            json!({
                                "hardwareId": p.hardware_id(),
                                "vendor": p.vendor_name,
                                "family": p.family_name,
                                "concurrent": p.capabilities.supports_concurrent_wifi,
                                "pluginId": p.plugin_id,
                            })
                        })
                        .collect();
                    direct_replies.push(json!({"event": events::CARDS, "cards": list}));
                }
                _ => {}
            }
        }

        if let Some(snap) = broadcast_snap {
            self.emit_change(&snap);
        }
        direct_replies
    }

    pub fn on_client_disconnect(&self, client_id: u64) {
        self.inner.lock().unwrap().visible_panels.remove(&client_id);
    }

    /// Ingests one stdout line from a radio daemon (either NPP-Radio v1 JSON-Lines or legacy text).
    pub fn ingest_radio_line(&self, line: &str, now: Instant) -> Vec<RadioControlEvent> {
        let parsed = parse_radio_line(line);
        let mut changed = false;
        let snap;

        {
            let mut st = self.inner.lock().unwrap();
            for ev in &parsed {
                match ev {
                    RadioControlEvent::Ready { channel } => {
                        st.tx_stall.reset();
                        st.rx_deaf.reset();
                        st.state = RadioState::On;
                        st.started_at = now;
                        if let Some(ch) = channel {
                            st.channel = *ch;
                        }
                        changed = true;
                    }
                    RadioControlEvent::Channel { channel } => {
                        if st.channel != *channel {
                            st.channel = *channel;
                            changed = true;
                        }
                    }
                    RadioControlEvent::Client { attached } => {
                        st.awdl_attached = *attached;
                    }
                    RadioControlEvent::FactoryMac { mac } => {
                        st.config.hardware_mac = mac.clone();
                    }
                    RadioControlEvent::Wifi { state } => {
                        if st.wifi != *state {
                            st.wifi = state.clone();
                            changed = true;
                        }
                    }
                    RadioControlEvent::Scan { frames, state } => {
                        if let Some(n) = frames {
                            st.rx_deaf.scanned(*n);
                        }
                        if state.as_deref() == Some("done") {
                            st.scanning = false;
                            changed = true;
                        }
                    }
                    RadioControlEvent::Stats {
                        rx_frames,
                        rx_to_us,
                        rx_awdl,
                        tx_submitted,
                        tx_done,
                        tx_failed,
                    } => {
                        if let Some(to_us) = rx_to_us {
                            if *to_us > st.rx_to_us {
                                st.last_data = now;
                                st.last_use = now;
                            }
                            st.rx_to_us = *to_us;
                        }
                        if let Some(awdl) = rx_awdl {
                            if *awdl > st.rx_awdl {
                                st.last_awdl_heard = now;
                            }
                            st.rx_awdl = *awdl;
                        }
                        if let Some(heard) = rx_frames {
                            let ch = st.channel;
                            if st.rx_deaf.observe(*heard, ch, now) {
                                changed = true;
                            }
                        }
                        if let (Some(sub), Some(done)) = (tx_submitted, tx_done) {
                            let failed = tx_failed.unwrap_or(0);
                            if st.tx_stall.observe(*sub, *done, failed, now) {
                                let next_ch = AwdlChannelPolicy::tx_stall_channel(
                                    st.channel,
                                    st.config.start_channel,
                                    st.config.pin_channel,
                                    false,
                                );
                                if next_ch > 0 {
                                    st.detail = format!("tx-stall-recovery:{next_ch}");
                                }
                                st.tx_stall.reset();
                                changed = true;
                            }
                        }
                    }
                    RadioControlEvent::Fault { kind, detail } => {
                        if kind == "off_bus" {
                            st.config.card_off_bus = true;
                        }
                        if !detail.is_empty() {
                            st.detail = detail.clone();
                        }
                        st.state = RadioState::Error;
                        changed = true;
                    }
                }
            }
            snap = st.snapshot();
        }

        if changed {
            self.emit_change(&snap);
        }
        parsed
    }

    pub fn should_quiet_fallback(&self, now: Instant) -> bool {
        let st = self.inner.lock().unwrap();
        AwdlChannelPolicy::quiet_channel_fallback(
            st.channel,
            st.config.peer_visits_149,
            now.saturating_duration_since(st.last_awdl_heard),
            now.saturating_duration_since(st.started_at),
            now.saturating_duration_since(st.last_data),
            st.rx_awdl > 0,
            st.config.pin_channel,
        )
    }

    pub fn idle_elapsed(&self, now: Instant) -> Duration {
        let st = self.inner.lock().unwrap();
        now.saturating_duration_since(st.last_use)
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn mode_transitions_and_radio_json_ingestion() {
        let sup = Supervisor::new(ServiceConfig::default(), &RadioPluginHost::default());
        assert_eq!(sup.profile_count(), 35);

        // Mode command updates snapshot
        sup.handle_command(1, &json!({"do": "mode", "mode": "ondemand"}));
        assert_eq!(sup.snapshot()["mode"], "ondemand");
        assert_eq!(sup.snapshot()["effectiveMode"], "ondemand");

        // Client quit pauses service cleanly
        let replies = sup.handle_command(1, &json!({"do": "client-quit"}));
        assert_eq!(replies[0]["event"], "client-quit");
        assert_eq!(sup.snapshot()["effectiveMode"], "off");

        // Reopen restores mode
        sup.handle_command(2, &json!({"do": "client-open"}));
        assert_eq!(sup.snapshot()["effectiveMode"], "ondemand");

        // NPP-Radio v1 JSON-Lines ready + wifi events update state
        let t0 = Instant::now();
        sup.ingest_radio_line(r#"{"v":1,"event":"ready","channel":149}"#, t0);
        assert_eq!(sup.snapshot()["radio"], "on");
        assert_eq!(sup.snapshot()["channel"], 149);

        sup.ingest_radio_line(r#"{"v":1,"event":"wifi","state":"connected"}"#, t0);
        assert_eq!(sup.snapshot()["wifi"], "connected");
    }
}
