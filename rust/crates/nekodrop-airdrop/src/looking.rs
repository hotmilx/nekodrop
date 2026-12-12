// SPDX-License-Identifier: GPL-2.0-only
//! Peer discovery (`Looking`: mDNS browse, `/Discover` probing, WinRT BLE
//! beacon coordination) and outgoing transfer orchestration (`Sending` with
//! pre-`/Ask` retries and receiver-follow).

use crate::beacon::Beacon;
use crate::engine::{Events, Incoming, Settings};
use crate::mdns::{Browser, QUERY_PERIOD};
use crate::netif;
use crate::receiver::SERVICE_TYPE;
use crate::sender::{self, DeliverError, Outcome, OutgoingFile, ProbeError, SendWatch};
use std::collections::HashMap;
use std::net::Ipv6Addr;
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};
use tokio::sync::watch;
use tokio::task::JoinHandle;
use tokio_rustls::rustls::ClientConfig;

pub const PEER_SILENCE: Duration = Duration::from_secs(20);
pub const PROBE_PAUSE: Duration = Duration::from_secs(2);
pub const UNWILLING_PAUSE: Duration = Duration::from_secs(10);
pub const DISCOVER_WARMUP_RETRY: Duration = Duration::from_millis(150);
pub const REPULSE_PROBE_WAIT: Duration = Duration::from_millis(3500);
/// Pause after the 1st, 2nd, 3rd and later /Discover that found nobody (#446).
pub const UNREACHABLE_BACKOFF: [Duration; 4] = [
    Duration::from_secs(2),
    Duration::from_secs(8),
    Duration::from_secs(20),
    Duration::from_secs(60),
];
pub const FOLLOW_DURATION: Duration = Duration::from_secs(15);
pub const BEACON_REPULSE_COOLDOWN: Duration = Duration::from_secs(15);
pub const POST_SEND_HOLD: Duration = Duration::from_secs(8);
pub const BEACON_YIELD_AFTER: Duration = Duration::from_secs(3);
pub const BEACON_RESUME_AFTER: Duration = Duration::from_secs(5);
const PRE_ASK_RETRY_WINDOW: Duration = Duration::from_secs(12);
/// A send that keeps meeting a rotating local address gives up after this.
const ROTATION_SEND_DEADLINE: Duration = Duration::from_secs(35);
/// Wait for the new address to settle before trying again (#440).
pub const ROTATION_RETRY: Duration = Duration::from_millis(1800);

/// Errors a connect gets when the local link-local address went away under it:
/// WSAEADDRNOTAVAIL, WSAENETUNREACH, WSAECONNABORTED, WSAEHOSTUNREACH, and the
/// POSIX ones for the same.
pub fn is_rotation_error(detail: &str) -> bool {
    const CODES: [&str; 7] = [
        "os error 10049",
        "os error 10051",
        "os error 10053",
        "os error 10065",
        "os error 99)",
        "os error 101)",
        "os error 113)",
    ];
    CODES.iter().any(|c| detail.contains(c)) || detail.contains("not valid in its context")
}

#[derive(Clone)]
struct Peer {
    address: Ipv6Addr,
    port: u16,
    name: Option<String>,
    model: Option<String>,
    probing: bool,
    next_probe: Instant,
    shy: bool,
    fail_count: u32,
}

struct Inner {
    peers: HashMap<String, Peer>,
    gone_names: HashMap<String, String>,
    shy_said: usize,
    hold_until: HashMap<String, Instant>,
    beacon: Option<Arc<Beacon>>,
    beacon_held: bool,
    last_receiving: Instant,
    last_repulse: Option<Instant>,
    post_send_repulse_at: Option<Instant>,
    /// This computer's address on the link, and a count of its rotations.
    own: Option<Ipv6Addr>,
    addr_gen: u64,
}

impl Inner {
    fn new() -> Self {
        Inner {
            peers: HashMap::new(),
            gone_names: HashMap::new(),
            shy_said: 0,
            hold_until: HashMap::new(),
            beacon: None,
            beacon_held: false,
            last_receiving: Instant::now(),
            last_repulse: None,
            post_send_repulse_at: None,
            own: None,
            addr_gen: 0,
        }
    }
}

pub struct Looking {
    events: Arc<Events>,
    tls: Arc<ClientConfig>,
    incoming: Arc<Incoming>,
    fixed: Option<HashMap<String, (Ipv6Addr, u16)>>,
    wanted: Arc<AtomicBool>,
    scope: Option<u32>,
    inner: Arc<Mutex<Inner>>,
    stop_tx: Option<watch::Sender<bool>>,
    task: Option<JoinHandle<()>>,
}

