// SPDX-License-Identifier: GPL-2.0-only
//! The TLS identity: a self-signed certificate (made here, no OpenSSL needed)
//! or, for Contacts Only, the Apple ID AirDrop identity in NEKODROP_IDENTITY.
//!
//! The Apple ID folder holds certificate.der, key.pk8.der,
//! validation_record.cms, optionally intermediate.der and contact_hashes.txt.
//! With one, the certificate goes on TLS (both sides), the record is sent as
//! Receiver/SenderRecordData, and the owner's hash prefixes go into the
//! Bluetooth beacon, the way a Mac does.
use regex::bytes::Regex;
use rustls::client::danger::{HandshakeSignatureValid, ServerCertVerified, ServerCertVerifier};
use rustls::pki_types::{CertificateDer, PrivateKeyDer, PrivatePkcs8KeyDer, ServerName, UnixTime};
use rustls::{ClientConfig, DigitallySignedStruct, ServerConfig, SignatureScheme};
use std::collections::HashSet;
use std::path::{Path, PathBuf};
use std::sync::{Arc, OnceLock};

const CERTIFICATE: &str = "certificate.self-signed.pem";
const KEY: &str = "key.self-signed.pem";

#[derive(Debug)]
pub struct IdentityError(pub String);
impl std::fmt::Display for IdentityError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        f.write_str(&self.0)
    }
}

pub fn default_keys_dir() -> PathBuf {
    let base = std::env::var_os("LOCALAPPDATA")
        .map(PathBuf::from)
        .or_else(|| std::env::var_os("HOME").map(PathBuf::from))
        .unwrap_or_else(|| PathBuf::from("."));
    base.join("winawdl").join("keys")
}

#[allow(deprecated)]
fn provider() -> Arc<rustls::crypto::CryptoProvider> {
    Arc::new(rustls::crypto::ring::default_provider())
}

type Chain = (Vec<CertificateDer<'static>>, PrivateKeyDer<'static>);

/// The self-signed pair, created on first use; one the Python engine made
/// with OpenSSL is reused, so the iPhone sees the same certificate.
pub fn self_signed(keys_dir: &Path) -> Result<Chain, IdentityError> {
    let cert_path = keys_dir.join(CERTIFICATE);
    let key_path = keys_dir.join(KEY);
    if cert_path.is_file() && key_path.is_file() {
        if let Ok(pair) = load_pem(&cert_path, &key_path) {
            return Ok(pair);
        }
        log::warn!("the stored self-signed certificate cannot be read; making a new one");
    }
    std::fs::create_dir_all(keys_dir).map_err(|e| IdentityError(format!("{}: {e}", keys_dir.display())))?;
    let (der_bytes, pem) = generate_keypair_pkcs8()?;
    let pkcs8 = PrivatePkcs8KeyDer::from(der_bytes);
    let kp = rcgen::KeyPair::from_pkcs8_der_and_sign_algo(&pkcs8, &rcgen::PKCS_RSA_SHA256)
        .or_else(|_| rcgen::KeyPair::from_pkcs8_der_and_sign_algo(&pkcs8, &rcgen::PKCS_ECDSA_P256_SHA256))
        .map_err(|e| IdentityError(e.to_string()))?;
    let mut params = rcgen::CertificateParams::new(Vec::<String>::new()).map_err(|e| IdentityError(e.to_string()))?;
    params.distinguished_name.push(rcgen::DnType::CommonName, "AirDrop receiver");
    let cert = params.self_signed(&kp).map_err(|e| IdentityError(e.to_string()))?;
    std::fs::write(&cert_path, cert.pem()).map_err(|e| IdentityError(e.to_string()))?;
    std::fs::write(&key_path, pem.as_bytes()).map_err(|e| IdentityError(e.to_string()))?;
    Ok((vec![cert.der().clone()], PrivateKeyDer::Pkcs8(pkcs8)))
}

