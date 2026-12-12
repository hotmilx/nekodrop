// SPDX-License-Identifier: GPL-2.0-only
//! Zero-trust `NPP-Radio v1` service-side plugin host.
//!
//! Scans `%ProgramData%\nekodrop\radios\<plugin-id>\` (or a custom directory in tests),
//! verifies `radio.json` against `radio.json.sig` using ECDSA P-256 (`OFFICIAL_STORE_PUBLIC_KEYS`),
//! verifies `entry.exe` stays inside the plugin directory and matches `entry.exeSha256`,
//! and converts valid manifests into dynamic `AdapterProfile` entries.

use crate::card_catalog::{profiles_from_radio_plugin, AdapterProfile};
use nekodrop_contracts::radio_manifest::RadioPluginManifest;
use nekodrop_contracts::service_protocol::{sha256_file, verify_ecdsa_p256};
use std::path::{Path, PathBuf};

#[derive(Debug, Clone)]
pub struct LoadedRadioPlugin {
    pub manifest: RadioPluginManifest,
    pub directory: PathBuf,
    pub exe_path: PathBuf,
    pub signed: bool,
    pub profiles: Vec<AdapterProfile>,
}

#[derive(Debug, Clone)]
pub struct BrokenRadioPlugin {
    pub folder: String,
    pub reason: String,
}

#[derive(Debug, Default)]
pub struct RadioPluginHost {
    pub plugins: Vec<LoadedRadioPlugin>,
    pub broken: Vec<BrokenRadioPlugin>,
}

impl RadioPluginHost {
    pub fn default_root() -> PathBuf {
        let base = std::env::var_os("ProgramData")
            .map(PathBuf::from)
            .unwrap_or_else(|| PathBuf::from(r"C:\ProgramData"));
        base.join("nekodrop").join("radios")
    }

    pub fn load(
        root: &Path,
        allow_unsigned_local: bool,
        trusted_keys: Option<&[&str]>,
    ) -> Self {
        let mut host = Self::default();
        let Ok(entries) = std::fs::read_dir(root) else {
            return host;
        };

        let mut dirs: Vec<PathBuf> = entries
            .filter_map(|e| e.ok().map(|e| e.path()))
            .filter(|p| p.is_dir())
            .collect();
        dirs.sort();

        for dir in dirs {
            let folder = dir
                .file_name()
                .map(|s| s.to_string_lossy().into_owned())
                .unwrap_or_default();
            if folder.starts_with('.') {
                continue;
            }
            match load_one(&dir, &folder, allow_unsigned_local, trusted_keys) {
                Ok(plugin) => host.plugins.push(plugin),
                Err(reason) => host.broken.push(BrokenRadioPlugin { folder, reason }),
            }
        }
        host
    }

    pub fn all_profiles(&self) -> Vec<AdapterProfile> {
        self.plugins
            .iter()
            .flat_map(|p| p.profiles.iter().cloned())
            .collect()
    }
}