impl Looking {
    pub fn new(
        events: Arc<Events>,
        tls: Arc<ClientConfig>,
        incoming: Arc<Incoming>,
        fixed: Option<HashMap<String, (Ipv6Addr, u16)>>,
    ) -> Self {
        Looking {
            events,
            tls,
            incoming,
            fixed,
            wanted: Arc::new(AtomicBool::new(false)),
            scope: None,
            inner: Arc::new(Mutex::new(Inner::new())),
            stop_tx: None,
            task: None,
        }
    }

    pub fn peer(&self, key: &str) -> Option<(Ipv6Addr, u16)> {
        let g = self.inner.lock().unwrap();
        g.peers.get(key).filter(|p| p.name.is_some()).map(|p| (p.address, p.port))
    }

    pub fn went_away(&self, key: &str) -> bool {
        self.inner.lock().unwrap().gone_names.contains_key(key)
    }

    pub async fn find(&self, key: &str, wait: Duration) -> Option<(Ipv6Addr, u16)> {
        let deadline = Instant::now() + wait;
        loop {
            {
                let g = self.inner.lock().unwrap();
                if let Some(p) = g.peers.get(key).filter(|p| p.name.is_some()) {
                    return Some((p.address, p.port));
                }
                if let Some(name) = g.gone_names.get(key) {
                    if let Some(other) = g.peers.values().find(|p| p.name.as_deref() == Some(name.as_str())) {
                        return Some((other.address, other.port));
                    }
                }
            }
            if Instant::now() >= deadline || !self.wanted.load(Ordering::Acquire) {
                return None;
            }
            tokio::time::sleep(Duration::from_millis(500)).await;
        }
    }

    pub fn keep_alive(&self, key: &str, dur: Duration) {
        if key.is_empty() {
            return;
        }
        let deadline = Instant::now() + dur;
        let mut g = self.inner.lock().unwrap();
        let entry = g.hold_until.entry(key.to_string()).or_insert(deadline);
        if deadline > *entry {
            *entry = deadline;
        }
    }

    /// The local address rotated on the same interface (#440): the browser
    /// filters the new one out, probes cut short by it start over, and the
    /// unnamed peers are asked again at once.
    pub fn local_address_changed(&self, address: Ipv6Addr) {
        let mut g = self.inner.lock().unwrap();
        if g.own == Some(address) {
            return;
        }
        g.own = Some(address);
        g.addr_gen += 1;
        let now = Instant::now();
        for p in g.peers.values_mut() {
            if p.name.is_none() {
                p.fail_count = 0;
                p.next_probe = now;
            }
        }
    }

    pub fn addr_gen(&self) -> u64 {
        self.inner.lock().unwrap().addr_gen
    }

    pub fn release_hold(&self, key: &str) {
        self.inner.lock().unwrap().hold_until.remove(key);
    }

    pub fn repulse_beacon(&self, reason: Option<&str>) -> bool {
        let now = Instant::now();
        let (beacon, label) = {
            let mut g = self.inner.lock().unwrap();
            let Some(b) = g.beacon.clone().filter(|b| b.on) else {
                return false;
            };
            if reason == Some("post_send") {
                g.post_send_repulse_at = Some(now + POST_SEND_HOLD);
                return false;
            }
            let lbl = match reason {
                Some(r) => r,
                None => {
                    let Some(at) = g.post_send_repulse_at else {
                        return false;
                    };
                    if now < at {
                        return false;
                    }
                    g.post_send_repulse_at = None;
                    "post_send"
                }
            };
            if g.beacon_held
                || g.last_repulse
                    .is_some_and(|t| now.duration_since(t) < BEACON_REPULSE_COOLDOWN)
            {
                return false;
            }
            g.last_repulse = Some(now);
            (b, lbl.to_string())
        };
        if beacon.repulse() {
            forget_failures(&self.inner);
            log::info!("Bluetooth beacon re-pulsed ({label})");
            true
        } else {
            false
        }
    }

    pub async fn link(&mut self, scope: Option<u32>) {
        self.halt().await;
        self.scope = scope;
        if scope.is_some() && self.wanted.load(Ordering::Acquire) {
            self.begin();
        }
    }

    pub async fn look(&mut self, on: bool) {
        if on == self.wanted.load(Ordering::Acquire) {
            return;
        }
        self.wanted.store(on, Ordering::Release);
        if on {
            if self.scope.is_some() {
                self.begin();
            }
        } else {
            self.halt().await;
        }
    }

