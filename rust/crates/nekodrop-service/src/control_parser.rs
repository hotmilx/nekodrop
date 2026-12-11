// SPDX-License-Identifier: GPL-2.0-only
//! Dual-track parser for radio daemon output lines:
//! - NPP-Radio v1 JSON-Lines (`{"v":1,"event":"ready","channel":149}`)
//! - Legacy plain-text radio output (`ready on channel 149`, `rx: ...`, `tx: ...`, `wifi: ...`)

use regex::Regex;
use serde_json::Value;
use std::sync::OnceLock;

#[derive(Debug, Clone, PartialEq, Eq)]
pub enum RadioControlEvent {
    Ready { channel: Option<i32> },
    Channel { channel: i32 },
    Client { attached: bool },
    FactoryMac { mac: String },
    Wifi { state: String },
    Scan { frames: Option<i64>, state: Option<String> },
    Stats {
        rx_frames: Option<i64>,
        rx_to_us: Option<i64>,
        rx_awdl: Option<i64>,
        tx_submitted: Option<i64>,
        tx_done: Option<i64>,
        tx_failed: Option<i64>,
    },
    Fault { kind: String, detail: String },
}

pub fn normalize_radio_line(line: &str) -> &str {
    let text = match line.find("radio: ") {
        Some(idx) => &line[idx + 7..],
        None => line,
    };
    if text.starts_with("[+") {
        if let Some(close) = text.find("] ") {
            return &text[close + 2..];
        }
    }
    text
}

pub fn normalize_hex_mac(raw: Option<&str>) -> Option<String> {
    let raw = raw?.trim();
    let hex: String = raw
        .chars()
        .filter(|c| c.is_ascii_hexdigit())
        .map(|c| c.to_ascii_lowercase())
        .collect();
    if hex.len() == 12 {
        Some(format!(
            "{}:{}:{}:{}:{}:{}",
            &hex[0..2],
            &hex[2..4],
            &hex[4..6],
            &hex[6..8],
            &hex[8..10],
            &hex[10..12]
        ))
    } else {
        None
    }
}

pub fn parse_client_attachment(text: &str) -> Option<bool> {
    if text == "client gone" || text == "awdld client disconnected" {
        return Some(false);
    }
    if text == "client connected"
        || text == "awdld client connected"
        || text.starts_with("client connected (")
    {
        return Some(true);
    }
    None
}

pub fn parse_awdl_count(text: &str) -> Option<i64> {
    if !text.starts_with("rx: ") {
        return None;
    }
    let parts: Vec<&str> = text.split_whitespace().collect();
    for i in 1..parts.len() {
        if parts[i].trim_end_matches(&[',', ';'][..]).eq_ignore_ascii_case("AWDL") {
            if let Ok(n) = parts[i - 1].trim_end_matches(&[',', ';'][..]).parse::<i64>() {
                return Some(n);
            }
        }
    }
    None
}

pub fn parse_radio_line(raw_line: &str) -> Vec<RadioControlEvent> {
    let mut events = Vec::new();
    let text = normalize_radio_line(raw_line).trim();
    if text.is_empty() {
        return events;
    }
    if text.starts_with('{') && try_parse_json_event(text, &mut events) {
        return events;
    }
    parse_legacy_line(text, &mut events);
    events
}