fn load_one(
    dir: &Path,
    folder: &str,
    allow_unsigned_local: bool,
    trusted_keys: Option<&[&str]>,
) -> Result<LoadedRadioPlugin, String> {
    let manifest_path = dir.join("radio.json");
    let raw_bytes =
        std::fs::read(&manifest_path).map_err(|e| format!("cannot read radio.json: {e}"))?;
    let raw_text =
        std::str::from_utf8(&raw_bytes).map_err(|_| "radio.json is not valid UTF-8".to_string())?;
    let manifest = RadioPluginManifest::parse(raw_text).map_err(|e| e.to_string())?;

    if !manifest.id.eq_ignore_ascii_case(folder) {
        return Err(format!(
            "folder '{}' does not match manifest id '{}'",
            folder, manifest.id
        ));
    }

    let sig_path = dir.join("radio.json.sig");
    let signed = match std::fs::read_to_string(&sig_path) {
        Ok(sig) => {
            if !verify_ecdsa_p256(&raw_bytes, &sig, trusted_keys) {
                return Err("radio.json.sig failed ECDSA P-256 signature verification".into());
            }
            true
        }
        Err(_) => {
            if !allow_unsigned_local {
                return Err(
                    "radio.json.sig missing (set allowUnsignedLocalRadioPlugins=true for local dev)"
                        .into(),
                );
            }
            false
        }
    };

    let expected_sha = manifest
        .entry
        .exe_sha256
        .as_deref()
        .filter(|s| !s.is_empty())
        .ok_or_else(|| "external radio plugin requires entry.exeSha256".to_string())?;

    let canon_dir = dir
        .canonicalize()
        .map_err(|e| format!("cannot canonicalize plugin dir: {e}"))?;
    let candidate = dir.join(&manifest.entry.exe);
    let canon_exe = candidate
        .canonicalize()
        .map_err(|e| format!("entry.exe '{}' missing: {e}", manifest.entry.exe))?;
    if !canon_exe.starts_with(&canon_dir) {
        return Err("entry.exe escapes plugin directory".into());
    }

    let actual_sha =
        sha256_file(&canon_exe).map_err(|e| format!("cannot hash entry.exe: {e}"))?;
    if !actual_sha.eq_ignore_ascii_case(expected_sha) {
        return Err(format!(
            "entry.exe SHA-256 mismatch (expected {expected_sha}, got {actual_sha})"
        ));
    }

    let mut profiles = profiles_from_radio_plugin(&manifest);
    let exe_str = canon_exe.to_string_lossy().into_owned();
    for p in &mut profiles {
        if let Some(launch) = p.plugin_launch.as_mut() {
            launch.exe_path = Some(exe_str.clone());
        }
    }
    Ok(LoadedRadioPlugin {
        manifest,
        directory: canon_dir,
        exe_path: canon_exe,
        signed,
        profiles,
    })
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine as _;
    use p256::ecdsa::{signature::Signer, DerSignature, SigningKey};
    use p256::pkcs8::EncodePublicKey;

    fn test_tempdir(prefix: &str) -> tempfile::TempDir {
        let base = PathBuf::from(env!("CARGO_MANIFEST_DIR"))
            .join("..")
            .join("..")
            .join("target")
            .join("test-tmp");
        let _ = std::fs::create_dir_all(&base);
        tempfile::Builder::new()
            .prefix(prefix)
            .tempdir_in(base)
            .unwrap()
    }

    #[test]
    fn enforces_ecdsa_signature_and_sha256_pin() {
        let tmp = test_tempdir("radio-host-");
        let plugin_dir = tmp.path().join("org.example.usb-wifi");
        std::fs::create_dir_all(&plugin_dir).unwrap();
        let exe_path = plugin_dir.join("usb_radio.exe");
        std::fs::write(&exe_path, b"fake-pe-binary").unwrap();
        let exe_sha = nekodrop_contracts::service_protocol::sha256_hex(b"fake-pe-binary");

        let manifest_json = format!(
            r#"{{
              "api": 1,
              "id": "org.example.usb-wifi",
              "name": "Example USB Radio",
              "version": "1.0.0",
              "publisher": "Example",
              "entry": {{ "exe": "usb_radio.exe", "exeSha256": "{exe_sha}" }},
              "hardware": [
                {{ "bus": "usb", "vid": "0E8D", "pid": "7961", "driver": "winusb", "chipName": "MT7921U", "concurrent": false }}
              ]
            }}"#
        );
        std::fs::write(plugin_dir.join("radio.json"), &manifest_json).unwrap();

        // 1. Unsigned rejected by default
        let host_strict = RadioPluginHost::load(tmp.path(), false, None);
        assert!(host_strict.plugins.is_empty());
        assert_eq!(host_strict.broken.len(), 1);

        // 2. Unsigned accepted only with explicit dev opt-in
        let host_dev = RadioPluginHost::load(tmp.path(), true, None);
        assert_eq!(host_dev.plugins.len(), 1);
        assert!(!host_dev.plugins[0].signed);
        assert_eq!(host_dev.all_profiles().len(), 1);

        // 3. Valid ECDSA P-256 signature accepted in strict mode
        let signing_key = SigningKey::from_slice(&[7u8; 32]).unwrap();
        let spki = signing_key.verifying_key().to_public_key_der().unwrap();
        let b64 = base64::engine::general_purpose::STANDARD;
        let pub_b64 = b64.encode(spki.as_bytes());
        let sig: DerSignature = signing_key.sign(manifest_json.as_bytes());
        std::fs::write(plugin_dir.join("radio.json.sig"), b64.encode(sig.as_bytes())).unwrap();

        let keys = [pub_b64.as_str()];
        let host_signed = RadioPluginHost::load(tmp.path(), false, Some(&keys));
        assert_eq!(host_signed.plugins.len(), 1);
        assert!(host_signed.plugins[0].signed);

        // 4. Tampering with exe breaks SHA-256 pin even with valid manifest signature
        std::fs::write(&exe_path, b"tampered-binary").unwrap();
        let host_tampered = RadioPluginHost::load(tmp.path(), false, Some(&keys));
        assert!(host_tampered.plugins.is_empty());
        assert!(host_tampered.broken[0].reason.contains("SHA-256 mismatch"));
    }
}