    fn begin(&mut self) {
        let Some(scope) = self.scope else { return };
        let (stop_tx, stop_rx) = watch::channel(false);
        self.stop_tx = Some(stop_tx);
        let events = self.events.clone();
        let tls = self.tls.clone();
        let incoming = self.incoming.clone();
        let fixed = self.fixed.clone();
        let inner = self.inner.clone();
        self.task = Some(tokio::spawn(async move {
            run_looking(scope, stop_rx, events, tls, incoming, fixed, inner).await;
        }));
    }

    async fn halt(&mut self) {
        if let Some(tx) = self.stop_tx.take() {
            let _ = tx.send(true);
            if let Some(t) = self.task.take() {
                let _ = tokio::time::timeout(Duration::from_secs(3), t).await;
            }
            let named: Vec<String> = {
                let mut g = self.inner.lock().unwrap();
                let list: Vec<String> = g
                    .peers
                    .iter()
                    .filter(|(_, p)| p.name.is_some())
                    .map(|(k, _)| k.clone())
                    .collect();
                g.peers.clear();
                g.shy_said = 0;
                list
            };
            for key in named {
                self.events.say("peer_gone", serde_json::json!({"id": key}));
            }
            self.events.say("unwilling", serde_json::json!({"count": 0}));
            self.events.say("looking", serde_json::json!({"on": false}));
        }
    }
}

fn say_shy(events: &Events, inner: &Arc<Mutex<Inner>>, shy: usize) {
    let changed = {
        let mut g = inner.lock().unwrap();
        if shy != g.shy_said {
            g.shy_said = shy;
            true
        } else {
            false
        }
    };
    if changed {
        events.say("unwilling", serde_json::json!({"count": shy}));
    }
}

fn yield_beacon(inner: &Arc<Mutex<Inner>>, incoming: &Incoming) {
    let now = Instant::now();
    let since = incoming.receiving_for();
    let (beacon, want) = {
        let mut g = inner.lock().unwrap();
        let sending = g.hold_until.values().any(|&t| now < t);
        if since.is_some() {
            g.last_receiving = now;
        }
        let held = g.beacon_held;
        let want = if sending {
            false
        } else if held {
            now.duration_since(g.last_receiving) < BEACON_RESUME_AFTER
        } else {
            since.is_some_and(|d| d >= BEACON_YIELD_AFTER)
        };
        let Some(b) = g.beacon.clone() else { return };
        if want == held {
            return;
        }
        (b, want)
    };
    if beacon.hold(want) {
        inner.lock().unwrap().beacon_held = want;
        log::info!(
            "Bluetooth beacon {}",
            if want { "paused while receiving" } else { "resumed" }
        );
    }
}

fn repulse_pending(inner: &Arc<Mutex<Inner>>) {
    let now = Instant::now();
    let beacon = {
        let mut g = inner.lock().unwrap();
        let Some(b) = g.beacon.clone().filter(|b| b.on) else { return };
        let Some(at) = g.post_send_repulse_at else { return };
        if now < at
            || g.beacon_held
            || g.last_repulse
                .is_some_and(|t| now.duration_since(t) < BEACON_REPULSE_COOLDOWN)
        {
            return;
        }
        g.post_send_repulse_at = None;
        g.last_repulse = Some(now);
        b
    };
    if beacon.repulse() {
        forget_failures(inner);
        log::info!("Bluetooth beacon re-pulsed (post_send)");
    }
}

async fn run_looking(
    scope: u32,
    mut stop_rx: watch::Receiver<bool>,
    events: Arc<Events>,
    tls: Arc<ClientConfig>,
    incoming: Arc<Incoming>,
    fixed: Option<HashMap<String, (Ipv6Addr, u16)>>,
    inner: Arc<Mutex<Inner>>,
) {
    if let Some(fixed_peers) = fixed {
        events.say("looking", serde_json::json!({"on": true, "beacon": false, "why": "test receivers"}));
        loop {
            reconcile(&fixed_peers, incoming.receiving_for().is_some(), scope, &stop_rx, &events, &tls, &inner);
            tokio::select! {
                _ = tokio::time::sleep(QUERY_PERIOD) => {}
                _ = stop_rx.changed() => break,
            }
        }
        return;
    }

    let own = netif::link_local_address(scope);
    inner.lock().unwrap().own = own;
    let mut browser = match Browser::new(SERVICE_TYPE, scope, own) {
        Ok(b) => b,
        Err(e) => {
            log::warn!("cannot look for receivers: {e}");
            events.say("looking", serde_json::json!({"on": false, "why": e.to_string()}));
            return;
        }
    };

    let beacon = tokio::task::block_in_place(|| Arc::new(Beacon::acquire(true)));
    let beacon_on = beacon.on;
    let beacon_said = beacon.said.clone();
    inner.lock().unwrap().beacon = Some(beacon.clone());
    events.say(
        "looking",
        serde_json::json!({"on": true, "beacon": beacon_on, "why": beacon_said}),
    );

    loop {
        let own_now = inner.lock().unwrap().own;
        if let Some(a) = own_now.filter(|a| Some(*a) != browser.own()) {
            let old = browser.own();
            browser.set_own(a, old);
        }
        tokio::select! {
            _ = browser.poll() => {}
            _ = stop_rx.changed() => break,
        }
        if *stop_rx.borrow() {
            break;
        }
        // #431: an interface that stopped working lists nobody; its old peers
        // go away instead of being probed over a dead link.
        let located: HashMap<String, (Ipv6Addr, u16)> = if browser.link_faulted() {
            HashMap::new()
        } else {
            browser
                .instances
                .devices(PEER_SILENCE)
                .into_iter()
                .map(|(a, p)| (a.to_string(), (a, p)))
                .collect()
        };
        reconcile(&located, incoming.receiving_for().is_some(), scope, &stop_rx, &events, &tls, &inner);
        yield_beacon(&inner, &incoming);
        repulse_pending(&inner);
    }

    let was_held = inner.lock().unwrap().beacon_held;
    if was_held {
        beacon.hold(false);
    }
    let b = {
        let mut g = inner.lock().unwrap();
        g.beacon_held = false;
        g.post_send_repulse_at = None;
        g.beacon.take()
    };
    tokio::task::block_in_place(|| drop(b));
}

