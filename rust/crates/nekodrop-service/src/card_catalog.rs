// SPDX-License-Identifier: GPL-2.0-only
//! Complete 33-profile PCIe/USB Wi-Fi hardware catalog matching `app/service/CardCatalog.cs`,
//! plus PnP hardware/instance ID parsing and dynamic NPP-Radio v1 plugin registration.

use nekodrop_contracts::radio_manifest::{RadioBus, RadioPluginManifest};
use serde::{Deserialize, Serialize};

#[derive(Debug, Clone, Copy, PartialEq, Eq, Serialize, Deserialize)]
pub enum ChipKind {
    Iwx,
    Rtl8852,
    Rtw89,
    Mt7902,
    Mt7925,
    Mt7927,
    Mt792x,
    Plugin,
}

#[derive(Debug, Clone, PartialEq, Eq, Serialize, Deserialize)]
pub struct AdapterCapabilities {
    pub supports_concurrent_wifi: bool,
    pub supports_fast_send: bool,
    pub supports_aggregate: bool,
    pub min_bar_bytes: u32,
    pub station_on_24ghz: bool,
}

impl AdapterCapabilities {
    pub const INTEL_DEFAULT: Self = Self {
        supports_concurrent_wifi: true,
        supports_fast_send: true,
        supports_aggregate: true,
        min_bar_bytes: 0x2000,
        station_on_24ghz: true,
    };
    pub const BE200: Self = Self {
        supports_concurrent_wifi: false,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x2000,
        station_on_24ghz: true,
    };
    pub const BE201: Self = Self {
        supports_concurrent_wifi: true,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x2000,
        station_on_24ghz: true,
    };
    pub const RTL8852: Self = Self {
        supports_concurrent_wifi: false,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x10000,
        station_on_24ghz: true,
    };
    pub const RTW89: Self = Self {
        supports_concurrent_wifi: false,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x100000,
        station_on_24ghz: true,
    };
    pub const MT7902: Self = Self {
        supports_concurrent_wifi: true,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x10000,
        station_on_24ghz: false,
    };
    pub const MT7925: Self = Self {
        supports_concurrent_wifi: true,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x200000,
        station_on_24ghz: false,
    };
    pub const MT7927: Self = Self {
        supports_concurrent_wifi: false,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x200000,
        station_on_24ghz: false,
    };
    pub const MTK_CONCURRENT: Self = Self {
        supports_concurrent_wifi: true,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x100000,
        station_on_24ghz: false,
    };
    pub const MTK_ONDEMAND: Self = Self {
        supports_concurrent_wifi: false,
        supports_fast_send: false,
        supports_aggregate: false,
        min_bar_bytes: 0x100000,
        station_on_24ghz: false,
    };
}

#[derive(Debug, Clone, PartialEq, Eq)]
pub struct AdapterProfile {
    pub vendor_id: String,
    pub device_id: String,
    pub vendor_name: String,
    pub family_name: String,
    pub chip: ChipKind,
    pub capabilities: AdapterCapabilities,
    pub bus: RadioBus,
    pub active: bool,
    pub radio_family: Option<String>,
    pub plugin_id: Option<String>,
}

impl AdapterProfile {
    pub fn hardware_id(&self) -> String {
        match self.bus {
            RadioBus::Usb => format!("USB\\VID_{}&PID_{}", self.vendor_id, self.device_id),
            RadioBus::Pci => format!("PCI\\VEN_{}&DEV_{}", self.vendor_id, self.device_id),
        }
    }
}

/// Parses a Windows PnP PCI or USB instance/hardware ID into `(bus, vid, pid)` (uppercase 4-hex).
pub fn parse_pnp_id(instance_id: &str) -> Option<(RadioBus, String, String)> {
    let upper = instance_id.to_ascii_uppercase();
    if let Some(rest) = upper.strip_prefix("PCI\\") {
        let vid = extract_hex4(rest, "VEN_")?;
        let pid = extract_hex4(rest, "DEV_")?;
        return Some((RadioBus::Pci, vid, pid));
    }
    if let Some(rest) = upper.strip_prefix("USB\\") {
        let vid = extract_hex4(rest, "VID_")?;
        let pid = extract_hex4(rest, "PID_")?;
        return Some((RadioBus::Usb, vid, pid));
    }
    None
}