#[cfg(windows)]
fn generate_keypair_pkcs8() -> Result<(Vec<u8>, String), IdentityError> {
    use base64::Engine;
    use windows::Win32::Security::Cryptography::{
        BCryptCloseAlgorithmProvider, BCryptDestroyKey, BCryptExportKey, BCryptFinalizeKeyPair,
        BCryptGenerateKeyPair, BCryptOpenAlgorithmProvider, BCRYPT_ALG_HANDLE, BCRYPT_KEY_HANDLE,
        BCRYPT_OPEN_ALGORITHM_PROVIDER_FLAGS, BCRYPT_RSAFULLPRIVATE_BLOB, BCRYPT_RSA_ALGORITHM,
    };

    struct AlgGuard(BCRYPT_ALG_HANDLE);
    impl Drop for AlgGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = BCryptCloseAlgorithmProvider(self.0, 0);
            }
        }
    }
    struct KeyGuard(BCRYPT_KEY_HANDLE);
    impl Drop for KeyGuard {
        fn drop(&mut self) {
            unsafe {
                let _ = BCryptDestroyKey(self.0);
            }
        }
    }

    let mut alg = BCRYPT_ALG_HANDLE::default();
    unsafe { BCryptOpenAlgorithmProvider(&mut alg, BCRYPT_RSA_ALGORITHM, None, BCRYPT_OPEN_ALGORITHM_PROVIDER_FLAGS(0)) }
        .ok()
        .map_err(|e| IdentityError(format!("BCryptOpenAlgorithmProvider: {e}")))?;
    let _alg_guard = AlgGuard(alg);

    let mut key = BCRYPT_KEY_HANDLE::default();
    unsafe { BCryptGenerateKeyPair(alg, &mut key, 2048, 0) }
        .ok()
        .map_err(|e| IdentityError(format!("BCryptGenerateKeyPair: {e}")))?;
    let _key_guard = KeyGuard(key);

    unsafe { BCryptFinalizeKeyPair(key, 0) }
        .ok()
        .map_err(|e| IdentityError(format!("BCryptFinalizeKeyPair: {e}")))?;

    let mut blob_len = 0u32;
    unsafe { BCryptExportKey(key, None, BCRYPT_RSAFULLPRIVATE_BLOB, None, &mut blob_len, 0) }
        .ok()
        .map_err(|e| IdentityError(format!("BCryptExportKey size: {e}")))?;

    let mut blob = vec![0u8; blob_len as usize];
    unsafe { BCryptExportKey(key, None, BCRYPT_RSAFULLPRIVATE_BLOB, Some(&mut blob), &mut blob_len, 0) }
        .ok()
        .map_err(|e| IdentityError(format!("BCryptExportKey: {e}")))?;
    blob.truncate(blob_len as usize);

    if blob.len() < 24 {
        return Err(IdentityError("short RSA key blob".into()));
    }
    let u32_le = |off: usize| u32::from_le_bytes(blob[off..off + 4].try_into().unwrap()) as usize;
    let cb_pub_exp = u32_le(8);
    let cb_mod = u32_le(12);
    let cb_p1 = u32_le(16);
    let cb_p2 = u32_le(20);

    let mut off = 24;
    let take = |off: &mut usize, len: usize| -> Result<&[u8], IdentityError> {
        let end = off.checked_add(len).filter(|&e| e <= blob.len()).ok_or_else(|| IdentityError("truncated RSA key blob".into()))?;
        let slice = &blob[*off..end];
        *off = end;
        Ok(slice)
    };
    let e = take(&mut off, cb_pub_exp)?;
    let n = take(&mut off, cb_mod)?;
    let p = take(&mut off, cb_p1)?;
    let q = take(&mut off, cb_p2)?;
    let dp = take(&mut off, cb_p1)?;
    let dq = take(&mut off, cb_p2)?;
    let qinv = take(&mut off, cb_p1)?;
    let d = take(&mut off, cb_mod)?;

    let mut pkcs1_body = Vec::with_capacity(1400);
    der_integer(&mut pkcs1_body, &[0]);
    for int_bytes in [n, e, d, p, q, dp, dq, qinv] {
        der_integer(&mut pkcs1_body, int_bytes);
    }
    let pkcs1 = der_tlv(0x30, &pkcs1_body);

    // AlgorithmIdentifier: SEQUENCE { OID 1.2.840.113549.1.1.1 (rsaEncryption), NULL }
    const RSA_ALG_ID: &[u8] = &[
        0x30, 0x0d, 0x06, 0x09, 0x2a, 0x86, 0x48, 0x86, 0xf7, 0x0d, 0x01, 0x01, 0x01, 0x05, 0x00,
    ];
    let mut pkcs8_body = Vec::with_capacity(pkcs1.len() + 32);
    der_integer(&mut pkcs8_body, &[0]);
    pkcs8_body.extend_from_slice(RSA_ALG_ID);
    pkcs8_body.extend_from_slice(&der_tlv(0x04, &pkcs1));
    let pkcs8 = der_tlv(0x30, &pkcs8_body);

    let b64 = base64::engine::general_purpose::STANDARD.encode(&pkcs8);
    let mut pem = String::from("-----BEGIN PRIVATE KEY-----\n");
    for chunk in b64.as_bytes().chunks(64) {
        pem.push_str(std::str::from_utf8(chunk).unwrap());
        pem.push('\n');
    }
    pem.push_str("-----END PRIVATE KEY-----\n");
    Ok((pkcs8, pem))
}