fn reconcile(
    located: &HashMap<String, (Ipv6Addr, u16)>,
    receiving: bool,
    scope: u32,
    stop_rx: &watch::Receiver<bool>,
    events: &Arc<Events>,
    tls: &Arc<ClientConfig>,
    inner: &Arc<Mutex<Inner>>,
) {
    let now = Instant::now();
    let (gone, probes, shy) = {
        let mut g = inner.lock().unwrap();
        g.hold_until.retain(|_, &mut t| now < t);
        let held_keys: Vec<String> = g.hold_until.keys().cloned().collect();
        let mut effective = located.clone();
        for k in held_keys {
            if !effective.contains_key(&k) {
                if let Some(p) = g.peers.get(&k) {
                    effective.insert(k, (p.address, p.port));
                }
            }
        }
        let gone_keys: Vec<String> = g
            .peers
            .keys()
            .filter(|k| !effective.contains_key(*k))
            .cloned()
            .collect();
        let mut gone = Vec::new();
        for k in gone_keys {
            if let Some(old) = g.peers.remove(&k) {
                if let Some(name) = old.name {
                    g.gone_names.insert(k.clone(), name);
                    gone.push(k);
                }
            }
        }
        let mut probes = Vec::new();
        for (key, &(address, port)) in &effective {
            let p = g.peers.entry(key.clone()).or_insert_with(|| Peer {
                address,
                port,
                name: None,
                model: None,
                probing: false,
                next_probe: now,
                shy: false,
                fail_count: 0,
            });
            let endpoint_changed = p.address != address || p.port != port;
            p.address = address;
            p.port = port;
            if endpoint_changed && p.name.is_none() {
                p.fail_count = 0;
                p.next_probe = now;
            }
            // No background /Discover while a transfer comes in: it shares the
            // one AWDL channel with the upload (#446).
            if !receiving && p.name.is_none() && !p.probing && now >= p.next_probe {
                p.probing = true;
                probes.push((key.clone(), address, port));
            }
        }
        let shy = g.peers.values().filter(|p| p.shy).count();
        (gone, probes, shy)
    };

    for key in gone {
        events.say("peer_gone", serde_json::json!({"id": key}));
    }
    say_shy(events, inner, shy);

    for (key, addr, port) in probes {
        let events = events.clone();
        let tls = tls.clone();
        let inner = inner.clone();
        let stop = stop_rx.clone();
        tokio::spawn(async move {
            probe_peer(key, addr, port, scope, stop, events, tls, inner).await;
        });
    }
}

/// How long to leave a peer before the next /Discover, and the failure count
/// behind it: unanswered probes back off, anything else starts over.
fn probe_pause(p: &mut Peer, found: bool, shy: bool, pulsed: bool) -> Duration {
    if found || shy || pulsed {
        p.fail_count = 0;
        return if found {
            PROBE_PAUSE
        } else if shy {
            UNWILLING_PAUSE
        } else {
            // Past the 2.5 s Bluetooth-off gap of a re-pulse.
            REPULSE_PROBE_WAIT
        };
    }
    p.fail_count = p.fail_count.saturating_add(1);
    let i = (p.fail_count as usize - 1).min(UNREACHABLE_BACKOFF.len() - 1);
    UNREACHABLE_BACKOFF[i]
}

