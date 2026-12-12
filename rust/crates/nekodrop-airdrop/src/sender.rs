// SPDX-License-Identifier: GPL-2.0-only
//! AirDrop HTTPS sender: probes receivers on `/Discover`, sends `/Ask` for
//! files or native web URLs, and streams `cpio` -> `DVZip` -> chunked HTTP
//! over TLS on `/Upload`.

use crate::cpio::{self, DIRECTORY_MODE, FILE_MODE};
use crate::dvzip::Encoder;
use crate::engine::{Events, PROGRESS_GAP};
use crate::http::{self, Conn, Framing};
use crate::identity;
use crate::receiver::{is_web_link, tune_socket, DEFAULT_MODEL};
use crate::common::names::casefold;
use crate::common::time::now_secs;
use plist::Value as PlistValue;
use std::collections::HashSet;
use std::io;
use std::net::{Ipv6Addr, SocketAddr, SocketAddrV6};
use std::path::PathBuf;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, UNIX_EPOCH};
use tokio::io::AsyncReadExt;
use tokio::net::TcpStream;
use tokio::sync::Notify;
use tokio_rustls::client::TlsStream;
use tokio_rustls::rustls::pki_types::ServerName;
use tokio_rustls::rustls::{AlertDescription, ClientConfig};
use tokio_rustls::TlsConnector;

pub const CONNECT_TIMEOUT: Duration = Duration::from_secs(10);
pub const ASK_TIMEOUT: Duration = Duration::from_secs(90);
pub const UPLOAD_IDLE_TIMEOUT: Duration = Duration::from_secs(30);
const IO_BLOCK_BYTES: usize = 512 * 1024;
const CHUNK_FLUSH_BYTES: usize = 64 * 1024;
const MAX_RESPONSE_BYTES: u64 = 1024 * 1024;

#[derive(Clone, Debug)]
pub struct OutgoingFile {
    pub path: PathBuf,
    pub name: String,
    pub size: u64,
    pub mtime: u64,
}

#[derive(Clone, Copy, Debug, PartialEq, Eq)]
pub enum Outcome {
    Sent,
    Declined,
    Refused,
}

impl Outcome {
    pub fn as_str(self) -> &'static str {
        match self {
            Outcome::Sent => "sent",
            Outcome::Declined => "declined",
            Outcome::Refused => "refused",
        }
    }
}