fn extract_hex4(haystack: &str, prefix: &str) -> Option<String> {
    let idx = haystack.find(prefix)?;
    let tail = &haystack[idx + prefix.len()..];
    if tail.len() < 4 {
        return None;
    }
    let code = &tail[..4];
    if !code.bytes().all(|b| b.is_ascii_hexdigit()) {
        return None;
    }
    if let Some(next) = tail.as_bytes().get(4) {
        if *next != b'&' && *next != b'\\' {
            return None;
        }
    }
    Some(code.to_string())
}

fn pcie(
    vid: &str,
    did: &str,
    vendor: &str,
    family: &str,
    chip: ChipKind,
    caps: AdapterCapabilities,
    radio_family: Option<&str>,
) -> AdapterProfile {
    AdapterProfile {
        vendor_id: vid.to_string(),
        device_id: did.to_string(),
        vendor_name: vendor.to_string(),
        family_name: family.to_string(),
        chip,
        capabilities: caps,
        bus: RadioBus::Pci,
        active: true,
        radio_family: radio_family.map(str::to_string),
        plugin_id: None,
    }
}

fn intel(did: &str, family: &str) -> AdapterProfile {
    pcie("8086", did, "Intel", family, ChipKind::Iwx, AdapterCapabilities::INTEL_DEFAULT, None)
}

/// All 33 built-in hardware profiles matching `CardCatalog.AllProfiles` in C#.
pub fn builtin_profiles() -> Vec<AdapterProfile> {
    vec![
        // Intel Qu/QuZ CNVi: AX201, 9560 class (7)
        intel("43F0", "AX201 / 9560 (Qu/QuZ)"),
        intel("A0F0", "AX201 / 9560 (Qu/QuZ)"),
        intel("02F0", "AX201 / 9560 (Qu/QuZ)"),
        intel("06F0", "AX201 / 9560 (Qu/QuZ)"),
        intel("34F0", "AX201 / 9560 (Qu/QuZ)"),
        intel("3DF0", "AX201 / 9560 (Qu/QuZ)"),
        intel("4DF0", "AX201 / 9560 (Qu/QuZ)"),
        // Intel AX200 (1)
        intel("2723", "AX200"),
        // Intel AX210/AX211/AX411 (7)
        intel("2725", "AX210 / AX211 / AX411"),
        intel("7A70", "AX210 / AX211 / AX411"),
        intel("7AF0", "AX210 / AX211 / AX411"),
        intel("51F0", "AX210 / AX211 / AX411"),
        intel("51F1", "AX210 / AX211 / AX411"),
        intel("54F0", "AX210 / AX211 / AX411"),
        intel("7F70", "AX210 / AX211 / AX411"),
        // Intel AX203 / BE201 / AX211 Ma / BE200 (4)
        intel("7740", "AX203 (Bz)"),
        pcie("8086", "A840", "Intel", "BE201 (experimental)", ChipKind::Iwx, AdapterCapabilities::BE201, None),
        intel("7E40", "AX211 (Ma, experimental)"),
        pcie("8086", "272B", "Intel", "BE200 (experimental)", ChipKind::Iwx, AdapterCapabilities::BE200, Some("be200")),
        // Realtek RTL8852CE / BE (3)
        pcie("10EC", "C852", "Realtek", "RTL8852CE", ChipKind::Rtl8852, AdapterCapabilities::RTL8852, None),
        pcie("10EC", "B852", "Realtek", "RTL8852BE", ChipKind::Rtl8852, AdapterCapabilities::RTL8852, None),
        pcie("10EC", "B85B", "Realtek", "RTL8852BE", ChipKind::Rtl8852, AdapterCapabilities::RTL8852, None),
        // Realtek RTL8922AE (1)
        pcie("10EC", "8922", "Realtek", "RTL8922AE", ChipKind::Rtw89, AdapterCapabilities::RTW89, None),
        // MediaTek MT7902 / MT7925 / MT7927 (6)
        pcie("14C3", "7902", "MediaTek", "MT7902", ChipKind::Mt7902, AdapterCapabilities::MT7902, None),
        pcie("14C3", "7925", "MediaTek", "MT7925", ChipKind::Mt7925, AdapterCapabilities::MT7925, None),
        pcie("14C3", "0717", "MediaTek", "MT7925 (RZ717)", ChipKind::Mt7925, AdapterCapabilities::MT7925, None),
        pcie("14C3", "7927", "MediaTek", "MT7927 (experimental)", ChipKind::Mt7927, AdapterCapabilities::MT7927, None),
        pcie("14C3", "6639", "MediaTek", "MT7927 (experimental)", ChipKind::Mt7927, AdapterCapabilities::MT7927, None),
        pcie("14C3", "0738", "MediaTek", "MT7927 (RZ738, experimental)", ChipKind::Mt7927, AdapterCapabilities::MT7927, None),
        // MediaTek MT7922 / MT7921 (4)
        pcie("14C3", "0616", "MediaTek", "MT7922 (RZ616)", ChipKind::Mt792x, AdapterCapabilities::MTK_CONCURRENT, None),
        pcie("14C3", "7922", "MediaTek", "MT7922", ChipKind::Mt792x, AdapterCapabilities::MTK_CONCURRENT, None),
        pcie("14C3", "7961", "MediaTek", "MT7921", ChipKind::Mt792x, AdapterCapabilities::MTK_ONDEMAND, None),
        pcie("14C3", "0608", "MediaTek", "MT7921 (RZ608)", ChipKind::Mt792x, AdapterCapabilities::MTK_ONDEMAND, None),
    ]
}