fn try_parse_json_event(text: &str, events: &mut Vec<RadioControlEvent>) -> bool {
    let Ok(val) = serde_json::from_str::<Value>(text) else {
        return false;
    };
    let Some(obj) = val.as_object() else {
        return false;
    };
    let Some(kind) = obj.get("event").and_then(Value::as_str) else {
        return false;
    };

    let int_opt = |k: &str| obj.get(k).and_then(Value::as_i64).map(|n| n as i32);
    let i64_opt = |k: &str| obj.get(k).and_then(Value::as_i64);
    let bool_opt = |k: &str| obj.get(k).and_then(Value::as_bool);

    match kind {
        "ready" => {
            events.push(RadioControlEvent::Ready {
                channel: int_opt("channel"),
            });
            if let Some(mac) = normalize_hex_mac(obj.get("mac").and_then(Value::as_str)) {
                events.push(RadioControlEvent::FactoryMac { mac });
            }
            true
        }
        "channel" => {
            if let Some(ch) = int_opt("channel") {
                events.push(RadioControlEvent::Channel { channel: ch });
            }
            true
        }
        "client" => {
            if let Some(attached) = bool_opt("attached") {
                events.push(RadioControlEvent::Client { attached });
            }
            true
        }
        "mac" => {
            if let Some(mac) = normalize_hex_mac(obj.get("mac").and_then(Value::as_str)) {
                events.push(RadioControlEvent::FactoryMac { mac });
            }
            true
        }
        "wifi" => {
            if let Some(state) = obj.get("state").and_then(Value::as_str) {
                if !state.is_empty() {
                    events.push(RadioControlEvent::Wifi {
                        state: state.to_string(),
                    });
                }
            }
            true
        }
        "scan" => {
            let state = obj
                .get("state")
                .and_then(Value::as_str)
                .map(|s| s.to_ascii_lowercase());
            let frames = i64_opt("frames");
            if state.is_some() || frames.is_some() {
                events.push(RadioControlEvent::Scan { frames, state });
            }
            true
        }
        "stats" => {
            events.push(RadioControlEvent::Stats {
                rx_frames: i64_opt("rx"),
                rx_to_us: i64_opt("to_us"),
                rx_awdl: i64_opt("awdl"),
                tx_submitted: i64_opt("tx_submitted"),
                tx_done: i64_opt("tx_done"),
                tx_failed: i64_opt("tx_failed"),
            });
            true
        }
        "fault" => {
            let fault_kind = obj
                .get("kind")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_ascii_lowercase();
            let detail = obj
                .get("detail")
                .and_then(Value::as_str)
                .unwrap_or("")
                .to_string();
            if !fault_kind.is_empty() {
                events.push(RadioControlEvent::Fault {
                    kind: fault_kind,
                    detail,
                });
            }
            true
        }
        _ => true,
    }
}

fn tx_regex() -> &'static Regex {
    static RE: OnceLock<Regex> = OnceLock::new();
    RE.get_or_init(|| Regex::new(r"^tx: (\d+) submitted, (\d+) done, (\d+) failed").unwrap())
}