#[derive(Debug)]
pub enum ProbeError {
    Unwilling(String),
    Unreachable { phase: &'static str, port: u16, detail: String },
}

impl std::fmt::Display for ProbeError {
    fn fmt(&self, f: &mut std::fmt::Formatter<'_>) -> std::fmt::Result {
        match self {
            ProbeError::Unwilling(s) => f.write_str(s),
            ProbeError::Unreachable { phase, port, detail } => write!(f, "{phase}:{port} {detail}"),
        }
    }
}

#[derive(Debug)]
pub enum DeliverError {
    Cancelled,
    Timeout { was_accepted: bool },
    Retryable { ask_drop: bool, refused: bool, reached: bool, detail: String },
    Failed { reached: bool, detail: String },
}

pub fn outgoing(paths: &[String]) -> Result<Vec<OutgoingFile>, (&'static str, String)> {
    let mut files = Vec::with_capacity(paths.len());
    let mut seen = HashSet::new();
    for raw in paths {
        let p = PathBuf::from(raw);
        let meta = match std::fs::metadata(&p) {
            Ok(m) => m,
            Err(e) if e.kind() == io::ErrorKind::PermissionDenied => {
                return Err(("unreadable", format!("{raw}: {e}")));
            }
            Err(_) => return Err(("not_a_file", format!("{raw} is not a file"))),
        };
        if !meta.is_file() {
            return Err(("not_a_file", format!("{raw} is not a file")));
        }
        let name = p
            .file_name()
            .map(|n| n.to_string_lossy().into_owned())
            .filter(|n| !n.is_empty())
            .ok_or_else(|| ("not_a_file", format!("{raw} is not a file")))?;
        if !seen.insert(casefold(&name)) {
            return Err(("same_name", "two of the files have the same name".into()));
        }
        let mtime = meta
            .modified()
            .ok()
            .and_then(|t| t.duration_since(UNIX_EPOCH).ok())
            .map(|d| d.as_secs())
            .unwrap_or(0);
        files.push(OutgoingFile {
            path: p,
            name,
            size: meta.len(),
            mtime,
        });
    }
    Ok(files)
}

pub fn outgoing_urls(urls: &[String]) -> Result<Vec<String>, (&'static str, String)> {
    let cleaned: Vec<String> = urls.iter().map(|u| u.trim().to_string()).filter(|u| !u.is_empty()).collect();
    if cleaned.is_empty() {
        return Err(("not_a_link", "no URL to send".into()));
    }
    for u in &cleaned {
        if !is_web_link(u) {
            return Err(("not_a_link", format!("{u} is not a web URL")));
        }
    }
    Ok(cleaned)
}

pub fn archive_bytes(files: &[OutgoingFile]) -> u64 {
    let names: Vec<String> = files.iter().map(|f| format!("./{}", f.name)).collect();
    let iter = std::iter::once((".", 0u64)).chain(names.iter().zip(files.iter()).map(|(n, f)| (n.as_str(), f.size)));
    cpio::archive_length(iter)
}

pub fn uniform_type(name: &str) -> &'static str {
    let ext = PathBuf::from(name)
        .extension()
        .map(|e| format!(".{}", e.to_string_lossy().to_ascii_lowercase()))
        .unwrap_or_default();
    match ext.as_str() {
        ".jpg" | ".jpeg" => "public.jpeg",
        ".png" => "public.png",
        ".heic" => "public.heic",
        ".gif" => "com.compuserve.gif",
        ".mov" => "com.apple.quicktime-movie",
        ".mp4" => "public.mpeg-4",
        ".m4v" => "com.apple.m4v-video",
        ".mp3" => "public.mp3",
        ".pdf" => "com.adobe.pdf",
        ".txt" => "public.plain-text",
        ".zip" => "public.zip-archive",
        _ => "public.data",
    }
}

fn is_cert_refusal(err: &io::Error) -> bool {
    let mut cur: Option<&(dyn std::error::Error + 'static)> = err.get_ref().map(|e| e as &(dyn std::error::Error + 'static));
    while let Some(e) = cur {
        if let Some(re) = e.downcast_ref::<tokio_rustls::rustls::Error>() {
            if let tokio_rustls::rustls::Error::AlertReceived(alert) = re {
                return matches!(
                    alert,
                    AlertDescription::BadCertificate
                        | AlertDescription::CertificateUnknown
                        | AlertDescription::UnknownCA
                        | AlertDescription::AccessDenied
                );
            }
        }
        cur = e.source();
    }
    false
}

fn format_host(address: Ipv6Addr, scope: u32) -> String {
    if scope != 0 {
        format!("[{address}%{scope}]")
    } else {
        format!("[{address}]")
    }
}