/// Converts a verified external `RadioPluginManifest` into dynamic `AdapterProfile` entries.
pub fn profiles_from_radio_plugin(manifest: &RadioPluginManifest) -> Vec<AdapterProfile> {
    manifest
        .hardware
        .iter()
        .map(|hw| AdapterProfile {
            vendor_id: hw.vid.to_ascii_uppercase(),
            device_id: hw.pid.to_ascii_uppercase(),
            vendor_name: manifest
                .publisher
                .as_deref()
                .filter(|s| !s.is_empty())
                .unwrap_or(&manifest.name)
                .to_string(),
            family_name: if hw.chip_name.is_empty() {
                manifest.name.clone()
            } else {
                hw.chip_name.clone()
            },
            chip: ChipKind::Plugin,
            capabilities: AdapterCapabilities {
                supports_concurrent_wifi: hw.concurrent || manifest.capabilities.concurrent,
                supports_fast_send: false,
                supports_aggregate: false,
                min_bar_bytes: 0x2000,
                station_on_24ghz: manifest.capabilities.band_24ghz,
            },
            bus: hw.bus,
            active: true,
            radio_family: None,
            plugin_id: Some(manifest.id.clone()),
        })
        .collect()
}

pub fn match_profile<'a>(
    profiles: &'a [AdapterProfile],
    instance_id: &str,
) -> Option<&'a AdapterProfile> {
    let (bus, vid, pid) = parse_pnp_id(instance_id)?;
    profiles.iter().find(|p| {
        p.active
            && p.bus == bus
            && p.vendor_id.eq_ignore_ascii_case(&vid)
            && p.device_id.eq_ignore_ascii_case(&pid)
    })
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn catalog_has_33_active_unique_profiles() {
        let profiles = builtin_profiles();
        assert_eq!(profiles.len(), 33);
        assert!(profiles.iter().all(|p| p.active));
        let mut seen = std::collections::HashSet::new();
        for p in &profiles {
            assert!(
                seen.insert((p.vendor_id.clone(), p.device_id.clone())),
                "duplicate profile {}:{}",
                p.vendor_id,
                p.device_id
            );
        }
    }

    #[test]
    fn parses_pcie_and_usb_ids_strictly() {
        assert_eq!(
            parse_pnp_id(r"PCI\VEN_14c3&DEV_7925&SUBSYS_000014C3&REV_00\4&1234"),
            Some((RadioBus::Pci, "14C3".into(), "7925".into()))
        );
        assert_eq!(
            parse_pnp_id(r"USB\VID_0E8D&PID_7961\000000000"),
            Some((RadioBus::Usb, "0E8D".into(), "7961".into()))
        );
        // Must reject 5-digit DEV_43F01
        assert_eq!(parse_pnp_id(r"PCI\VEN_8086&DEV_43F01\1"), None);
    }

    #[test]
    fn matches_mt7925_and_ax210() {
        let profiles = builtin_profiles();
        let mt = match_profile(&profiles, r"PCI\VEN_14C3&DEV_7925&SUBSYS_12345678\1").unwrap();
        assert_eq!(mt.chip, ChipKind::Mt7925);
        assert!(mt.capabilities.supports_concurrent_wifi);
        assert!(!mt.capabilities.station_on_24ghz);

        let ax = match_profile(&profiles, r"PCI\VEN_8086&DEV_2725\1").unwrap();
        assert_eq!(ax.chip, ChipKind::Iwx);
    }
}