fn parse_legacy_line(text: &str, events: &mut Vec<RadioControlEvent>) {
    if text.contains("off-bus") || text.contains("0xFFFFFFFF") {
        events.push(RadioControlEvent::Fault {
            kind: "off_bus".into(),
            detail: text.to_string(),
        });
        return;
    }

    if let Some(attached) = parse_client_attachment(text) {
        events.push(RadioControlEvent::Client { attached });
        return;
    }

    if let Some(rest) = text.strip_prefix("ready on channel ") {
        let ch = rest
            .split_whitespace()
            .next()
            .and_then(|s| s.trim_end_matches(&[',', ';', '.'][..]).parse::<i32>().ok());
        events.push(RadioControlEvent::Ready { channel: ch });
        return;
    }

    if let Some(detail) = text.strip_prefix("bring-up failed: ") {
        events.push(RadioControlEvent::Fault {
            kind: "bringup_failed".into(),
            detail: detail.to_string(),
        });
        return;
    }

    if text.starts_with("firmware/DMA error:") {
        events.push(RadioControlEvent::Fault {
            kind: "early_firmware".into(),
            detail: text.to_string(),
        });
        return;
    }

    if let Some(rest) = text.strip_prefix("wifi: ") {
        let state = rest.trim();
        if !state.is_empty() {
            events.push(RadioControlEvent::Wifi {
                state: state.to_string(),
            });
        }
        return;
    }

    if let Some(rest) = text.strip_prefix("scan: ") {
        let parts: Vec<&str> = rest.split_whitespace().collect();
        if parts.len() >= 2 && parts[1].trim_end_matches(',') == "frames" {
            if let Ok(n) = parts[0].parse::<i64>() {
                events.push(RadioControlEvent::Scan {
                    frames: Some(n),
                    state: None,
                });
                return;
            }
        }
    }
    if text == "scan done" || text.starts_with("scan done ") {
        events.push(RadioControlEvent::Scan {
            frames: None,
            state: Some("done".into()),
        });
        return;
    }

    if let Some(caps) = tx_regex().captures(text) {
        let sub = caps[1].parse::<i64>().ok();
        let done = caps[2].parse::<i64>().ok();
        let fail = caps[3].parse::<i64>().ok();
        events.push(RadioControlEvent::Stats {
            rx_frames: None,
            rx_to_us: None,
            rx_awdl: None,
            tx_submitted: sub,
            tx_done: done,
            tx_failed: fail,
        });
        return;
    }

    if let Some(rest) = text.strip_prefix("rx: ") {
        let parts: Vec<&str> = rest.split_whitespace().collect();
        let rx_frames = if parts.len() >= 2 && parts[1].trim_end_matches(',') == "frames" {
            parts[0].parse::<i64>().ok()
        } else {
            None
        };
        let rx_to_us = parts
            .iter()
            .position(|&p| p == "addressed")
            .and_then(|i| i.checked_sub(1))
            .and_then(|i| parts[i].parse::<i64>().ok());
        let rx_awdl = parse_awdl_count(text);
        if rx_frames.is_some() || rx_to_us.is_some() || rx_awdl.is_some() {
            events.push(RadioControlEvent::Stats {
                rx_frames,
                rx_to_us,
                rx_awdl,
                tx_submitted: None,
                tx_done: None,
                tx_failed: None,
            });
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_npp_radio_v1_json_events() {
        let evs = parse_radio_line(r#"radio: [+1.2s] {"v":1,"event":"ready","channel":149,"mac":"aa:bb:cc:dd:ee:ff"}"#);
        assert_eq!(evs.len(), 2);
        assert_eq!(evs[0], RadioControlEvent::Ready { channel: Some(149) });
        assert_eq!(
            evs[1],
            RadioControlEvent::FactoryMac {
                mac: "aa:bb:cc:dd:ee:ff".into()
            }
        );

        let stats = parse_radio_line(r#"{"v":1,"event":"stats","rx":120,"awdl":45,"to_us":12,"tx_submitted":80,"tx_done":78,"tx_failed":2}"#);
        assert_eq!(
            stats,
            vec![RadioControlEvent::Stats {
                rx_frames: Some(120),
                rx_to_us: Some(12),
                rx_awdl: Some(45),
                tx_submitted: Some(80),
                tx_done: Some(78),
                tx_failed: Some(2),
            }]
        );
    }

    #[test]
    fn parses_legacy_plain_text_lines() {
        assert_eq!(
            parse_radio_line("radio: [+0.5s] ready on channel 44"),
            vec![RadioControlEvent::Ready { channel: Some(44) }]
        );
        assert_eq!(
            parse_radio_line("client connected (shm)"),
            vec![RadioControlEvent::Client { attached: true }]
        );
        assert_eq!(
            parse_radio_line("client gone"),
            vec![RadioControlEvent::Client { attached: false }]
        );
        assert_eq!(
            parse_radio_line("rx: 500 frames, 12 addressed to us, 90 AWDL action frames"),
            vec![RadioControlEvent::Stats {
                rx_frames: Some(500),
                rx_to_us: Some(12),
                rx_awdl: Some(90),
                tx_submitted: None,
                tx_done: None,
                tx_failed: None,
            }]
        );
        assert_eq!(
            parse_radio_line("tx: 100 submitted, 95 done, 5 failed"),
            vec![RadioControlEvent::Stats {
                rx_frames: None,
                rx_to_us: None,
                rx_awdl: None,
                tx_submitted: Some(100),
                tx_done: Some(95),
                tx_failed: Some(5),
            }]
        );
    }
}