async fn connect_tls(
    address: Ipv6Addr,
    port: u16,
    scope: u32,
    tls: &Arc<ClientConfig>,
    timeout: Duration,
) -> Result<TlsStream<TcpStream>, ProbeError> {
    let target = SocketAddr::V6(SocketAddrV6::new(address, port, 0, scope));
    let tcp = match tokio::time::timeout(timeout, TcpStream::connect(target)).await {
        Ok(Ok(s)) => s,
        Ok(Err(e)) => {
            return Err(ProbeError::Unreachable {
                phase: "tcp",
                port,
                detail: e.to_string(),
            });
        }
        Err(_) => {
            return Err(ProbeError::Unreachable {
                phase: "tcp",
                port,
                detail: "timed out".into(),
            });
        }
    };
    tune_socket(&tcp);
    let connector = TlsConnector::from(tls.clone());
    let server_name = ServerName::try_from("airdrop.local").unwrap();
    match tokio::time::timeout(timeout, connector.connect(server_name, tcp)).await {
        Ok(Ok(s)) => Ok(s),
        Ok(Err(e)) => {
            if is_cert_refusal(&e) {
                return Err(ProbeError::Unwilling(e.to_string()));
            }
            Err(ProbeError::Unreachable {
                phase: "tls",
                port,
                detail: e.to_string(),
            })
        }
        Err(_) => Err(ProbeError::Unreachable {
            phase: "tls",
            port,
            detail: "timed out".into(),
        }),
    }
}

async fn post_plist<S: tokio::io::AsyncRead + tokio::io::AsyncWrite + Unpin>(
    conn: &mut Conn<S>,
    host_hdr: &str,
    path: &str,
    dict: &plist::Dictionary,
    timeout: Duration,
) -> Result<(u16, Vec<u8>), io::Error> {
    let mut body = Vec::with_capacity(512);
    plist::to_writer_binary(&mut body, &PlistValue::Dictionary(dict.clone()))
        .map_err(|e| io::Error::new(io::ErrorKind::InvalidData, e))?;
    let head = format!(
        "POST {path} HTTP/1.1\r\nHost: {host_hdr}\r\nUser-Agent: AirDrop/1.0\r\nConnection: keep-alive\r\nContent-Type: application/octet-stream\r\nContent-Length: {}\r\n\r\n",
        body.len()
    );
    tokio::time::timeout(timeout, async {
        conn.write_all(head.as_bytes()).await?;
        conn.write_all(&body).await?;
        conn.flush().await
    })
    .await
    .map_err(|_| io::Error::new(io::ErrorKind::TimedOut, "write timed out"))??;

    let resp_head = conn
        .read_head(timeout)
        .await?
        .ok_or_else(|| io::Error::new(io::ErrorKind::UnexpectedEof, "remote disconnected"))?;
    let status = resp_head.status();
    let resp_body = match http::framing(&resp_head, MAX_RESPONSE_BYTES) {
        Ok(Framing::Length(0)) => Vec::new(),
        Ok(_) => conn
            .read_small_body(&resp_head, MAX_RESPONSE_BYTES, timeout)
            .await
            .map_err(|e| {
                let kind = if e.status == 408 { io::ErrorKind::TimedOut } else { io::ErrorKind::InvalidData };
                io::Error::new(kind, e.message)
            })?,
        Err(_) => Vec::new(),
    };
    Ok((status, resp_body))
}

pub async fn receiver_identity(
    address: Ipv6Addr,
    port: u16,
    scope: u32,
    tls: Arc<ClientConfig>,
) -> Result<Option<(String, Option<String>)>, ProbeError> {
    let stream = connect_tls(address, port, scope, &tls, CONNECT_TIMEOUT).await?;
    let mut conn = Conn::new(stream);
    let mut dict = plist::Dictionary::new();
    if let Some(rec) = identity::record() {
        dict.insert("SenderRecordData".into(), PlistValue::Data(rec));
    }
    let host_hdr = format_host(address, scope);
    let (status, body) = post_plist(&mut conn, &host_hdr, "/Discover", &dict, CONNECT_TIMEOUT)
        .await
        .map_err(|e| ProbeError::Unreachable {
            phase: "http",
            port,
            detail: e.to_string(),
        })?;
    if status != 200 {
        return Ok(None);
    }
    let Ok(PlistValue::Dictionary(ans)) = plist::from_bytes::<PlistValue>(&body) else {
        return Ok(None);
    };
    let Some(name) = ans.get("ReceiverComputerName").and_then(|v| v.as_string()).filter(|s| !s.is_empty()) else {
        return Ok(None);
    };
    let model = ans.get("ReceiverModelName").and_then(|v| v.as_string()).map(str::to_string);
    Ok(Some((name.to_string(), model)))
}