/// A fresh Bluetooth pulse wakes every receiver: probe unnamed peers soon again.
fn forget_failures(inner: &Arc<Mutex<Inner>>) {
    for p in inner.lock().unwrap().peers.values_mut() {
        if p.name.is_none() {
            p.fail_count = 0;
        }
    }
}

async fn probe_peer(
    key: String,
    address: Ipv6Addr,
    port: u16,
    scope: u32,
    stop_rx: watch::Receiver<bool>,
    events: Arc<Events>,
    tls: Arc<ClientConfig>,
    inner: Arc<Mutex<Inner>>,
) {
    // iOS sharingd often drops the first /Discover right after a BLE wake and
    // answers a second TLS connection within ~100 ms (patch-engine.py: fast
    // /Discover warmup retry).
    let gen_of = |inner: &Arc<Mutex<Inner>>| inner.lock().unwrap().addr_gen;
    let mut addr_gen = gen_of(&inner);
    let mut res = sender::receiver_identity(address, port, scope, tls.clone()).await;
    if let Err(ProbeError::Unreachable { phase, detail, .. }) = &res {
        let warmup = *phase == "http" && detail.contains("remote disconnected");
        // The local address rotated under the probe (#440): try once more on the new one.
        let rotated = gen_of(&inner) != addr_gen || (*phase == "tcp" && is_rotation_error(detail));
        if !*stop_rx.borrow() && (warmup || rotated) {
            let wait = if rotated { ROTATION_RETRY } else { DISCOVER_WARMUP_RETRY };
            log::info!(
                "a receiver at {address} hit {} on /Discover; retrying in {} ms",
                if rotated { "local address rotation" } else { "warmup drop" },
                wait.as_millis()
            );
            let mut stop = stop_rx.clone();
            let stopped = tokio::select! {
                _ = tokio::time::sleep(wait) => false,
                _ = stop.wait_for(|s| *s) => true,
            };
            addr_gen = gen_of(&inner);
            if !stopped {
                res = sender::receiver_identity(address, port, scope, tls).await;
            }
        }
    }
    let mut pulsed = false;
    let (found, is_shy, should_repulse) = match res {
        Ok(Some((name, model))) => (Some((name, model)), false, false),
        Ok(None) => (None, true, false),
        Err(ProbeError::Unwilling(e)) => {
            log::info!("a receiver at {address} refuses this computer: {e}");
            (None, true, false)
        }
        Err(ProbeError::Unreachable { detail, .. }) => {
            log::info!("a receiver at {address} does not answer yet: {detail}");
            let refused = !*stop_rx.borrow()
                && (detail.contains("10061") || detail.to_ascii_lowercase().contains("refused"));
            (None, false, refused)
        }
    };
    if should_repulse {
        let b = inner.lock().unwrap().beacon.clone();
        if let Some(b) = b.filter(|b| b.on) {
            let allow = {
                let mut g = inner.lock().unwrap();
                let now = Instant::now();
                if !g.beacon_held && g.last_repulse.is_none_or(|t| now.duration_since(t) >= BEACON_REPULSE_COOLDOWN) {
                    g.last_repulse = Some(now);
                    true
                } else {
                    false
                }
            };
            if allow && b.repulse() {
                forget_failures(&inner);
                pulsed = true;
                log::info!("Bluetooth beacon re-pulsed (refused)");
            }
        }
    }
    let emit = {
        let mut g = inner.lock().unwrap();
        let stopped = *stop_rx.borrow();
        let g_addr_gen = g.addr_gen;
        if let Some(p) = g.peers.get_mut(&key) {
            p.probing = false;
            p.shy = is_shy;
            if found.is_none() && g_addr_gen != addr_gen {
                // The address rotated while this probe ran: it proves nothing.
                p.fail_count = 0;
                p.next_probe = Instant::now();
            } else {
                p.next_probe = Instant::now() + probe_pause(p, found.is_some(), is_shy, pulsed);
            }
            if let Some((name, model)) = found {
                if !stopped && p.address == address && p.port == port {
                    p.name = Some(name.clone());
                    p.model = model.clone();
                    Some((name, model))
                } else {
                    None
                }
            } else {
                None
            }
        } else {
            None
        }
    };
    if let Some((name, model)) = emit {
        events.say(
            "peer",
            serde_json::json!({
                "id": key,
                "name": name,
                "model": model,
                "address": address.to_string(),
            }),
        );
    }
}

pub struct Sending {
    events: Arc<Events>,
    settings: Settings,
    looking: Arc<tokio::sync::Mutex<Looking>>,
    tls: Arc<ClientConfig>,
    watches: Arc<Mutex<HashMap<String, Arc<SendWatch>>>>,
}