#[cfg(not(windows))]
fn generate_keypair_pkcs8() -> Result<(Vec<u8>, String), IdentityError> {
    let kp = rcgen::KeyPair::generate().map_err(|e| IdentityError(e.to_string()))?;
    Ok((kp.serialize_der(), kp.serialize_pem()))
}

fn der_len(out: &mut Vec<u8>, len: usize) {
    if len < 0x80 {
        out.push(len as u8);
    } else {
        let be = len.to_be_bytes();
        let first = be.iter().position(|&b| b != 0).unwrap_or(be.len() - 1);
        let slice = &be[first..];
        out.push(0x80 | (slice.len() as u8));
        out.extend_from_slice(slice);
    }
}

fn der_tlv(tag: u8, body: &[u8]) -> Vec<u8> {
    let mut out = Vec::with_capacity(4 + body.len());
    out.push(tag);
    der_len(&mut out, body.len());
    out.extend_from_slice(body);
    out
}

fn der_integer(out: &mut Vec<u8>, bytes: &[u8]) {
    let first = bytes.iter().position(|&b| b != 0).unwrap_or(bytes.len().saturating_sub(1));
    let trimmed = if bytes.is_empty() { &[0u8][..] } else { &bytes[first..] };
    let pad = (trimmed[0] & 0x80 != 0) as usize;
    out.push(0x02);
    der_len(out, trimmed.len() + pad);
    if pad == 1 {
        out.push(0x00);
    }
    out.extend_from_slice(trimmed);
}

fn load_pem(cert: &Path, key: &Path) -> Result<Chain, IdentityError> {
    let e = |x: std::io::Error| IdentityError(x.to_string());
    let certs: Vec<_> = rustls_pemfile::certs(&mut std::io::BufReader::new(std::fs::File::open(cert).map_err(e)?))
        .collect::<Result<_, _>>()
        .map_err(e)?;
    let key = rustls_pemfile::private_key(&mut std::io::BufReader::new(std::fs::File::open(key).map_err(e)?))
        .map_err(e)?
        .ok_or_else(|| IdentityError("no key".into()))?;
    if certs.is_empty() {
        return Err(IdentityError("no certificate".into()));
    }
    Ok((certs, key))
}

/// The Apple ID AirDrop identity, when NEKODROP_IDENTITY names a complete one.
pub struct AppleId {
    dir: PathBuf,
    pub contacts_only: bool,
}

static APPLE: OnceLock<Option<AppleId>> = OnceLock::new();

pub fn apple() -> Option<&'static AppleId> {
    APPLE
        .get_or_init(|| {
            let dir = PathBuf::from(std::env::var_os("NEKODROP_IDENTITY")?);
            let present = ["certificate.der", "key.pk8.der", "validation_record.cms"].iter().all(|n| dir.join(n).is_file());
            present.then(|| AppleId { dir, contacts_only: std::env::var("NEKODROP_RECEIVE").as_deref() == Ok("contacts") })
        })
        .as_ref()
}

impl AppleId {
    fn read(&self, name: &str) -> Option<Vec<u8>> {
        std::fs::read(self.dir.join(name)).ok()
    }