pub struct SendWatch {
    events: Arc<Events>,
    pub key: String,
    pub total: u64,
    pub cancelled: AtomicBool,
    pub reached: AtomicBool,
    pub was_accepted: AtomicBool,
    pub abort: Notify,
    said: Mutex<Option<Instant>>,
    on_progress: Mutex<Option<Box<dyn Fn() + Send + Sync>>>,
}

impl SendWatch {
    pub fn new(events: Arc<Events>, key: String, total: u64, on_progress: Box<dyn Fn() + Send + Sync>) -> Arc<Self> {
        Arc::new(SendWatch {
            events,
            key,
            total,
            cancelled: AtomicBool::new(false),
            reached: AtomicBool::new(false),
            was_accepted: AtomicBool::new(false),
            abort: Notify::new(),
            said: Mutex::new(None),
            on_progress: Mutex::new(Some(on_progress)),
        })
    }

    pub fn state(&self, state: &str, done: Option<u64>, reason: Option<&str>, detail: Option<&str>) {
        let mut obj = serde_json::json!({
            "id": self.key,
            "state": state,
            "total": self.total,
        });
        if let Some(d) = done {
            obj["done"] = serde_json::json!(d);
        }
        if let Some(r) = reason {
            obj["reason"] = serde_json::json!(r);
        }
        if let Some(det) = detail {
            obj["detail"] = serde_json::json!(det);
        }
        self.events.say("send", obj);
    }

    pub fn connected(&self) {
        self.reached.store(true, Ordering::Release);
    }

    pub fn accepted(&self) {
        self.was_accepted.store(true, Ordering::Release);
        self.state("sending", Some(0), None, None);
    }

    pub fn progress(&self, done: u64) {
        if let Some(cb) = self.on_progress.lock().unwrap().as_ref() {
            cb();
        }
        let now = Instant::now();
        {
            let mut s = self.said.lock().unwrap();
            if s.is_some_and(|t| now.duration_since(t) < PROGRESS_GAP) {
                return;
            }
            *s = Some(now);
        }
        self.state("sending", Some(done.min(self.total)), None, None);
    }

    pub fn uploaded(&self) {
        self.state("finishing", Some(self.total), None, None);
    }

    pub fn cancel(&self) {
        self.cancelled.store(true, Ordering::Release);
        self.abort.notify_waiters();
    }
}

/// The largest FileIcon preview /Ask carries, as the client and engine.py cap it.
pub const FILE_ICON_MAX_BYTES: usize = 98_304;

/// The FileIcon a `send` command carries: base64 of a JP2/JPEG thumbnail the
/// client made. Anything malformed or out of range is dropped, as engine.py does.
pub fn file_icon(raw: Option<&str>) -> Option<Vec<u8>> {
    use base64::Engine;
    let raw = raw.filter(|s| (16..=140_000).contains(&s.len()))?;
    let icon = base64::engine::general_purpose::STANDARD.decode(raw).ok()?;
    (16..=FILE_ICON_MAX_BYTES).contains(&icon.len()).then_some(icon)
}