impl Sending {
    pub fn new(
        events: Arc<Events>,
        settings: Settings,
        looking: Arc<tokio::sync::Mutex<Looking>>,
        tls: Arc<ClientConfig>,
    ) -> Self {
        Sending {
            events,
            settings,
            looking,
            tls,
            watches: Arc::new(Mutex::new(HashMap::new())),
        }
    }

    pub async fn start(
        &self,
        key: String,
        peer_key: String,
        paths: Vec<String>,
        scope: Option<u32>,
        urls: Option<Vec<String>>,
        file_icon: Option<Vec<u8>>,
    ) {
        let fail = |reason: &str, detail: Option<&str>| {
            self.events.say(
                "send",
                serde_json::json!({"id": key, "state": "failed", "reason": reason, "detail": detail}),
            );
        };
        let (peer, went_away) = {
            let l = self.looking.lock().await;
            (l.peer(&peer_key), l.went_away(&peer_key))
        };
        let Some(scope) = scope else {
            fail("gone", None);
            return;
        };
        if peer.is_none() && !went_away {
            fail("gone", None);
            return;
        }
        let (valid_urls, files): (Option<Vec<String>>, Vec<OutgoingFile>) = match urls {
            Some(u) if !u.is_empty() => match sender::outgoing_urls(&u) {
                Ok(v) => (Some(v), Vec::new()),
                Err((k, msg)) => {
                    fail(k, Some(&msg));
                    return;
                }
            },
            _ => match sender::outgoing(&paths) {
                Ok(f) => (None, f),
                Err((k, msg)) => {
                    fail(k, Some(&msg));
                    return;
                }
            },
        };
        let total = if valid_urls.is_some() { 0 } else { sender::archive_bytes(&files) };
        let looking_for_cb = self.looking.clone();
        let pk_cb = peer_key.clone();
        let watch = SendWatch::new(
            self.events.clone(),
            key.clone(),
            total,
            Box::new(move || {
                if let Ok(l) = looking_for_cb.try_lock() {
                    l.keep_alive(&pk_cb, Duration::from_secs(6));
                }
            }),
        );
        self.watches.lock().unwrap().insert(key.clone(), watch.clone());

        let looking = self.looking.clone();
        let settings = self.settings.clone();
        let tls = self.tls.clone();
        let watches = self.watches.clone();
        tokio::spawn(async move {
            run_send(watch, peer_key, peer, files, valid_urls, file_icon, scope, looking, settings, tls, watches)
                .await;
        });
    }

    pub fn cancel(&self, key: &str) {
        if let Some(w) = self.watches.lock().unwrap().get(key).cloned() {
            w.cancel();
        }
    }
}