    /// The validation record, read fresh: appleid.exe renews it while we run.
    pub fn record(&self) -> Option<Vec<u8>> {
        self.read("validation_record.cms")
    }

    pub fn chain(&self) -> Option<Chain> {
        let mut certs = vec![CertificateDer::from(self.read("certificate.der")?)];
        if let Some(i) = self.read("intermediate.der") {
            certs.push(CertificateDer::from(i));
        }
        let key = PrivateKeyDer::Pkcs8(PrivatePkcs8KeyDer::from(self.read("key.pk8.der")?));
        Some((certs, key))
    }

    pub fn contacts(&self) -> HashSet<String> {
        let Some(text) = self.read("contact_hashes.txt") else { return HashSet::new() };
        String::from_utf8_lossy(&text)
            .lines()
            .map(|l| l.trim().to_lowercase())
            .filter(|l| l.len() == 64)
            .collect()
    }

    /// Whether a sender's record belongs to the owner or a contact.
    pub fn is_contact(&self, sender_record: Option<&[u8]>) -> bool {
        let Some(sr) = sender_record.filter(|r| !r.is_empty()) else { return false };
        if let (Some(own), Some(theirs)) = (self.record().as_deref().and_then(alt_dsid), alt_dsid(sr)) {
            if own == theirs {
                return true;
            }
        }
        let (emails, phones) = record_hashes(sr);
        let known = self.contacts();
        emails.iter().chain(phones.iter()).any(|h| known.contains(h))
    }

    /// The beacon's four two-byte prefixes as 16 hex digits.
    pub fn ble_hashes(&self) -> String {
        let (emails, phones) = record_hashes(&self.record().unwrap_or_default());
        let first2 = |v: &Vec<String>, i: usize| v.get(i).map(|h| h[..4].to_string()).unwrap_or_else(|| "0000".into());
        format!("{}{}{}{}", first2(&emails, 0), first2(&phones, 0), first2(&emails, 0), first2(&emails, 1))
    }
}

fn hex_re() -> &'static Regex {
    static R: OnceLock<Regex> = OnceLock::new();
    R.get_or_init(|| Regex::new(r"<string>\s*([0-9A-Fa-f]{64})\s*</string>").unwrap())
}
fn data_re() -> &'static Regex {
    static R: OnceLock<Regex> = OnceLock::new();
    R.get_or_init(|| Regex::new(r"<data>\s*([A-Za-z0-9+/=\s]+?)\s*</data>").unwrap())
}

fn array<'a>(blob: &'a [u8], key: &[u8]) -> &'a [u8] {
    let needle = [b"<key>".as_slice(), key, b"</key>"].concat();
    let Some(at) = find(blob, &needle, 0) else { return b"" };
    let Some(start) = find(blob, b"<array>", at) else { return b"" };
    let Some(end) = find(blob, b"</array>", start) else { return b"" };
    &blob[start..end]
}

fn find(h: &[u8], n: &[u8], from: usize) -> Option<usize> {
    h.get(from..)?.windows(n.len()).position(|w| w == n).map(|p| p + from)
}

fn hashes(body: &[u8]) -> Vec<String> {
    use base64::Engine;
    let mut out: Vec<String> = hex_re().captures_iter(body).map(|c| String::from_utf8_lossy(&c[1]).to_lowercase()).collect();
    for c in data_re().captures_iter(body) {
        let compact: Vec<u8> = c[1].iter().copied().filter(|b| !b.is_ascii_whitespace()).collect();
        if let Ok(raw) = base64::engine::general_purpose::STANDARD.decode(compact) {
            if raw.len() == 32 {
                out.push(hex::encode(raw));
            }
        }
    }
    out
}

/// (email hashes, phone hashes) a record vouches for. Read without checking it.
pub fn record_hashes(blob: &[u8]) -> (Vec<String>, Vec<String>) {
    if blob.is_empty() {
        return (vec![], vec![]);
    }
    (hashes(array(blob, b"ValidatedEmailHashes")), hashes(array(blob, b"ValidatedPhoneHashes")))
}