fn ask_body(sender_name: &str, files: &[OutgoingFile], transfer_id: &str, file_icon: Option<&[u8]>) -> plist::Dictionary {
    let mut tid = plist::Dictionary::new();
    tid.insert("id".into(), PlistValue::String(transfer_id.into()));
    let mut ttype = plist::Dictionary::new();
    ttype.insert("files".into(), PlistValue::Dictionary(plist::Dictionary::new()));

    let mut plist_files = Vec::with_capacity(files.len());
    for f in files {
        let mut fd = plist::Dictionary::new();
        fd.insert("FileName".into(), PlistValue::String(f.name.clone()));
        fd.insert("FileType".into(), PlistValue::String(uniform_type(&f.name).into()));
        fd.insert("FileSize".into(), PlistValue::Integer((f.size as i64).into()));
        fd.insert("FileBomPath".into(), PlistValue::String(format!("./{}", f.name)));
        fd.insert("FileIsDirectory".into(), PlistValue::Boolean(false));
        fd.insert("ShouldConvertMediaFormats".into(), PlistValue::Boolean(false));
        plist_files.push(PlistValue::Dictionary(fd));
    }

    let mut dict = plist::Dictionary::new();
    dict.insert("TransferID".into(), PlistValue::Dictionary(tid));
    dict.insert("TransferType".into(), PlistValue::Dictionary(ttype));
    dict.insert("SenderID".into(), PlistValue::String(hex::encode(rand::random::<[u8; 6]>())));
    dict.insert("BundleID".into(), PlistValue::String("com.apple.finder".into()));
    dict.insert("SenderComputerName".into(), PlistValue::String(sender_name.into()));
    dict.insert("SenderModelName".into(), PlistValue::String(DEFAULT_MODEL.into()));
    if let Some(rec) = identity::record() {
        dict.insert("SenderRecordData".into(), PlistValue::Data(rec));
    }
    dict.insert("Items".into(), PlistValue::Array(Vec::new()));
    dict.insert("Files".into(), PlistValue::Array(plist_files));
    dict.insert("ConvertMediaFormats".into(), PlistValue::Boolean(false));
    if let Some(icon) = file_icon.filter(|i| (16..=FILE_ICON_MAX_BYTES).contains(&i.len())) {
        dict.insert("FileIcon".into(), PlistValue::Data(icon.to_vec()));
    }
    dict
}

fn link_ask_body(sender_name: &str, urls: &[String], transfer_id: &str) -> plist::Dictionary {
    let mut tid = plist::Dictionary::new();
    tid.insert("id".into(), PlistValue::String(transfer_id.into()));
    let mut ttype = plist::Dictionary::new();
    ttype.insert("links".into(), PlistValue::Dictionary(plist::Dictionary::new()));

    let mut dict = plist::Dictionary::new();
    dict.insert("TransferID".into(), PlistValue::Dictionary(tid));
    dict.insert("TransferType".into(), PlistValue::Dictionary(ttype));
    dict.insert("SenderID".into(), PlistValue::String(hex::encode(rand::random::<[u8; 6]>())));
    dict.insert("BundleID".into(), PlistValue::String("com.apple.mobilesafari".into()));
    dict.insert("SenderComputerName".into(), PlistValue::String(sender_name.into()));
    dict.insert("SenderModelName".into(), PlistValue::String(DEFAULT_MODEL.into()));
    if let Some(rec) = identity::record() {
        dict.insert("SenderRecordData".into(), PlistValue::Data(rec));
    }
    dict.insert(
        "Items".into(),
        PlistValue::Array(urls.iter().map(|u| PlistValue::String(u.clone())).collect()),
    );
    dict.insert("Files".into(), PlistValue::Array(Vec::new()));
    dict.insert("ConvertMediaFormats".into(), PlistValue::Boolean(false));
    dict
}

async fn write_chunk<S: tokio::io::AsyncRead + tokio::io::AsyncWrite + Unpin>(
    conn: &mut Conn<S>,
    data: &[u8],
    watch: &SendWatch,
) -> Result<(), DeliverError> {
    if data.is_empty() {
        return Ok(());
    }
    let prefix = format!("{:x}\r\n", data.len());
    let fut = tokio::time::timeout(UPLOAD_IDLE_TIMEOUT, async {
        conn.write_all(prefix.as_bytes()).await?;
        conn.write_all(data).await?;
        conn.write_all(b"\r\n").await
    });
    tokio::select! {
        r = fut => match r {
            Ok(Ok(())) => Ok(()),
            Ok(Err(e)) => Err(DeliverError::Failed { reached: true, detail: e.to_string() }),
            Err(_) => Err(DeliverError::Timeout { was_accepted: true }),
        },
        _ = watch.abort.notified() => Err(DeliverError::Cancelled),
    }
}