#[allow(clippy::too_many_arguments)]
async fn run_send(
    watch: Arc<SendWatch>,
    peer_key: String,
    initial_peer: Option<(Ipv6Addr, u16)>,
    files: Vec<OutgoingFile>,
    urls: Option<Vec<String>>,
    file_icon: Option<Vec<u8>>,
    scope: u32,
    looking: Arc<tokio::sync::Mutex<Looking>>,
    settings: Settings,
    tls: Arc<ClientConfig>,
    watches: Arc<Mutex<HashMap<String, Arc<SendWatch>>>>,
) {
    looking.lock().await.keep_alive(&peer_key, Duration::from_secs(15));
    watch.state("asking", None, None, None);
    let mut sent_ok = false;

    let mut target = match initial_peer {
        Some(p) => p,
        None => {
            let found = {
                // Clone inner state and run follow wait without holding the mutex across awaits.
                let (inner, wanted) = {
                    let l = looking.lock().await;
                    (l.inner.clone(), l.wanted.clone())
                };
                wait_for_peer(&inner, &wanted, &peer_key, FOLLOW_DURATION).await
            };
            match found {
                Some(p) => p,
                None => {
                    watch.state("failed", None, Some("gone"), None);
                    finish_send(&watch.key, &peer_key, false, &looking, &watches).await;
                    return;
                }
            }
        }
    };

    let sender_name = settings.lock().unwrap().name.clone();
    let retry_deadline = Instant::now() + PRE_ASK_RETRY_WINDOW;
    let mut ask_drops = 0u32;
    let mut followed_once = false;
    let hard_deadline = Instant::now() + ROTATION_SEND_DEADLINE;
    let mut rotation_retries = 0u32;

    loop {
        let gen_before = looking.lock().await.addr_gen();
        let res = if let Some(u) = &urls {
            sender::deliver_urls(target.0, target.1, scope, tls.clone(), &sender_name, u, &watch).await
        } else {
            sender::deliver(target.0, target.1, scope, tls.clone(), &sender_name, &files, file_icon.as_deref(), &watch)
                .await
        };

        // The local address rotated during connect or /Ask (#440): the receiver
        // is most likely still there, so wait for the new address and retry.
        let rotated = match &res {
            Err(DeliverError::Retryable { detail, .. }) => {
                is_rotation_error(detail) || looking.lock().await.addr_gen() != gen_before
            }
            Err(DeliverError::Timeout { was_accepted: false }) => looking.lock().await.addr_gen() != gen_before,
            _ => false,
        };
        if rotated
            && !watch.was_accepted.load(Ordering::Acquire)
            && !watch.cancelled.load(Ordering::Acquire)
            && rotation_retries < 3
            && Instant::now() < hard_deadline
        {
            rotation_retries += 1;
            let pulsed = {
                let l = looking.lock().await;
                let pulsed = l.repulse_beacon(Some("send_rotated"));
                l.keep_alive(&peer_key, Duration::from_secs(15));
                pulsed
            };
            log::info!("local AWDL address rotated during connect; retrying ({rotation_retries}/3, pulsed={pulsed})");
            watch.reached.store(false, Ordering::Release);
            tokio::time::sleep(if pulsed { REPULSE_PROBE_WAIT } else { ROTATION_RETRY }).await;
            if watch.cancelled.load(Ordering::Acquire) {
                watch.state("cancelled", None, None, None);
                break;
            }
            if let Some(fresh) = looking.lock().await.peer(&peer_key) {
                target = fresh;
            }
            continue;
        }

        match res {
            Ok(outcome) => {
                let done = (outcome == Outcome::Sent).then_some(watch.total);
                watch.state(outcome.as_str(), done, None, None);
                sent_ok = outcome == Outcome::Sent;
                if sent_ok {
                    looking.lock().await.repulse_beacon(Some("post_send"));
                }
                break;
            }
            Err(DeliverError::Cancelled) => {
                watch.state("cancelled", None, None, None);
                break;
            }
            Err(DeliverError::Retryable {
                ask_drop,
                refused,
                reached,
                detail,
            }) => {
                if watch.cancelled.load(Ordering::Acquire) {
                    watch.state("cancelled", None, None, None);
                    break;
                }
                if ask_drop && !watch.was_accepted.load(Ordering::Acquire) && ask_drops < 3 && Instant::now() < retry_deadline {
                    ask_drops += 1;
                    log::info!("receiver closed connection before /Ask response ({detail}); retrying ({ask_drops}/3)");
                    {
                        let l = looking.lock().await;
                        l.repulse_beacon(Some("send_refused"));
                        l.keep_alive(&peer_key, Duration::from_secs(6));
                    }
                    watch.reached.store(false, Ordering::Release);
                    tokio::time::sleep(Duration::from_millis(1500)).await;
                    if watch.cancelled.load(Ordering::Acquire) {
                        watch.state("cancelled", None, None, None);
                        break;
                    }
                    if let Some(fresh) = looking.lock().await.peer(&peer_key) {
                        target = fresh;
                    }
                    continue;
                }
                if refused && !reached && Instant::now() < retry_deadline {
                    {
                        let l = looking.lock().await;
                        l.repulse_beacon(Some("send_refused"));
                        l.keep_alive(&peer_key, Duration::from_secs(6));
                    }
                    tokio::time::sleep(Duration::from_millis(1500)).await;
                    if watch.cancelled.load(Ordering::Acquire) {
                        watch.state("cancelled", None, None, None);
                        break;
                    }
                    if let Some(fresh) = looking.lock().await.peer(&peer_key) {
                        target = fresh;
                    }
                    continue;
                }
                if !ask_drop && !reached && !followed_once {
                    followed_once = true;
                    let (inner, wanted) = {
                        let l = looking.lock().await;
                        (l.inner.clone(), l.wanted.clone())
                    };
                    if let Some(fresh) = wait_for_peer(&inner, &wanted, &peer_key, FOLLOW_DURATION).await {
                        if fresh != target {
                            log::info!("receiver came back on port {}; sending again", fresh.1);
                            target = fresh;
                            continue;
                        }
                    }
                }
                let reason = if reached { "broken" } else { "unreachable" };
                watch.state("failed", None, Some(reason), Some(&detail));
                break;
            }
            Err(DeliverError::Timeout { was_accepted }) => {
                if watch.cancelled.load(Ordering::Acquire) {
                    watch.state("cancelled", None, None, None);
                    break;
                }
                if !was_accepted && !watch.reached.load(Ordering::Acquire) && !followed_once {
                    followed_once = true;
                    let (inner, wanted) = {
                        let l = looking.lock().await;
                        (l.inner.clone(), l.wanted.clone())
                    };
                    if let Some(fresh) = wait_for_peer(&inner, &wanted, &peer_key, FOLLOW_DURATION).await {
                        if fresh != target {
                            log::info!("receiver came back on port {}; sending again", fresh.1);
                            target = fresh;
                            continue;
                        }
                    }
                }
                let reason = if was_accepted { "stalled" } else { "no_answer" };
                watch.state("failed", None, Some(reason), None);
                break;
            }
            Err(DeliverError::Failed { reached, detail }) => {
                if watch.cancelled.load(Ordering::Acquire) {
                    watch.state("cancelled", None, None, None);
                } else {
                    let reason = if reached { "broken" } else { "unreachable" };
                    watch.state("failed", None, Some(reason), Some(&detail));
                }
                break;
            }
        }
    }

    finish_send(&watch.key, &peer_key, sent_ok, &looking, &watches).await;
}