pub fn alt_dsid(blob: &[u8]) -> Option<String> {
    static R: OnceLock<Regex> = OnceLock::new();
    let re = R.get_or_init(|| Regex::new(r"<key>altDsID</key>\s*<string>\s*([^<]+?)\s*</string>").unwrap());
    re.captures(blob).map(|c| String::from_utf8_lossy(&c[1]).into_owned())
}

/// Whether the receiver answers this sender: always for Everyone; for
/// Contacts Only, the owner's devices and contacts.
pub fn allowed(sender_record: Option<&[u8]>) -> bool {
    match apple() {
        Some(a) if a.contacts_only => a.is_contact(sender_record),
        _ => true,
    }
}

pub fn is_contact(sender_record: Option<&[u8]>) -> bool {
    apple().is_some_and(|a| a.is_contact(sender_record))
}

pub fn record() -> Option<Vec<u8>> {
    apple().and_then(|a| a.record())
}

pub fn server_config(keys_dir: &Path) -> Result<Arc<ServerConfig>, IdentityError> {
    let builder = ServerConfig::builder_with_provider(provider())
        .with_safe_default_protocol_versions()
        .map_err(|e| IdentityError(e.to_string()))?
        .with_no_client_auth();
    if let Some((certs, key)) = apple().and_then(|a| a.chain()) {
        match builder.clone().with_single_cert(certs, key) {
            Ok(c) => return Ok(Arc::new(tune_server(c))),
            Err(e) => log::warn!("Apple ID identity unusable, staying anonymous: {e}"),
        }
    }
    let (certs, key) = self_signed(keys_dir)?;
    let c = builder.with_single_cert(certs, key).map_err(|e| IdentityError(e.to_string()))?;
    Ok(Arc::new(tune_server(c)))
}

fn tune_server(mut c: ServerConfig) -> ServerConfig {
    c.max_fragment_size = None;
    c.send_tls13_tickets = 0;
    c
}

/// Senders present no client certificate unless they have an Apple ID one:
/// an iPhone rejects a self-signed one with "bad certificate".
pub fn client_config() -> Arc<ClientConfig> {
    let b = ClientConfig::builder_with_provider(provider())
        .with_safe_default_protocol_versions()
        .expect("protocol versions")
        .dangerous()
        .with_custom_certificate_verifier(Arc::new(AcceptAny));
    if let Some((certs, key)) = apple().and_then(|a| a.chain()) {
        match b.clone().with_client_auth_cert(certs, key) {
            Ok(c) => return Arc::new(c),
            Err(e) => log::warn!("Apple ID identity unusable for sending: {e}"),
        }
    }
    Arc::new(b.with_no_client_auth())
}

/// Receivers present self-signed certificates; nothing vouches for them, so
/// none is checked (as the AirDrop protocol itself does for Everyone).
#[derive(Debug)]
struct AcceptAny;

impl ServerCertVerifier for AcceptAny {
    fn verify_server_cert(&self, _: &CertificateDer<'_>, _: &[CertificateDer<'_>], _: &ServerName<'_>, _: &[u8], _: UnixTime) -> Result<ServerCertVerified, rustls::Error> {
        Ok(ServerCertVerified::assertion())
    }
    fn verify_tls12_signature(&self, _: &[u8], _: &CertificateDer<'_>, _: &DigitallySignedStruct) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }
    fn verify_tls13_signature(&self, _: &[u8], _: &CertificateDer<'_>, _: &DigitallySignedStruct) -> Result<HandshakeSignatureValid, rustls::Error> {
        Ok(HandshakeSignatureValid::assertion())
    }
    #[allow(deprecated)]
    fn supported_verify_schemes(&self) -> Vec<SignatureScheme> {
        rustls::crypto::ring::default_provider().signature_verification_algorithms.supported_schemes()
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn self_signed_round_trip() {
        let dir = std::env::temp_dir().join(format!("nd-id-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        let (certs1, _) = self_signed(&dir).unwrap();
        assert_eq!(certs1.len(), 1);
        let (certs2, _) = load_pem(&dir.join(CERTIFICATE), &dir.join(KEY)).unwrap();
        assert_eq!(certs1, certs2);
        assert!(server_config(&dir).is_ok());
        let _ = std::fs::remove_dir_all(&dir);
    }
}