pub async fn deliver(
    address: Ipv6Addr,
    port: u16,
    scope: u32,
    tls: Arc<ClientConfig>,
    sender_name: &str,
    files: &[OutgoingFile],
    file_icon: Option<&[u8]>,
    watch: &Arc<SendWatch>,
) -> Result<Outcome, DeliverError> {
    if watch.cancelled.load(Ordering::Acquire) {
        return Err(DeliverError::Cancelled);
    }
    let stream = tokio::select! {
        r = connect_tls(address, port, scope, &tls, ASK_TIMEOUT) => match r {
            Ok(s) => s,
            Err(ProbeError::Unreachable { detail, .. }) => {
                let refused = detail.to_ascii_lowercase().contains("refused") || detail.contains("10061");
                let timed = detail.contains("timed out");
                if timed {
                    return Err(DeliverError::Timeout { was_accepted: false });
                }
                return Err(DeliverError::Retryable {
                    ask_drop: false,
                    refused,
                    reached: false,
                    detail,
                });
            }
            Err(ProbeError::Unwilling(detail)) => {
                return Err(DeliverError::Failed { reached: false, detail });
            }
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    };
    watch.connected();

    let mut conn = Conn::new(stream);
    let transfer_id = uuid::Uuid::new_v4().to_string().to_uppercase();
    let host_hdr = format_host(address, scope);
    let ask_dict = ask_body(sender_name, files, &transfer_id, file_icon);

    let (status, _ans) = tokio::select! {
        r = post_plist(&mut conn, &host_hdr, "/Ask", &ask_dict, ASK_TIMEOUT) => match r {
            Ok(x) => x,
            Err(e) => {
                if e.kind() == io::ErrorKind::TimedOut {
                    return Err(DeliverError::Timeout { was_accepted: false });
                }
                let drop = matches!(e.kind(), io::ErrorKind::UnexpectedEof | io::ErrorKind::ConnectionReset | io::ErrorKind::BrokenPipe);
                if drop {
                    return Err(DeliverError::Retryable {
                        ask_drop: true,
                        refused: false,
                        reached: true,
                        detail: e.to_string(),
                    });
                }
                return Err(DeliverError::Failed { reached: true, detail: e.to_string() });
            }
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    };

    if status != 200 {
        log::warn!("declined (status {status})");
        return Ok(Outcome::Declined);
    }

    let total: u64 = files.iter().map(|f| f.size).sum();
    log::info!(
        "accepted; sending {} file(s), {:.1} MB",
        files.len(),
        total as f64 / (1024.0 * 1024.0)
    );
    watch.accepted();

    let upload_head = format!(
        "POST /Upload HTTP/1.1\r\nHost: {host_hdr}\r\nUser-Agent: AirDrop/1.0\r\nConnection: keep-alive\r\nTotalBytes: {total}\r\nContent-Type: application/x-dvzip\r\nTransferID: {transfer_id}\r\nTransfer-Encoding: chunked\r\n\r\n"
    );
    tokio::select! {
        r = tokio::time::timeout(UPLOAD_IDLE_TIMEOUT, conn.write_all(upload_head.as_bytes())) => match r {
            Ok(Ok(())) => {}
            Ok(Err(e)) => return Err(DeliverError::Failed { reached: true, detail: e.to_string() }),
            Err(_) => return Err(DeliverError::Timeout { was_accepted: true }),
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    }

    let started = Instant::now();
    let mut cw = cpio::Writer::new();
    let mut enc = Encoder::new();
    let mut cpio_buf = Vec::with_capacity(256);
    let mut wire_buf = Vec::with_capacity(CHUNK_FLUSH_BYTES * 2);
    let mut read_buf = vec![0u8; IO_BLOCK_BYTES];
    let mut cpio_done: u64 = 0;

    cw.member(&mut cpio_buf, ".", DIRECTORY_MODE, 0, now_secs() as u64)
        .map_err(|e| DeliverError::Failed { reached: true, detail: e.0 })?;
    cpio_done += cpio_buf.len() as u64;
    enc.push(&cpio_buf, &mut wire_buf);
    cpio_buf.clear();

    for file in files {
        let member_name = format!("./{}", file.name);
        cw.member(&mut cpio_buf, &member_name, FILE_MODE, file.size, file.mtime)
            .map_err(|e| DeliverError::Failed { reached: true, detail: e.0 })?;
        cpio_done += cpio_buf.len() as u64;
        enc.push(&cpio_buf, &mut wire_buf);
        cpio_buf.clear();
        watch.progress(cpio_done);

        let mut f = tokio::fs::File::open(&file.path)
            .await
            .map_err(|e| DeliverError::Failed { reached: true, detail: e.to_string() })?;
        let mut remaining = file.size;
        while remaining > 0 {
            if watch.cancelled.load(Ordering::Acquire) {
                return Err(DeliverError::Cancelled);
            }
            let want = (remaining as usize).min(read_buf.len());
            let n = tokio::select! {
                r = f.read(&mut read_buf[..want]) => r.map_err(|e| DeliverError::Failed { reached: true, detail: e.to_string() })?,
                _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
            };
            if n == 0 {
                return Err(DeliverError::Failed {
                    reached: true,
                    detail: format!("file {} truncated while reading", file.name),
                });
            }
            remaining -= n as u64;
            cpio_done += n as u64;
            enc.push(&read_buf[..n], &mut wire_buf);
            watch.progress(cpio_done);
            if wire_buf.len() >= CHUNK_FLUSH_BYTES {
                write_chunk(&mut conn, &wire_buf, watch).await?;
                wire_buf.clear();
            }
        }
    }

    cw.finish(&mut cpio_buf)
        .map_err(|e| DeliverError::Failed { reached: true, detail: e.0 })?;
    cpio_done += cpio_buf.len() as u64;
    enc.push(&cpio_buf, &mut wire_buf);
    enc.finish(&mut wire_buf);
    watch.progress(cpio_done);
    if !wire_buf.is_empty() {
        write_chunk(&mut conn, &wire_buf, watch).await?;
    }

    tokio::select! {
        r = tokio::time::timeout(UPLOAD_IDLE_TIMEOUT, async {
            conn.write_all(b"0\r\n\r\n").await?;
            conn.flush().await
        }) => match r {
            Ok(Ok(())) => {}
            Ok(Err(e)) => return Err(DeliverError::Failed { reached: true, detail: e.to_string() }),
            Err(_) => return Err(DeliverError::Timeout { was_accepted: true }),
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    }

    watch.uploaded();

    let resp = tokio::select! {
        r = conn.read_head(UPLOAD_IDLE_TIMEOUT) => match r {
            Ok(Some(h)) => h,
            Ok(None) => return Err(DeliverError::Failed { reached: true, detail: "remote disconnected".into() }),
            Err(e) if e.kind() == io::ErrorKind::TimedOut => return Err(DeliverError::Timeout { was_accepted: true }),
            Err(e) => return Err(DeliverError::Failed { reached: true, detail: e.to_string() }),
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    };
    if http::framing(&resp, MAX_RESPONSE_BYTES).is_ok_and(|f| f != Framing::Length(0)) {
        let _ = conn.read_small_body(&resp, MAX_RESPONSE_BYTES, UPLOAD_IDLE_TIMEOUT).await;
    }

    let status = resp.status();
    if status != 200 {
        log::warn!("the receiver refused the upload (status {status})");
        return Ok(Outcome::Refused);
    }
    let secs = started.elapsed().as_secs_f64().max(0.001);
    let mbs = cpio_done as f64 / (1024.0 * 1024.0) / secs;
    log::info!("sent, at {mbs:.1} MB/s");
    Ok(Outcome::Sent)
}

pub async fn deliver_urls(
    address: Ipv6Addr,
    port: u16,
    scope: u32,
    tls: Arc<ClientConfig>,
    sender_name: &str,
    urls: &[String],
    watch: &Arc<SendWatch>,
) -> Result<Outcome, DeliverError> {
    if watch.cancelled.load(Ordering::Acquire) {
        return Err(DeliverError::Cancelled);
    }
    let stream = tokio::select! {
        r = connect_tls(address, port, scope, &tls, ASK_TIMEOUT) => match r {
            Ok(s) => s,
            Err(ProbeError::Unreachable { detail, .. }) => {
                let refused = detail.to_ascii_lowercase().contains("refused") || detail.contains("10061");
                let timed = detail.contains("timed out");
                if timed {
                    return Err(DeliverError::Timeout { was_accepted: false });
                }
                return Err(DeliverError::Retryable {
                    ask_drop: false,
                    refused,
                    reached: false,
                    detail,
                });
            }
            Err(ProbeError::Unwilling(detail)) => {
                return Err(DeliverError::Failed { reached: false, detail });
            }
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    };
    watch.connected();

    let mut conn = Conn::new(stream);
    let transfer_id = uuid::Uuid::new_v4().to_string().to_uppercase();
    let host_hdr = format_host(address, scope);
    let ask_dict = link_ask_body(sender_name, urls, &transfer_id);

    let (status, _) = tokio::select! {
        r = post_plist(&mut conn, &host_hdr, "/Ask", &ask_dict, ASK_TIMEOUT) => match r {
            Ok(x) => x,
            Err(e) => {
                if e.kind() == io::ErrorKind::TimedOut {
                    return Err(DeliverError::Timeout { was_accepted: false });
                }
                let drop = matches!(e.kind(), io::ErrorKind::UnexpectedEof | io::ErrorKind::ConnectionReset | io::ErrorKind::BrokenPipe);
                if drop {
                    return Err(DeliverError::Retryable {
                        ask_drop: true,
                        refused: false,
                        reached: true,
                        detail: e.to_string(),
                    });
                }
                return Err(DeliverError::Failed { reached: true, detail: e.to_string() });
            }
        },
        _ = watch.abort.notified() => return Err(DeliverError::Cancelled),
    };

    if status != 200 {
        log::warn!("link declined (status {status})");
        return Ok(Outcome::Declined);
    }
    log::info!("link accepted ({} url(s))", urls.len());
    watch.accepted();
    Ok(Outcome::Sent)
}

#[cfg(test)]
mod tests {
    use super::*;
    use base64::Engine;

    #[test]
    fn file_icon_limits() {
        let b64 = |n: usize| base64::engine::general_purpose::STANDARD.encode(vec![7u8; n]);
        assert_eq!(file_icon(Some(&b64(16))).map(|i| i.len()), Some(16));
        assert_eq!(file_icon(Some(&b64(FILE_ICON_MAX_BYTES))).map(|i| i.len()), Some(FILE_ICON_MAX_BYTES));
        assert!(file_icon(Some(&b64(FILE_ICON_MAX_BYTES + 1))).is_none());
        assert!(file_icon(Some(&b64(8))).is_none());
        assert!(file_icon(Some("not base64 at all, really not!!")).is_none());
        assert!(file_icon(None).is_none());
    }

    #[test]
    fn ask_carries_icon() {
        let with = ask_body("Neko", &[], "t", Some(&[1u8; 32]));
        assert!(matches!(with.get("FileIcon"), Some(PlistValue::Data(d)) if d.len() == 32));
        assert!(ask_body("Neko", &[], "t", None).get("FileIcon").is_none());
    }
}