async fn wait_for_peer(
    inner: &Arc<Mutex<Inner>>,
    wanted: &Arc<AtomicBool>,
    key: &str,
    wait: Duration,
) -> Option<(Ipv6Addr, u16)> {
    let deadline = Instant::now() + wait;
    loop {
        {
            let g = inner.lock().unwrap();
            if let Some(p) = g.peers.get(key).filter(|p| p.name.is_some()) {
                return Some((p.address, p.port));
            }
            if let Some(name) = g.gone_names.get(key) {
                if let Some(other) = g.peers.values().find(|p| p.name.as_deref() == Some(name.as_str())) {
                    return Some((other.address, other.port));
                }
            }
        }
        if Instant::now() >= deadline || !wanted.load(Ordering::Acquire) {
            return None;
        }
        tokio::time::sleep(Duration::from_millis(500)).await;
    }
}

async fn finish_send(
    key: &str,
    peer_key: &str,
    sent_ok: bool,
    looking: &Arc<tokio::sync::Mutex<Looking>>,
    watches: &Arc<Mutex<HashMap<String, Arc<SendWatch>>>>,
) {
    {
        let l = looking.lock().await;
        if sent_ok {
            l.keep_alive(peer_key, POST_SEND_HOLD);
        } else {
            l.release_hold(peer_key);
        }
    }
    watches.lock().unwrap().remove(key);
}

#[cfg(test)]
mod tests {
    use super::*;

    fn peer() -> Peer {
        Peer {
            address: Ipv6Addr::LOCALHOST,
            port: 8770,
            name: None,
            model: None,
            probing: false,
            next_probe: Instant::now(),
            shy: false,
            fail_count: 0,
        }
    }

    #[test]
    fn unreachable_backoff_and_resets() {
        let mut p = peer();
        let secs: Vec<u64> = (0..5).map(|_| probe_pause(&mut p, false, false, false).as_secs()).collect();
        assert_eq!(secs, vec![2, 8, 20, 60, 60]);
        assert_eq!(probe_pause(&mut p, false, false, true), REPULSE_PROBE_WAIT);
        assert_eq!(p.fail_count, 0);
        probe_pause(&mut p, false, false, false);
        assert_eq!(probe_pause(&mut p, false, true, false), UNWILLING_PAUSE);
        assert_eq!(p.fail_count, 0);
        probe_pause(&mut p, false, false, false);
        assert_eq!(probe_pause(&mut p, true, false, false), PROBE_PAUSE);
        assert_eq!(p.fail_count, 0);
    }

    #[test]
    fn repulse_and_rotation_wake_unnamed_peers() {
        let inner = Arc::new(Mutex::new(Inner::new()));
        let mut unnamed = peer();
        unnamed.fail_count = 3;
        unnamed.next_probe = Instant::now() + Duration::from_secs(60);
        let mut named = unnamed.clone();
        named.name = Some("iPhone".into());
        inner.lock().unwrap().peers.insert("a".into(), unnamed);
        inner.lock().unwrap().peers.insert("b".into(), named);
        forget_failures(&inner);
        assert_eq!(inner.lock().unwrap().peers["a"].fail_count, 0);
        assert_eq!(inner.lock().unwrap().peers["b"].fail_count, 3);
    }

    #[test]
    fn rotation_errors() {
        assert!(is_rotation_error("tcp:8770 The requested address is not valid in its context. (os error 10049)"));
        assert!(is_rotation_error("An established connection was aborted (os error 10053)"));
        assert!(is_rotation_error("Network is unreachable (os error 101)"));
        assert!(!is_rotation_error("connection refused (os error 10061)"));
        assert!(!is_rotation_error("timed out"));
        assert!(!is_rotation_error("os error 1010)"));
    }
}
