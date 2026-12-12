# Applies nekodrop's changes to the staged copy of winawdl's AirDrop engine.
# Usage: python patch-engine.py <staged airdrop folder>
#
# - A stable mDNS instance name (NEKODROP_SERVICE_ID, kept by the client), so
#   an engine restart (a new awdl0 after the radio restarts) shows up on the
#   iPhone as the same device instead of a second one.
# - Spare receiver ports: when 8771 is held by another program the receiver
#   takes the next free one of 8772-8779 (advertised in the mDNS SRV record,
#   so the iPhone follows), instead of waiting for 8771 forever.
# - Sender presents no TLS client certificate.  An iPhone rejects a self-signed
#   one with SSLV3_ALERT_BAD_CERTIFICATE on both /Discover and /Ask; AirDrop
#   receivers accept connections without a client cert, and identity rides in
#   the plist record instead.  Without this the send direction cannot work.
# - The sender's address is carried on asked, answered, incoming, stored, lost
#   and peer events, so the client matches a request to a peer by identity
#   rather than by display name (two devices may share a name).
import pathlib
import sys

NL = chr(10)
HELPER = NL.join([
    'SPARE_PORTS = (*range(8771, 8780), *range(18771, 18780), *range(28771, 28780))  # nekodrop: firewall allows these; avoids Hyper-V excluded blocks (#30)',
    '',
    '',
    'def _bind_spare(settings, watcher):',
    '    ports = [settings.port] + [p for p in SPARE_PORTS if p != settings.port]',
    '    for port in ports:',
    '        try:',
    '            return receiver.Receiver(port, settings, watcher)',
    '        except OSError as error:',
    "            blocked = (error.errno in (errno.EADDRINUSE, errno.EACCES)",
    "                       or getattr(error, 'winerror', None) in (10013, 10048))",
    '            if not blocked or port == ports[-1]:',
    '                raise',
    "            logging.warning('port %d unavailable (%s), trying the next', port, error)",
    '',
    '',
    '',
])

engine = pathlib.Path(sys.argv[1]) / 'engine.py'
text = engine.read_text(encoding='utf-8')
changed = False

old = 'service_id = secrets.token_hex(6)'
new = "service_id = os.environ.get('NEKODROP_SERVICE_ID') or secrets.token_hex(6)"
if new not in text:
    if old not in text:
        sys.exit('engine.py: the service id line moved; update patch-engine.py')
    text = text.replace(old, new, 1)
    if NL + 'import os' + NL not in text:
        text = text.replace(NL + 'import secrets' + NL, NL + 'import os' + NL + 'import secrets' + NL, 1)
    changed = True

old = 'server = receiver.Receiver(self.settings.port, self.settings, self.watcher)'
new = 'server = _bind_spare(self.settings, self.watcher)'
if new not in text:
    if old not in text:
        sys.exit('engine.py: the receiver bind line moved; update patch-engine.py')
    text = text.replace(old, new, 1)
    text = text.replace(NL + 'class ', NL + HELPER + 'class ', 1)
    changed = True

# #45: the --outdir default called valid_dir('~/Downloads') while the parser was
# built, so with no Downloads folder in the profile (deleted after choosing
# another receive folder) the engine died at start every few seconds, even
# though the client always passes --outdir.  A string default goes through
# `type` only when --outdir is missing, so standalone runs behave as before.
old = "default=receiver.valid_dir('~/Downloads'))"
new = "default='~/Downloads')  # nekodrop: checked only when --outdir is missing (#45)"
if new not in text:
    if text.count(old) != 1:
        sys.exit('engine.py: the --outdir default moved; update patch-engine.py')
    text = text.replace(old, new, 1)
    changed = True

if changed:
    engine.write_text(text, encoding='utf-8')
print('engine patched')

# sender.py: drop the client certificate from the TLS context.  The receiver
# rejects our self-signed cert; a sender without an Apple-issued identity is
# expected to present none at all.
sender = pathlib.Path(sys.argv[1]) / 'sender.py'
text = sender.read_text(encoding='utf-8')
old = NL.join([
    '    certificate, key = identity.ensure_self_signed(keys_dir)',
    '    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)',
    '    # A receiver visible to everyone presents a certificate nothing vouches',
    '    # for, and takes ours the same way.',
    '    context.check_hostname = False',
    '    context.verify_mode = ssl.CERT_NONE',
    '    context.load_cert_chain(certificate, key)',
])
new = NL.join([
    '    # Present no client certificate.  An iPhone in Everyone mode rejects a',
    '    # self-signed one with SSLV3_ALERT_BAD_CERTIFICATE on every connection.',
    '    # AirDrop receivers accept a connection with no client cert; identity',
    '    # is carried in the plist record, not in the TLS client certificate.',
    '    context = ssl.SSLContext(ssl.PROTOCOL_TLS_CLIENT)',
    '    context.check_hostname = False',
    '    context.verify_mode = ssl.CERT_NONE',
])
if new not in text:
    if old not in text:
        sys.exit('sender.py: the client_context body moved; update patch-engine.py')
    text = text.replace(old, new, 1)
    sender.write_text(text, encoding='utf-8')
    print('sender patched')

# engine.py: follow a receiver that announces itself again.  After a transfer
# in either direction an iPhone withdraws its AirDrop service and comes back
# under a new instance (#4: peer_gone, then WinError 10061 on its old port,
# then every retry failed at once with "gone").  A send to a peer that is gone,
# or refused on its old port, now waits up to FOLLOW_SECONDS for a receiver
# with the same name and sends there.
FOLLOW = [
    (
        '        self._shy_said = 0' + NL,
        '        self._shy_said = 0' + NL +
        '        self._gone_names = {}  # nekodrop: key -> name of receivers that went away' + NL,
    ),
    (
        NL.join([
            '            for key in [key for key in self._peers if key not in located]:',
            '                if self._peers.pop(key).name:',
            '                    gone.append(key)',
        ]),
        NL.join([
            '            for key in [key for key in self._peers if key not in located]:',
            '                old = self._peers.pop(key)',
            '                if old.name:',
            '                    self._gone_names[key] = old.name',
            '                    gone.append(key)',
        ]),
    ),
    (
        '    def link(self, scope):' + NL,
        NL.join([
            '    def find(self, key, wait):',
            '        """nekodrop: the receiver under `key`, or the one that came back with',
            '        its name, waiting up to `wait` seconds for it."""',
            '        deadline = time.monotonic() + wait',
            '        while True:',
            '            with self._lock:',
            '                peer = self._peers.get(key)',
            '                if peer and peer.name:',
            '                    return peer',
            '                name = self._gone_names.get(key)',
            '                if name:',
            '                    for other in self._peers.values():',
            '                        if other.name == name:',
            '                            return other',
            '            if time.monotonic() >= deadline or not self.wanted.is_set():',
            '                return None',
            '            time.sleep(0.5)',
            '',
            '    def went_away(self, key):',
            '        with self._lock:',
            '            return key in self._gone_names',
            '',
            '    def link(self, scope):',
            '',
        ]),
    ),
    (
        NL.join([
            '        peer = self.looking.peer(peer_key)',
            '        if not peer or scope is None:',
            "            failed('gone')",
            '            return',
        ]),
        NL.join([
            '        peer = self.looking.peer(peer_key)',
            '        # None for a receiver that went away: looked for again in _run.',
            '        if (not peer and not self.looking.went_away(peer_key)) or scope is None:',
            "            failed('gone')",
            '            return',
        ]),
    ),
    (
        NL.join([
            '        watch = SendWatch(self.events, key, sender.archive_bytes(files))',
            '        with self._lock:',
        ]),
        NL.join([
            '        watch = SendWatch(self.events, key, sender.archive_bytes(files))',
            '        watch.peer_key = peer_key',
            '        with self._lock:',
        ]),
    ),
    (
        NL.join([
            "        watch.state('asking')",
            '        try:',
            '            outcome = sender.deliver(peer.address, peer.port, scope, self.context,',
            '                                     self.settings.name, files, watch)',
        ]),
        NL.join([
            "        watch.state('asking')",
            '        try:',
            '            if peer is None:',
            '                peer = self.looking.find(watch.peer_key, FOLLOW_SECONDS)',
            '                if peer is None:',
            "                    watch.state('failed', reason='gone')",
            '                    return',
            '            try:',
            '                outcome = sender.deliver(peer.address, peer.port, scope, self.context,',
            '                                         self.settings.name, files, watch)',
            '            except (ConnectionRefusedError, TimeoutError):',
            '                # Refused or silent before answering: the receiver may be',
            '                # announcing itself again on another port.',
            '                if watch.reached or watch.cancelled:',
            '                    raise',
            '                fresh = self.looking.find(watch.peer_key, FOLLOW_SECONDS)',
            '                if fresh is None or (fresh.address, fresh.port) == (peer.address, peer.port):',
            '                    raise',
            "                logging.info('receiver came back on port %d; sending again', fresh.port)",
            '                peer = fresh',
            '                outcome = sender.deliver(peer.address, peer.port, scope, self.context,',
            '                                         self.settings.name, files, watch)',
        ]),
    ),
    (
        'BIND_RETRY_SECONDS = 5' + NL,
        'BIND_RETRY_SECONDS = 5' + NL +
        'FOLLOW_SECONDS = 15  # nekodrop: wait for a receiver that announces itself again' + NL,
    ),
]
engine = pathlib.Path(sys.argv[1]) / 'engine.py'
text = engine.read_text(encoding='utf-8')
changed = False
for old, new in FOLLOW:
    if new in text:
        continue
    if text.count(old) != 1:
        sys.exit('engine.py: a line the receiver-follow patch needs moved; update patch-engine.py')
    text = text.replace(old, new, 1)
    changed = True
if changed:
    engine.write_text(text, encoding='utf-8')
    print('engine: follows receivers that come back')

# transfer.py: throughput improvements for all cards (Intel, Realtek, ...):
# - 64 KiB DVZip blocks (4x fewer block headers / TLS records, matches AirDrop spec).
# - Adaptive incompressible-stream bypass: after 4 consecutive blocks do not shrink
#   under zlib level 1 (photos, HEIC, MP4, MOV, ZIP), emit DVZIP_STORED directly for
#   the next 32 blocks (2 MiB) before re-probing one block, cutting sender CPU ~90%
#   on media while still compressing text/mixed archives.
# - 0.5 s end-marker wait (down from 2 s) for iPhone videos/Live Photos that omit the
#   final chunked 0-length terminator.
transfer_path = pathlib.Path(sys.argv[1]) / 'transfer.py'
text = transfer_path.read_text(encoding='utf-8')
TRANSFER_PATCHES = [
    ('END_MARKER_WAIT_SECONDS = 2' + NL, 'END_MARKER_WAIT_SECONDS = 0.5  # nekodrop: faster video/Live Photo completion' + NL),
    # A large upload over AWDL can go quiet for longer than 30 s while the radio
    # re-syncs (a 184 MB transfer ended at 37.6 s with "nothing arrived for 30 s").
    # Waiting four times as long costs a dead peer a worker thread for two minutes;
    # giving up at 30 s throws away everything that was already received.
    ('READ_IDLE_TIMEOUT_SECONDS = 30' + NL, 'READ_IDLE_TIMEOUT_SECONDS = 120  # nekodrop: survive an AWDL stall in a large upload' + NL),
    ('IO_CHUNK_BYTES = 64 * KIB' + NL, 'IO_CHUNK_BYTES = 512 * KIB  # nekodrop: 512 KiB I/O chunks' + NL),
    ('DVZIP_BLOCK_BYTES = 16 * KIB' + NL, 'DVZIP_BLOCK_BYTES = 64 * KIB  # nekodrop: 64 KiB DVZip blocks' + NL),
    ("        return cand, os.fdopen(fd, 'wb')" + NL, "        return cand, os.fdopen(fd, 'wb', buffering=4 * MIB)  # nekodrop: 4 MiB output buffer" + NL),
    (
        NL.join([
            'def encode_dvzip(pieces):',
            '    """Yield the stream in `pieces` as DVZip blocks, each compressed only if',
            '    that makes it smaller."""',
            '    held = bytearray()',
            '    for piece in pieces:',
            '        held += piece',
            '        while len(held) >= DVZIP_BLOCK_BYTES:',
            '            yield _dvzip_block(bytes(held[:DVZIP_BLOCK_BYTES]))',
            '            del held[:DVZIP_BLOCK_BYTES]',
            '    if held:',
            '        yield _dvzip_block(bytes(held))',
        ]),
        NL.join([
            'def _dvzip_stored(data):',
            '    return (len(data) | DVZIP_STORED).to_bytes(4, \'big\') + data',
            '',
            '',
            'def encode_dvzip(pieces):',
            '    """Yield the stream in `pieces` as DVZip blocks, each compressed only if',
            '    that makes it smaller. Skips zlib on sustained incompressible runs (e.g.',
            '    photos/videos) and re-probes periodically so mixed archives still shrink."""',
            '    held = bytearray()',
            '    pos = 0',
            '    incomp_streak = 0',
            '    skip_left = 0',
            '    for piece in pieces:',
            '        held += piece',
            '        while len(held) - pos >= DVZIP_BLOCK_BYTES:',
            '            block = bytes(memoryview(held)[pos:pos + DVZIP_BLOCK_BYTES])',
            '            pos += DVZIP_BLOCK_BYTES',
            '            if skip_left > 0:',
            '                skip_left -= 1',
            '                yield _dvzip_stored(block)',
            '            else:',
            '                out = _dvzip_block(block)',
            '                if int.from_bytes(out[:4], \'big\') & DVZIP_STORED:',
            '                    incomp_streak += 1',
            '                    if incomp_streak >= 4:',
            '                        skip_left = 32',
            '                else:',
            '                    incomp_streak = 0',
            '                yield out',
            '        if pos >= 4 * DVZIP_BLOCK_BYTES:',
            '            del held[:pos]',
            '            pos = 0',
            '    if pos < len(held):',
            '        tail = bytes(memoryview(held)[pos:])',
            '        yield _dvzip_stored(tail) if skip_left > 0 else _dvzip_block(tail)',
        ]),
    ),
]
changed = False
for old, new in TRANSFER_PATCHES:
    if new in text:
        continue
    if text.count(old) != 1:
        sys.exit(f'transfer.py: expected line moved ({old[:48]!r}); update patch-engine.py')
    text = text.replace(old, new, 1)
    changed = True
if changed:
    transfer_path.write_text(text, encoding='utf-8')
    print('transfer: 64 KiB DVZip + adaptive stored bypass + 0.5 s tail wait')

# sender.py & receiver.py: 4 MiB socket buffers and TCP_NODELAY so bursty AWDL
# presence slots do not stall behind Winsock's 64 KiB default TCP window.
sender_path = pathlib.Path(sys.argv[1]) / 'sender.py'
text = sender_path.read_text(encoding='utf-8')
old_s = NL.join([
    '        try:',
    '            sock.settimeout(self.timeout)',
    '            sock.connect((self.host, self.port, 0, self.scope))',
])
new_s = NL.join([
    '        try:',
    '            sock.settimeout(self.timeout)',
    '            for opt in ((socket.IPPROTO_TCP, socket.TCP_NODELAY, 1),',
    '                        (socket.SOL_SOCKET, socket.SO_SNDBUF, 4 * 1024 * 1024),',
    '                        (socket.SOL_SOCKET, socket.SO_RCVBUF, 4 * 1024 * 1024)):',
    '                try:',
    '                    sock.setsockopt(*opt)',
    '                except OSError:',
    '                    pass',
    '            sock.connect((self.host, self.port, 0, self.scope))',
])
if 'SO_SNDBUF, 4 * 1024 * 1024' not in text:
    if text.count(old_s) != 1:
        sys.exit('sender.py: Connection.connect moved; update patch-engine.py')
    text = text.replace(old_s, new_s, 1)
    sender_path.write_text(text, encoding='utf-8')
    print('sender: 4 MiB socket buffers + TCP_NODELAY')

text = sender_path.read_text(encoding='utf-8')
sender_io_pairs = [
    ('IO_BLOCK_BYTES = 64 * 1024' + NL, 'IO_BLOCK_BYTES = 512 * 1024  # nekodrop: 512 KiB send reads' + NL),
    ("    with open(path, 'rb') as source:" + NL, "    with open(path, 'rb', buffering=4 * MIB) as source:" + NL),
]
changed = False
for old_io, new_io in sender_io_pairs:
    if new_io in text:
        continue
    if text.count(old_io) != 1:
        sys.exit(f'sender.py: {old_io[:48]!r} moved; update patch-engine.py')
    text = text.replace(old_io, new_io, 1)
    changed = True
if changed:
    sender_path.write_text(text, encoding='utf-8')
    print('sender: 512 KiB reads + 4 MiB file buffer')

text = sender_path.read_text(encoding='utf-8')
if "self._phase = 'tcp'" not in text:
    phase_pairs = [
        (
            NL.join([
                '        self.scope = scope',
                '        self.context = context',
            ]),
            NL.join([
                '        self.scope = scope',
                '        self.context = context',
                "        self._phase = 'init'",
            ]),
        ),
        (
            NL.join([
                '            sock.connect((self.host, self.port, 0, self.scope))',
                '            self.sock = self.context.wrap_socket(sock)',
            ]),
            NL.join([
                "            self._phase = 'tcp'",
                '            sock.connect((self.host, self.port, 0, self.scope))',
                "            self._phase = 'tls'",
                '            self.sock = self.context.wrap_socket(sock)',
                "            self._phase = 'http'",
            ]),
        ),
        (
            '        raise Unreachable(str(error) or type(error).__name__) from None',
            "        raise Unreachable(f'{connection._phase}:{port} {error or type(error).__name__}') from None",
        ),
    ]
    for old_p, new_p in phase_pairs:
        if text.count(old_p) != 1:
            sys.exit(f'sender.py: {old_p[:50]!r} moved; update patch-engine.py')
        text = text.replace(old_p, new_p, 1)
    sender_path.write_text(text, encoding='utf-8')
    print('sender: phase-tagged Unreachable diagnostics')

receiver_path = pathlib.Path(sys.argv[1]) / 'receiver.py'
text = receiver_path.read_text(encoding='utf-8')
old_r = NL.join([
    '    def setup(self):',
    '        self.request.settimeout(transfer.READ_IDLE_TIMEOUT_SECONDS)',
])
new_r = NL.join([
    '    rbufsize = 512 * 1024  # nekodrop: 512 KiB buffered TLS reads',
    '',
    '    def setup(self):',
    '        self.request.settimeout(transfer.READ_IDLE_TIMEOUT_SECONDS)',
    '        for opt in ((socket.IPPROTO_TCP, socket.TCP_NODELAY, 1),',
    '                    (socket.SOL_SOCKET, socket.SO_RCVBUF, 4 * 1024 * 1024),',
    '                    (socket.SOL_SOCKET, socket.SO_SNDBUF, 4 * 1024 * 1024)):',
    '            try:',
    '                self.request.setsockopt(*opt)',
    '            except OSError:',
    '                pass',
])
if new_r not in text:
    if text.count(old_r) != 1:
        sys.exit('receiver.py: Handler.setup moved; update patch-engine.py')
    text = text.replace(old_r, new_r, 1)
    receiver_path.write_text(text, encoding='utf-8')
    print('receiver: 4 MiB socket buffers + 512 KiB rbufsize + TCP_NODELAY')


# Contacts Only: nekodrop_identity.py (copied beside the engine by
# build-installer.ps1) gives the receiver and the sender an Apple ID identity
# when the client set NEKODROP_IDENTITY: the Apple-signed certificate on TLS,
# the validation record in /Discover and /Ask, and a Contacts Only filter on
# the receiver (NEKODROP_RECEIVE=contacts). Without one nothing changes.
# The hooks below import it, so the patch brings it along: engine-test ran the
# patched engine without it and every test module of receiver/sender/engine
# failed to import (ModuleNotFoundError) from 2.1.0 on.
_identity = pathlib.Path(__file__).resolve().parent.parent / 'installer' / 'nekodrop_identity.py'
(pathlib.Path(sys.argv[1]) / 'nekodrop_identity.py').write_bytes(_identity.read_bytes())


def _hook(name, pairs, mark, label='Apple ID identity (Contacts Only)'):
    path = pathlib.Path(sys.argv[1]) / name
    text = path.read_text(encoding='utf-8')
    if mark in text:
        return
    for old, new in pairs:
        if text.count(old) != 1:
            sys.exit(f'{name}: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    path.write_text(text, encoding='utf-8')
    print(f'{name}: {label}')


_hook('receiver.py', [
    (NL + 'import mdns' + NL, NL + 'import mdns' + NL + 'import nekodrop_identity' + NL),
    (NL.join([
        "        if self.path == '/Discover':",
        '            self.answer(self.identity_plist())',
        '        else:',
        '            self.handle_ask(body)',
    ]), NL.join([
        '        try:',
        "            sender_record = plistlib.loads(body).get('SenderRecordData') if body else None",
        '        except Exception:',
        '            sender_record = None',
        '        if not nekodrop_identity.allowed(sender_record):',
        "            self.reject(401, 'not one of the contacts (Contacts Only)')",
        '            return',
        "        if self.path == '/Discover':",
        '            self.answer(self.identity_plist())',
        '        else:',
        '            self.handle_ask(body)',
    ])),
    ("            'ReceiverModelName': settings.model," + NL,
     "            'ReceiverModelName': settings.model," + NL + '            **nekodrop_identity.receiver_extra(),' + NL),
    (NL.join([
        '    context.load_cert_chain(certificate, key)',
        '    # Senders present self-signed certificates, so none is asked for.',
    ]), NL.join([
        '    if not nekodrop_identity.load_into(context):',
        '        context.load_cert_chain(certificate, key)',
        '    # Senders present self-signed certificates, so none is asked for.',
    ])),
], 'import nekodrop_identity')

_hook('sender.py', [
    (NL + 'import mdns' + NL, NL + 'import mdns' + NL + 'import nekodrop_identity' + NL),
    (NL.join([
        '    context.verify_mode = ssl.CERT_NONE',
        '    return context',
    ]), NL.join([
        '    context.verify_mode = ssl.CERT_NONE',
        '    # With an Apple ID identity the Apple-signed certificate goes on: an',
        '    # iPhone takes that one (a self-signed one it refuses, see above).',
        '    nekodrop_identity.load_into(context)',
        '    return context',
    ])),
    ("post_plist(connection, '/Discover', {})", "post_plist(connection, '/Discover', nekodrop_identity.sender_body({}))"),
    ("        'SenderModelName': DEFAULT_MODEL," + NL,
     "        'SenderModelName': DEFAULT_MODEL," + NL + '        **nekodrop_identity.sender_extra(),' + NL),
], 'import nekodrop_identity')

# macOS 15 can follow the advertised SRV target with an IPv4 A query (#51,
# PR #55). awdl0 transports IPv6 only, so answer for the name we own with an
# explicit negative record, not a Windows APIPA address the peer cannot use.
# RFC 6762 §6.1: synthesized mDNS NSEC must not set the NSEC bit itself.
mdns = pathlib.Path(sys.argv[1]) / 'mdns.py'
text = mdns.read_text(encoding='utf-8')
if 'def address_response(self, types):' not in text:
    pairs = [
        (
            'TYPE_PTR, TYPE_TXT, TYPE_AAAA, TYPE_SRV, TYPE_NSEC = 12, 16, 28, 33, 47',
            'TYPE_A = 1\nTYPE_PTR, TYPE_TXT, TYPE_AAAA, TYPE_SRV, TYPE_NSEC = 12, 16, 28, 33, 47',
        ),
        (
            '# NSEC type bitmap, window 0, with bits 28 (AAAA) and 47 (NSEC) set.\n'
            'HOST_TYPES = bytes([0, 6, 0, 0, 0, 0x08, 0, 0x01])',
            '# Synthesized mDNS NSEC: window 0, only type 28 (AAAA) exists.\n'
            'HOST_TYPES = bytes([0, 4, 0, 0, 0, 0x08])',
        ),
        (
            """def question_names(packet):
    \"\"\"Lower-cased names a query asks about; empty for responses and for
    anything malformed.\"\"\"
    try:
        _, flags, questions = struct.unpack_from('!HHH', packet)
        if flags & FLAG_RESPONSE:
            return set()
        names = set()
        offset = 12
        for _ in range(questions):
            name, offset = decode_name(packet, offset)
            offset += 4
            names.add(name.lower())
        return names
    except (IndexError, struct.error, ValueError):
        return set()""",
            """def questions_in_with_qu(packet):
    \"\"\"((name, type) set, any_qu) from IN-class mDNS questions.\"\"\"
    try:
        _, flags, questions, _, _, _ = struct.unpack_from('!HHHHHH', packet)
        if flags & FLAG_RESPONSE:
            return set(), False
        found = set()
        any_qu = False
        offset = HEADER_BYTES
        for _ in range(questions):
            name, offset = decode_name(packet, offset)
            rtype, rclass = struct.unpack_from('!HH', packet, offset)
            offset += 4
            if rclass & ~CACHE_FLUSH == CLASS_IN:
                found.add((name.lower(), rtype))
                if rclass & CACHE_FLUSH:
                    any_qu = True
        return found, any_qu
    except (IndexError, struct.error, ValueError):
        return set(), False


def questions_in(packet):
    \"\"\"(name, type) from IN-class mDNS questions, including QU questions.\"\"\"
    return questions_in_with_qu(packet)[0]


def question_names(packet):
    return {name for name, _ in questions_in(packet)}""",
        ),
        (
            '    def response(self, alive=True):',
            """    def address_response(self, types):
        \"\"\"Reply to host address queries, with the requested result in Answer.\"\"\"
        unique = CLASS_IN | CACHE_FLUSH
        aaaa = _record(self.host_name, TYPE_AAAA, unique, TTL_HOST, self.address.packed)
        nsec = _record(self.host_name, TYPE_NSEC, unique, TTL_HOST,
                       encode_name(self.host_name) + HOST_TYPES)
        answers, additional = [], []
        (answers if TYPE_AAAA in types else additional).append(aaaa)
        (answers if TYPE_A in types else additional).append(nsec)
        header = struct.pack('!HHHHHH', 0, RESPONSE_FLAGS, 0, len(answers), 0, len(additional))
        return header + b''.join(answers + additional)

    def response(self, alive=True):""",
        ),
        (
            """    def _send(self, packet):
        try:
            self.sock.sendto(packet, (GROUP, PORT, 0, self.interface_index))
        except OSError as error:
            logging.warning('mdns: send failed: %s', error)""",
            """    def _send(self, packet):
        self._send_to(packet, (GROUP, PORT, 0, self.interface_index))

    def _send_to(self, packet, target):
        try:
            self.sock.sendto(packet, target)
        except OSError as error:
            logging.warning('mdns: send failed: %s', error)""",
        ),
        (
            """        asked = question_names(packet) & self.service.names()
        if asked:
            logging.info('mdns: %s asked for %s', sender[0].split('%')[0],
                         ', '.join(sorted(asked)))
        return bool(asked)""",
            """        names = self.service.names()
        raw_asked, any_qu = questions_in_with_qu(packet)
        asked = {(name, rtype) for name, rtype in raw_asked if name in names}
        self._last_qu_sender = (sender[0], sender[1], 0, self.interface_index) if (asked and any_qu) else None
        if asked:
            logging.info('mdns: %s asked for %s%s', sender[0].split('%')[0],
                         ', '.join(f'{name} (type {rtype})' for name, rtype in sorted(asked)),
                         ' (QU)' if any_qu else '')
        return asked""",
        ),
        (
            """        last_sent = 0.0
        while not self.stopping.is_set():
            asked = self._asked()
            since = time.monotonic() - last_sent
            if (asked and since >= MIN_REPLY_GAP_S) or since >= ANNOUNCE_PERIOD_S:
                self._send(announcement)
                last_sent = time.monotonic()""",
            """        last_announce = last_reply = float('-inf')
        while not self.stopping.is_set():
            now = time.monotonic()
            if now - last_announce >= ANNOUNCE_PERIOD_S:
                self._send(announcement)
                last_announce = now
            asked = self._asked()
            now = time.monotonic()
            if not asked or self.stopping.is_set() or now - last_reply < MIN_REPLY_GAP_S:
                continue
            host = self.service.host_name.lower()
            if all(name == host and rtype in (TYPE_A, TYPE_AAAA) for name, rtype in asked):
                reply = self.service.address_response({rtype for _, rtype in asked})
            else:
                reply = announcement
                last_announce = now
            qu_target = getattr(self, '_last_qu_sender', None)
            if qu_target is not None:
                self._send_to(reply, qu_target)
            self._send(reply)
            last_reply = now""",
        ),
    ]
    for old, new in pairs:
        if text.count(old) != 1:
            sys.exit(f'mdns.py: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    mdns.write_text(text, encoding='utf-8')
    print('mdns.py: IPv6-only host answers for macOS address queries')

# Keep a burst of unrelated multicast questions from suppressing direct QU
# replies. Bound recent unicast replies separately by recipient and packet.
if 'MAX_RECENT_QU_REPLIES = 64' not in text:
    pairs = [
        (
            'MIN_REPLY_GAP_S = 0.1\n',
            'MIN_REPLY_GAP_S = 0.1\nMAX_RECENT_QU_REPLIES = 64\n',
        ),
        (
            '        sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_MULTICAST_HOPS, 255)\n',
            '        sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_MULTICAST_HOPS, 255)\n'
            '        sock.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_UNICAST_HOPS, 255)\n',
        ),
        (
            "        last_announce = last_reply = float('-inf')\n",
            "        last_announce = last_reply = float('-inf')\n        recent_unicast = {}\n",
        ),
        (
            '            if not asked or self.stopping.is_set() or now - last_reply < MIN_REPLY_GAP_S:\n',
            '            if not asked or self.stopping.is_set():\n',
        ),
        (
            """            else:
                reply = announcement
                last_announce = now
            qu_target = getattr(self, '_last_qu_sender', None)
            if qu_target is not None:
                self._send_to(reply, qu_target)
            self._send(reply)
            last_reply = now""",
            """            else:
                reply = announcement
            qu_target = getattr(self, '_last_qu_sender', None)
            if qu_target is not None:
                key = qu_target, reply
                if now - recent_unicast.get(key, float('-inf')) >= MIN_REPLY_GAP_S:
                    if len(recent_unicast) >= MAX_RECENT_QU_REPLIES:
                        recent_unicast = {k: sent for k, sent in recent_unicast.items()
                                          if now - sent < MIN_REPLY_GAP_S}
                    if len(recent_unicast) < MAX_RECENT_QU_REPLIES:
                        self._send_to(reply, qu_target)
                        recent_unicast[key] = now
            if now - last_reply >= MIN_REPLY_GAP_S:
                self._send(reply)
                last_reply = now
                if reply is announcement:
                    last_announce = now""",
        ),
    ]
    for old, new in pairs:
        if text.count(old) != 1:
            sys.exit(f'mdns.py: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    mdns.write_text(text, encoding='utf-8')
    print('mdns.py: keep distinct unicast responses during query bursts')

# Ignore our own awdl0 link-local IPv6 address in mDNS Announcer & Browser:
# on Windows Winsock, IPV6_MULTICAST_LOOP=0 only suppresses loopback to the
# sending socket itself, not between Browser.sock and Announcer.sock bound with
# SO_REUSEADDR on port 5353, which otherwise made nekodrop list itself as a peer
# once Contacts Only / Everyone allowed self-/Discover, and caused Announcer to
# reply to Browser's own periodic queries.
text = mdns.read_text(encoding='utf-8')
if '_own_address' not in text:
    self_pairs = [
        (
            'import ipaddress\nimport logging\n',
            'import ipaddress\nimport logging\nimport netif\n',
        ),
        (
            'def encode_name(name):\n',
            'def _parse_ipv6(address):\n'
            '    if not address:\n'
            '        return None\n'
            '    try:\n'
            "        return ipaddress.IPv6Address(str(address).split('%')[0])\n"
            '    except ValueError:\n'
            '        return None\n\n\n'
            'def encode_name(name):\n',
        ),
        (
            '    def __init__(self, service_type, interface_index):\n'
            '        self.instances = Instances(service_type)\n'
            '        self.interface_index = interface_index\n',
            '    def __init__(self, service_type, interface_index, own_address=None):\n'
            '        self.instances = Instances(service_type)\n'
            '        self.interface_index = interface_index\n'
            '        _addr = own_address if own_address is not None else netif.link_local_address(interface_index)\n'
            '        self._own_address = _parse_ipv6(_addr)\n',
        ),
        (
            "        if sender[3] == self.interface_index:\n"
            "            self.heard += bool(response_records(packet))\n"
            "            self.instances.feed(packet, sender[0].split('%')[0])",
            "        src = sender[0].split('%')[0]\n"
            "        if sender[3] == self.interface_index and (self._own_address is None or _parse_ipv6(src) != self._own_address):\n"
            "            self.heard += bool(response_records(packet))\n"
            "            self.instances.feed(packet, src)",
        ),
        (
            '        if sender[3] != self.interface_index:\n'
            '            return False',
            "        if sender[3] != self.interface_index or _parse_ipv6(sender[0]) == self.service.address:\n"
            '            return False',
        ),
    ]
    for old, new in self_pairs:
        if text.count(old) != 1:
            sys.exit(f'mdns.py self-filter: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    mdns.write_text(text, encoding='utf-8')
    print('mdns.py: ignore local awdl0 multicast loopback between sockets')

# #263: after Windows left Modern Standby the radio was restarted while the
# client and engine were frozen, so the engine kept its mDNS sockets from the
# old awdl0.  Every multicast send then failed with WinError 10065 for hours:
# the PC could still find and send to an iPhone (unicast TCP worked), but its
# own announcements never went out and no iPhone listed it.  A few failed sends
# in a row now reopen the socket on the same interface (at most every 10 s).
text = mdns.read_text(encoding='utf-8')
if 'def _reopen_after_failures(' not in text and 'def _mdns_link_failure(' not in text:
    reopen_pairs = [
        (
            'class Announcer:\n',
            'REOPEN_AFTER_FAILURES = 3\n'
            'REOPEN_GAP_S = 10.0\n\n\n'
            'def _reopen_after_failures(owner, error, timeout):\n'
            '    """Count a failed send; reopen owner.sock once failures pile up."""\n'
            '    if getattr(error, "winerror", None) not in (10049, 10050, 10051, 10065):\n'
            '        return\n'
            '    owner._send_failures = getattr(owner, "_send_failures", 0) + 1\n'
            '    now = time.monotonic()\n'
            '    if (owner._send_failures < REOPEN_AFTER_FAILURES\n'
            '            or now - getattr(owner, "_reopened_at", float("-inf")) < REOPEN_GAP_S):\n'
            '        return\n'
            '    owner._reopened_at = now\n'
            '    try:\n'
            '        fresh = open_socket(owner.interface_index)\n'
            '    except OSError as reopen_error:\n'
            "        logging.warning('mdns: could not reopen the socket on interface %d: %s',\n"
            '                        owner.interface_index, reopen_error)\n'
            '        return\n'
            '    fresh.settimeout(timeout)\n'
            '    old, owner.sock = owner.sock, fresh\n'
            '    try:\n'
            '        old.close()\n'
            '    except OSError:\n'
            '        pass\n'
            "    logging.info('mdns: reopened the socket on interface %d after %d failed sends',\n"
            '                 owner.interface_index, owner._send_failures)\n'
            '    owner._send_failures = 0\n\n\n'
            'class Announcer:\n',
        ),
        (
            "            except OSError as error:\n"
            "                logging.warning('mdns: query failed: %s', error)\n",
            "                self._send_failures = 0\n"
            "            except OSError as error:\n"
            "                logging.warning('mdns: query failed: %s', error)\n"
            "                _reopen_after_failures(self, error, QUERY_PERIOD_S)\n",
        ),
        (
            "            self.sock.sendto(packet, target)\n"
            "        except OSError as error:\n"
            "            logging.warning('mdns: send failed: %s', error)",
            "            self.sock.sendto(packet, target)\n"
            "            self._send_failures = 0\n"
            "        except OSError as error:\n"
            "            logging.warning('mdns: send failed: %s', error)\n"
            "            _reopen_after_failures(self, error, ANNOUNCE_PERIOD_S)",
        ),
    ]
    for old, new in reopen_pairs:
        if text.count(old) != 1:
            sys.exit(f'mdns.py reopen: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    mdns.write_text(text, encoding='utf-8')
    print('mdns.py: reopen the socket after repeated send failures')

# #431: the interface can become unusable before a link-down notification
# arrives. Back off both sockets (not just reopen attempts) and stop probing
# the old peers until the socket can send or receive on that interface again.
text = mdns.read_text(encoding='utf-8')
if 'def _mdns_link_failure(' not in text:
    start = text.index('REOPEN_AFTER_FAILURES = 3\n')
    end = text.index('class Announcer:\n', start)
    text = text[:start] + '''MDNS_LINK_ERRORS = (10049, 10050, 10051, 10065)
MDNS_RETRY_MAX_S = 8.0


def _mdns_link_failure(owner, error, *, already_retrying=False):
    if not already_retrying and getattr(error, 'winerror', None) not in MDNS_LINK_ERRORS:
        return False
    previous = getattr(owner, '_mdns_retry_delay', 0.0)
    delay = min(previous * 2 if previous else 1.0, MDNS_RETRY_MAX_S)
    owner._mdns_retry_delay = delay
    owner._mdns_retry_at = time.monotonic() + delay
    if not previous:
        logging.warning('mdns: interface %d unavailable; pausing discovery: %s',
                        owner.interface_index, error)
    return True


def _mdns_link_works(owner):
    if getattr(owner, '_mdns_retry_delay', 0.0):
        logging.info('mdns: interface %d is responding again', owner.interface_index)
        owner._mdns_retry_delay = 0.0
        owner._mdns_retry_at = None


def _mdns_retry_socket(owner, timeout, wait):
    due = getattr(owner, '_mdns_retry_at', None)
    if due is None:
        return True
    remaining = due - time.monotonic()
    if remaining > 0:
        wait(min(remaining, QUERY_PERIOD_S))
        return False
    fresh = None
    try:
        fresh = open_socket(owner.interface_index)
        fresh.settimeout(timeout)
    except OSError as error:
        if fresh is not None:
            fresh.close()
        _mdns_link_failure(owner, error, already_retrying=True)
        return False
    old, owner.sock = owner.sock, fresh
    old.close()
    # Keep the accumulated delay until IO succeeds; merely opening a socket
    # does not mean this interface has a usable route.
    owner._mdns_retry_at = None
    return True


''' + text[end:]
    mdns_backoff_pairs = [
        (
            '    def poll(self):\n',
            '    @property\n'
            '    def link_faulted(self):\n'
            "        return bool(getattr(self, '_mdns_retry_delay', 0.0))\n\n"
            '    def poll(self):\n',
        ),
        (
            '        if time.monotonic() - self._last_asked >= QUERY_PERIOD_S:\n',
            '        if not _mdns_retry_socket(self, QUERY_PERIOD_S, time.sleep):\n'
            '            return {}\n'
            '        if time.monotonic() - self._last_asked >= QUERY_PERIOD_S:\n',
        ),
        (
            "                self._send_failures = 0\n"
            "            except OSError as error:\n"
            "                logging.warning('mdns: query failed: %s', error)\n"
            '                _reopen_after_failures(self, error, QUERY_PERIOD_S)\n',
            '                _mdns_link_works(self)\n'
            '            except OSError as error:\n'
            '                if _mdns_link_failure(self, error):\n'
            '                    return {}\n'
            "                logging.warning('mdns: query failed: %s', error)\n",
        ),
        (
            "        except OSError as error:\n"
            "            logging.warning('mdns: receive failed: %s', error)\n"
            "            time.sleep(MIN_REPLY_GAP_S)\n"
            "            return self.instances.located()\n",
            "        except OSError as error:\n"
            "            if _mdns_link_failure(self, error):\n"
            "                return {}\n"
            "            logging.warning('mdns: receive failed: %s', error)\n"
            "            time.sleep(MIN_REPLY_GAP_S)\n"
            "            return self.instances.located()\n",
        ),
        (
            "            self.heard += bool(response_records(packet))\n",
            "            _mdns_link_works(self)\n"
            "            self.heard += bool(response_records(packet))\n",
        ),
        (
            '        try:\n'
            '            self.sock.sendto(packet, target)\n'
            '            self._send_failures = 0\n'
            '        except OSError as error:\n'
            "            logging.warning('mdns: send failed: %s', error)\n"
            '            _reopen_after_failures(self, error, ANNOUNCE_PERIOD_S)\n',
            "        if getattr(self, '_mdns_retry_at', None) is not None:\n"
            '            return\n'
            '        try:\n'
            '            self.sock.sendto(packet, target)\n'
            '            _mdns_link_works(self)\n'
            '        except OSError as error:\n'
            '            if not self.stopping.is_set() and not _mdns_link_failure(self, error):\n'
            "                logging.warning('mdns: send failed: %s', error)\n",
        ),
        (
            "        except OSError as error:\n"
            '            if not self.stopping.is_set():\n'
            "                logging.warning('mdns: receive failed: %s', error)\n"
            "                time.sleep(MIN_REPLY_GAP_S)\n"
            "            return False\n",
            "        except OSError as error:\n"
            "            if not self.stopping.is_set() and not _mdns_link_failure(self, error):\n"
            "                logging.warning('mdns: receive failed: %s', error)\n"
            "                self.stopping.wait(MIN_REPLY_GAP_S)\n"
            "            return False\n",
        ),
        (
            "        names = self.service.names()\n",
            "        _mdns_link_works(self)\n"
            "        names = self.service.names()\n",
        ),
        (
            "        while not self.stopping.is_set():\n"
            "            now = time.monotonic()\n",
            "        while not self.stopping.is_set():\n"
            "            if not _mdns_retry_socket(self, ANNOUNCE_PERIOD_S, self.stopping.wait):\n"
            "                continue\n"
            "            now = time.monotonic()\n",
        ),
        (
            "                self._send(announcement)\n"
            "                last_announce = now\n"
            "            asked = self._asked()\n",
            "                self._send(announcement)\n"
            "                last_announce = now\n"
            "                if getattr(self, '_mdns_retry_at', None) is not None:\n"
            "                    continue\n"
            "            asked = self._asked()\n",
        ),
    ]
    for old, new in mdns_backoff_pairs:
        if text.count(old) != 1:
            sys.exit(f'mdns.py interface retry: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    mdns.write_text(text, encoding='utf-8')

# Link sharing & media format support:
# - Extract http(s) URLs from AirDrop Ask Items even when an app (e.g. Bilibili,
#   Xiaohongshu, WeChat) wraps the link with title text or omits TransferType.links
#   when Files is empty, while keeping is_web_link() strict for safety.
# - Allow opting into original HEIC/HEVC media via NEKODROP_MEDIA_MODE=original
#   (default stays compatible JPEG/H.264).
transfer_path = pathlib.Path(sys.argv[1]) / 'transfer.py'
text = transfer_path.read_text(encoding='utf-8')
if 'def extract_web_links(ask):' not in text:
    old = NL.join([
        'def is_web_link(item):',
        "    return (isinstance(item, str) and item.startswith(('http://', 'https://'))",
        '            and not LINK_BREAKING_CHAR.search(item))',
    ])
    new = NL.join([
        'def is_web_link(item):',
        "    return (isinstance(item, str) and item.startswith(('http://', 'https://'))",
        '            and not LINK_BREAKING_CHAR.search(item))',
        '',
        '',
        "WEB_LINK_RE = re.compile(r'https?://[^\\s<>\"\\'\\x00-\\x1f\\x7f]+')",
        "LINK_TRAILING_PUNCT = '.,;:!?)]}）】》。，；：！？'",
        '',
        '',
        'def extract_web_links(ask):',
        '    """Return safe http(s) URLs carried in an Ask\'s Items (plain URLs, share',
        '    strings such as Bilibili shares containing a URL, or dict values)."""',
        "    items = ask.get('Items') or []",
        '    if not items:',
        '        return []',
        '    found = []',
        '    for item in items:',
        '        if is_web_link(item):',
        '            if item not in found:',
        '                found.append(item)',
        '            continue',
        '        candidates = []',
        '        if isinstance(item, str):',
        '            candidates = WEB_LINK_RE.findall(item)',
        '        elif isinstance(item, dict):',
        '            for val in item.values():',
        '                if isinstance(val, str):',
        '                    candidates.extend(WEB_LINK_RE.findall(val))',
        '        for raw in candidates:',
        '            cleaned = raw.rstrip(LINK_TRAILING_PUNCT)',
        '            if is_web_link(cleaned) and cleaned not in found:',
        '                found.append(cleaned)',
        '    return found',
        '',
        '',
        'def save_preview_icon(ask, key):',
        '    """Write ask[FileIcon] (JPEG/PNG/JP2 preview bytes) to a temp file for',
        '    Windows toast hero previews, pruning old temp previews."""',
        "    icon = ask.get('FileIcon')",
        '    if not isinstance(icon, (bytes, bytearray)) or len(icon) < 16 or len(icon) > 2 * 1024 * 1024:',
        "        return ''",
        "    if icon.startswith(b'\\xff\\xd8\\xff'):",
        "        ext = '.jpg'",
        "    elif icon.startswith(b'\\x89PNG\\r\\n\\x1a\\n'):",
        "        ext = '.png'",
        "    elif icon.startswith(b'\\x00\\x00\\x00\\x0cjP  ') or icon.startswith(b'\\xff\\x4f\\xff\\x51'):",
        "        ext = '.jp2'",
        '    else:',
        "        return ''",
        '    try:',
        "        import tempfile",
        "        root = os.path.join(tempfile.gettempdir(), 'nekodrop-previews')",
        '        os.makedirs(root, exist_ok=True)',
        '        entries = sorted((os.path.join(root, n) for n in os.listdir(root)),',
        '                         key=lambda p: os.path.getmtime(p), reverse=True)',
        '        for stale in entries[24:]:',
        '            with contextlib.suppress(OSError):',
        '                os.unlink(stale)',
        "        out = os.path.join(root, f'ask-{safe_name(str(key), \"icon\")}-{os.getpid()}{ext}')",
        "        with open(out, 'wb') as f:",
        '            f.write(icon)',
        '        return out',
        '    except OSError:',
        "        return ''",
    ])
    if text.count(old) != 1:
        sys.exit('transfer.py: is_web_link moved; update patch-engine.py')
    text = text.replace(old, new, 1)
    transfer_path.write_text(text, encoding='utf-8')
    print('transfer.py: extract_web_links for app share strings')

receiver_path = pathlib.Path(sys.argv[1]) / 'receiver.py'
text = receiver_path.read_text(encoding='utf-8')
if 'def _media_capabilities():' not in text:
    pairs = [
        (
            "MEDIA_CAPABILITIES = json.dumps({'Version': 1}).encode()",
            NL.join([
                "MEDIA_CAPABILITIES = json.dumps({'Version': 1}).encode()",
                '_VT_HEVC_LEVELS = {',
                "    str(p): {'VTMaxPlaybackLevel': 186, 'VTIsHardwareAccelerated': True, 'VTMaxDecodeLevel': 186}",
                '    for p in (1, 2, 3, 4)',
                '}',
                '# Real Apple PFMediaCapabilities v3 payload (verified against live iPhone Air iOS 26',
                '# and Apple Silicon macOS /Discover responses). Version 1 keys are ignored by iOS and',
                '# force full on-device HEIC->JPEG and HEVC->H.264 transcoding before /Ask.',
                'MEDIA_CAPABILITIES_ORIGINAL = json.dumps({',
                "    'SupportsAdjustmentBaseResources': True,",
                "    'Version': 3,",
                "    'Codecs': {",
                "        'hvc1': {",
                "            'Profiles': {",
                "                'VTIsHDRAllowedOnDevice': True,",
                "                'VTSupportedProfiles': [1, 2, 3, 4],",
                "                'VTDoViIsHardwareAccelerated': True,",
                "                'VTDoViSupportedLevels': [f'{i:02d}' for i in range(1, 10)],",
                "                'VTPerProfileSupport': _VT_HEVC_LEVELS,",
                "                'VTDoViSupportedProfiles': ['05', '08'],",
                '            },',
                '        },',
                "        'CodecSupport': {",
                "            'VTIsHDRAllowedOnDevice': True,",
                "            'VTCodecSupportDict': {",
                "                'hvc1': {",
                "                    'VTIsHDRAllowedOnDevice': True,",
                "                    'VTPerProfileSupport': _VT_HEVC_LEVELS,",
                "                    'VTSupportedProfiles': [1, 2, 3, 4],",
                '                },',
                "                'apcs': {'VTIsHardwareAccelerated': True},",
                "                'apcn': {'VTIsHardwareAccelerated': True},",
                "                'apch': {'VTIsHardwareAccelerated': True},",
                "                'apco': {'VTIsHardwareAccelerated': True},",
                "                'ap4x': {'VTIsHardwareAccelerated': True},",
                "                'ap4h': {'VTIsHardwareAccelerated': True},",
                '            },',
                '        },',
                '    },',
                "    'ContainerFormats': {",
                "        'public.heif-standard': {",
                "            'HeifSubtypes': ['public.avci', 'public.avif', 'public.heic', 'public.heics', 'public.heif'],",
                '        },',
                '    },',
                "    'Vendor': {",
                "        'com.apple': {'LivePhotoFormatVersion': '1', 'AssetBundleFormatVersion': '1'},",
                '    },',
                "}, separators=(',', ':')).encode()",
                '',
                '',
                'def _media_capabilities():',
                "    if os.environ.get('NEKODROP_MEDIA_MODE') == 'original':",
                '        return MEDIA_CAPABILITIES_ORIGINAL',
                '    return MEDIA_CAPABILITIES',
            ]),
        ),
        (
            NL.join([
                '    def answer(self, body):',
                '        self.send_response(200)',
                "        self.send_header('Content-Length', str(len(body)))",
                '        self.end_headers()',
                '        self.wfile.write(body)',
            ]),
            NL.join([
                '    def answer(self, body, close=False):',
                '        self.send_response(200)',
                "        self.send_header('Content-Type', 'application/octet-stream')",
                "        self.send_header('Content-Length', str(len(body)))",
                '        if close:',
                "            self.send_header('Connection', 'close')",
                '            self.close_connection = True',
                '        self.end_headers()',
                '        self.wfile.write(body)',
            ]),
        ),
        (
            "        if self.path == '/Discover':" + NL + '            self.answer(self.identity_plist())',
            "        if self.path == '/Discover':" + NL
            + '            status_code = 200 if nekodrop_identity.is_contact(sender_record) else 100' + NL
            + '            self.answer(self.identity_plist(status_code=status_code))',
        ),
        (
            NL.join([
                '    def identity_plist(self):',
                '        settings = self.server.settings',
                '        return plistlib.dumps({',
                "            'ReceiverMediaCapabilities': MEDIA_CAPABILITIES,",
                "            'ReceiverComputerName': settings.name,",
                "            'ReceiverModelName': settings.model,",
                '            **nekodrop_identity.receiver_extra(),',
                '        }, fmt=plistlib.FMT_BINARY)',
            ]),
            NL.join([
                '    def identity_plist(self, status_code=None):',
                '        settings = self.server.settings',
                '        payload = {',
                "            'ReceiverMediaCapabilities': _media_capabilities(),",
                "            'ReceiverComputerName': settings.name,",
                "            'ReceiverModelName': settings.model,",
                '            **nekodrop_identity.receiver_extra(),',
                '        }',
                '        if status_code is not None:',
                "            payload['StatusCode'] = status_code",
                '        return plistlib.dumps(payload, fmt=plistlib.FMT_BINARY)',
            ]),
        ),
        (
            NL.join([
                "        if 'links' in kinds:",
                '            links = []',
                '            for item in items:',
                '                if not transfer.is_web_link(item):',
                "                    logging.warning('ask: ignoring non-web item %.80r', item)",
                '                    continue',
                '                stored = transfer.store_link(item, self.server.settings.dest)',
                "                logging.info('link stored as %s', stored)",
                '                links.append(stored)',
                '            watcher.stored(self.accepted, links)',
                '        self.answer(self.identity_plist())',
            ]),
            NL.join([
                '        if items:',
                "            logging.info('ask extras: keys=%s items=%d types=%s bundle=%s files=%d',",
                "                         sorted(ask.keys()), len(items), sorted(kinds), ask.get('BundleID'), len(files))",
                '        extracted = transfer.extract_web_links(ask)',
                '        links_stored = False',
                "        if 'links' in kinds or extracted:",
                '            links = []',
                '            for url in extracted:',
                '                stored = transfer.store_link(url, self.server.settings.dest)',
                "                logging.info('link stored as %s', stored)",
                '                links.append(stored)',
                '            if not extracted and items:',
                '                for item in items:',
                "                    logging.warning('ask: ignoring non-web item %.80r', item)",
                '            watcher.stored(self.accepted, links)',
                '            links_stored = bool(links)',
                '            if links_stored and hasattr(self.accepted, "__dict__"):',
                '                self.accepted.links_already_stored = True',
                '        self.answer(self.identity_plist(), close=(links_stored and not files))',
            ]),
        ),
        (
            '        watcher.stored(token, written)',
            NL.join([
                "        if not getattr(token, 'links_already_stored', False):",
                '            watcher.stored(token, written)',
                '        else:',
                "            logging.info('upload %s: sidecar file(s) accepted after mixed link ask: %s', tid, ', '.join(written))",
            ]),
        ),
    ]
    for old, new in pairs:
        if text.count(old) != 1:
            sys.exit(f'receiver.py: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    receiver_path.write_text(text, encoding='utf-8')
    print('receiver.py: app link extraction + configurable media capabilities')

engine_path = pathlib.Path(sys.argv[1]) / 'engine.py'
text = engine_path.read_text(encoding='utf-8')
if 'contact=contact' not in text:
    pairs = [
        (NL + 'import mdns' + NL, NL + 'import mdns' + NL + 'import nekodrop_identity' + NL),
        (
            NL.join([
                '    def _open(self, sender_name, model, files, links, waits):',
                '        with self._lock:',
                '            key = next(self._keys)',
                '            if waits:',
                '                # Before the request is said: its answer may come back at once.',
                "                self._waiting[key] = {'made': threading.Event(), 'accept': False}",
                "        sizes = [file['size'] for file in files]",
                '        total = sum(sizes) if sizes and None not in sizes else None',
                "        self.events.say('asked', id=key, sender=sender_name, model=model, files=files,",
                '                        links=links, total=total, waits=waits)',
                '        return Accepted(key, total)',
                '',
                '    def asked(self, ask, address, left):',
                "        kinds = ask.get('TransferType') or {}",
                "        links = sum(1 for item in ask.get('Items') or [] if transfer.is_web_link(item)) \\",
                "            if 'links' in kinds else 0",
                '        waits = self.settings.ask',
                "        accepted = self._open(ask.get('SenderComputerName'), ask.get('SenderModelName'),",
                '                              announced_files(ask), links, waits)',
            ]),
            NL.join([
                '    def _open(self, sender_name, model, files, links, waits, urls=None, contact=False, icon=\'\'):',
                '        with self._lock:',
                '            key = next(self._keys)',
                '            if waits:',
                '                # Before the request is said: its answer may come back at once.',
                "                self._waiting[key] = {'made': threading.Event(), 'accept': False}",
                "        sizes = [file['size'] for file in files]",
                '        total = sum(sizes) if sizes and None not in sizes else None',
                "        self.events.say('asked', id=key, sender=sender_name, model=model, files=files,",
                '                        links=links, urls=urls or [], contact=contact, icon=icon, total=total, waits=waits)',
                '        return Accepted(key, total)',
                '',
                '    def asked(self, ask, address, left):',
                '        urls = transfer.extract_web_links(ask)',
                '        links = len(urls)',
                "        contact = nekodrop_identity.is_contact(ask.get('SenderRecordData'))",
                "        tid = ask.get('TransferID')",
        "        if isinstance(tid, dict):",
        "            tid = tid.get('id')",
        "        icon = transfer.save_preview_icon(ask, tid or secrets.token_hex(4))",
                '        waits = self.settings.ask',
                "        accepted = self._open(ask.get('SenderComputerName'), ask.get('SenderModelName'),",
                '                              announced_files(ask), links, waits, urls=urls, contact=contact, icon=icon)',
            ]),
        ),
    ]
    for old, new in pairs:
        if text.count(old) != 1:
            sys.exit(f'engine.py: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    engine_path.write_text(text, encoding='utf-8')
    print('engine.py: include extracted link URLs and contact flag in asked events')

# cpio.py: 512 KiB extraction chunks (8x fewer read/write calls on large files).
cpio_path = pathlib.Path(sys.argv[1]) / 'cpio.py'
text = cpio_path.read_text(encoding='utf-8')
old_c = 'BLOCK_BYTES = 64 * 1024' + NL
new_c = 'BLOCK_BYTES = 512 * 1024  # nekodrop: 512 KiB CPIO extraction chunks' + NL
if new_c not in text:
    if text.count(old_c) != 1:
        sys.exit('cpio.py: BLOCK_BYTES moved; update patch-engine.py')
    text = text.replace(old_c, new_c, 1)
    cpio_path.write_text(text, encoding='utf-8')
    print('cpio.py: 512 KiB extraction chunks')

# transfer.py: streaming DVZip -> CPIO extraction (eliminates the second full-size
# temp file copy in store_upload) + AsyncBufferedWriter so TLS receive never stalls
# on synchronous NTFS writes.
transfer_path = pathlib.Path(sys.argv[1]) / 'transfer.py'
text = transfer_path.read_text(encoding='utf-8')
if 'class _DvzipStream:' not in text:
    stream_pairs = [
        (
            'import contextlib' + NL,
            'import collections' + NL + 'import contextlib' + NL + 'import queue' + NL,
        ),
        (
            NL.join([
                'def store_upload(raw, dest, tid, receive_budget):',
                '    """Decode and extract regular files, removing every output on failure."""',
                '    created = []',
                '    try:',
                '        with tempfile.TemporaryFile(dir=dest) as archive:',
                '            raw.seek(0)',
                "            logging.debug('upload %s: body starts with %s', tid, raw.read(8).hex())",
                '            decoded = decode_dvzip(raw, archive, receive_budget.byte_limit, dest)',
                '            # The wire copy is no longer needed. Release its blocks before the',
                '            # extracted files begin consuming space.',
                '            raw.seek(0)',
                '            raw.truncate(0)',
                '            archive.seek(0)',
                "            logging.info('upload %s: decoded to %d bytes', tid, decoded)",
                '            return _extract(archive, dest,',
                '                            ExtractionBudget(receive_budget.byte_limit), created)',
                '    except Exception:',
                '        for name in reversed(created):',
                '            with contextlib.suppress(FileNotFoundError):',
                '                os.unlink(os.path.join(dest, name))',
                '        raise',
            ]),
            NL.join([
                'class _DvzipStream:',
                '    """Pull-based gzip/DVZip decoder feeding cpio.read_entries directly,',
                '    eliminating the intermediate decoded temp file copy."""',
                '',
                '    def __init__(self, source, byte_limit):',
                '        self._source = source',
                '        self._limit = byte_limit',
                '        self.total = 0',
                '        self._chunks = collections.deque()',
                '        self._off = 0',
                '        self._avail = 0',
                '        self._eof = False',
                '        self._source.seek(0)',
                '        magic = self._source.read(2)',
                '        self._source.seek(0)',
                "        self._is_gzip = (magic == b'\\x1f\\x8b')",
                '        self._gz = zlib.decompressobj(zlib.MAX_WBITS | 16) if self._is_gzip else None',
                '        self._block_left = 0',
                '        self._block_stored = False',
                '        self._block_dec = None',
                '',
                '    def _emit(self, data):',
                '        if not data:',
                '            return',
                '        if self.total + len(data) > self._limit:',
                '            raise UploadLimitError(',
                "                f'decompressed archive exceeds {self._limit}-byte limit')",
                '        self.total += len(data)',
                '        self._chunks.append(data)',
                '        self._avail += len(data)',
                '',
                '    def _inflate_all(self, dec, data):',
                '        while data:',
                '            remaining = self._limit - self.total',
                '            output = dec.decompress(data, min(IO_CHUNK_BYTES, remaining + 1))',
                '            self._emit(output)',
                '            if dec.unconsumed_tail:',
                '                data = dec.unconsumed_tail',
                '            else:',
                '                return',
                '',
                '    def _fill_one(self):',
                '        if self._is_gzip:',
                '            data = self._source.read(IO_CHUNK_BYTES)',
                '            if not data:',
                '                self._emit(self._gz.flush())',
                '                if not self._gz.eof:',
                "                    raise ValueError('truncated gzip body')",
                '                self._eof = True',
                '                return',
                '            self._inflate_all(self._gz, data)',
                '            if self._gz.unused_data:',
                "                raise ValueError('gzip body has trailing data')",
                '            return',
                '        if self._block_left == 0:',
                '            if self._block_dec is not None:',
                '                self._emit(self._block_dec.flush())',
                '                if not self._block_dec.eof:',
                "                    raise ValueError('truncated compressed block')",
                '                self._block_dec = None',
                '                if self._avail:',
                '                    return',
                '            header = self._source.read(4)',
                '            if not header:',
                '                self._eof = True',
                '                return',
                '            if len(header) != 4:',
                "                raise ValueError(f'truncated DVZip block header: {len(header)} bytes')",
                "            value = int.from_bytes(header, 'big')",
                '            self._block_left = value & 0x7fffffff',
                '            self._block_stored = bool(value & 0x80000000)',
                '            self._block_dec = None if self._block_stored else zlib.decompressobj()',
                '            if self._block_left == 0:',
                '                return',
                '        data = self._source.read(min(self._block_left, IO_CHUNK_BYTES))',
                '        if not data:',
                "            kind = 'stored' if self._block_stored else 'compressed'",
                "            raise ValueError(f'truncated {kind} block: {self._block_left} bytes missing')",
                '        self._block_left -= len(data)',
                '        if self._block_stored:',
                '            self._emit(data)',
                '        else:',
                '            self._inflate_all(self._block_dec, data)',
                '            if self._block_dec.unused_data:',
                "                raise ValueError('compressed block has trailing data')",
                '            if self._block_left == 0:',
                '                self._emit(self._block_dec.flush())',
                '                if not self._block_dec.eof:',
                "                    raise ValueError('truncated compressed block')",
                '                self._block_dec = None',
                '',
                '    def read(self, size=-1):',
                '        if size == 0:',
                "            return b''",
                '        if size < 0:',
                '            while not self._eof:',
                '                self._fill_one()',
                '            size = self._avail',
                '        else:',
                '            while self._avail < size and not self._eof:',
                '                self._fill_one()',
                '        if self._avail == 0:',
                "            return b''",
                '        want = min(size, self._avail)',
                '        head = self._chunks[0]',
                '        head_rem = len(head) - self._off',
                '        if head_rem >= want:',
                '            if self._off == 0 and head_rem == want:',
                '                self._chunks.popleft()',
                '                self._avail -= want',
                '                return head',
                '            out = head[self._off:self._off + want]',
                '            self._off += want',
                '            self._avail -= want',
                '            if self._off == len(head):',
                '                self._chunks.popleft()',
                '                self._off = 0',
                '            return out',
                '        parts = []',
                '        left = want',
                '        while left:',
                '            head = self._chunks[0]',
                '            if self._off:',
                '                head = head[self._off:]',
                '                self._off = 0',
                '            if len(head) <= left:',
                '                self._chunks.popleft()',
                '                parts.append(head)',
                '                left -= len(head)',
                '            else:',
                '                parts.append(head[:left])',
                '                self._chunks[0] = head[left:]',
                '                left = 0',
                '        self._avail -= want',
                "        return b''.join(parts)",
                '',
                '    def drain(self):',
                '        """Consume trailing CPIO padding and verify clean gzip/DVZip EOF."""',
                '        while not self._eof:',
                '            self._chunks.clear()',
                '            self._off = 0',
                '            self._avail = 0',
                '            self._fill_one()',
                '        return self.total',
                '',
                '',
                'class AsyncBufferedWriter:',
                '    """Offloads raw temp-file writes to a daemon thread so TLS reads never',
                '    stall on synchronous NTFS writes."""',
                '',
                '    def __init__(self, target, max_pending=32):',
                '        self._target = target',
                '        self._queue = queue.Queue(maxsize=max_pending)',
                '        self._error = None',
                '        self._closed = False',
                "        self._thread = threading.Thread(target=self._run, name='nekodrop-rx-writer', daemon=True)",
                '        self._thread.start()',
                '',
                '    def _run(self):',
                '        while True:',
                '            item = self._queue.get()',
                '            if item is None:',
                '                return',
                '            if self._error is not None:',
                '                continue',
                '            try:',
                '                written = self._target.write(item)',
                '                if written != len(item):',
                "                    self._error = OSError(f'short async write: {written} of {len(item)} bytes')",
                '            except Exception as exc:',
                '                self._error = exc',
                '',
                '    def write(self, data):',
                '        if self._error is not None:',
                '            raise self._error',
                '        if not data:',
                '            return 0',
                '        self._queue.put(data)',
                '        if self._error is not None:',
                '            raise self._error',
                '        return len(data)',
                '',
                '    def close(self):',
                '        if not self._closed:',
                '            self._closed = True',
                '            self._queue.put(None)',
                '            self._thread.join()',
                '        if self._error is not None:',
                '            raise self._error',
                "        if hasattr(self._target, 'flush'):",
                '            self._target.flush()',
                '',
                '    def abort(self):',
                '        if not self._closed:',
                '            self._closed = True',
                '            while True:',
                '                try:',
                '                    self._queue.get_nowait()',
                '                except queue.Empty:',
                '                    break',
                '            self._queue.put(None)',
                '            self._thread.join()',
                '',
                '',
                'def store_upload(raw, dest, tid, receive_budget):',
                '    """Decode and extract regular files in a single pass, removing every output on failure."""',
                '    created = []',
                '    try:',
                '        raw.seek(0)',
                "        logging.debug('upload %s: body starts with %s', tid, raw.read(8).hex())",
                '        stream = _DvzipStream(raw, receive_budget.byte_limit)',
                '        written = _extract(stream, dest,',
                '                           ExtractionBudget(receive_budget.byte_limit), created)',
                '        decoded = stream.drain()',
                '        raw.seek(0)',
                '        raw.truncate(0)',
                "        logging.info('upload %s: decoded to %d bytes', tid, decoded)",
                '        return written',
                '    except Exception:',
                '        for name in reversed(created):',
                '            with contextlib.suppress(FileNotFoundError):',
                '                os.unlink(os.path.join(dest, name))',
                '        raise',
            ]),
        ),
    ]
    for old, new in stream_pairs:
        if text.count(old) != 1:
            sys.exit(f'transfer.py: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    transfer_path.write_text(text, encoding='utf-8')
    print('transfer.py: streaming DVZip->CPIO extraction + AsyncBufferedWriter')

# receiver.py: 4 MiB temp-file buffering + AsyncBufferedWriter write-behind queue.
receiver_path = pathlib.Path(sys.argv[1]) / 'receiver.py'
text = receiver_path.read_text(encoding='utf-8')
if 'AsyncBufferedWriter' not in text:
    rx_io_pairs = [
        (
            NL.join([
                '        try:',
                '            wire_bytes = transfer.read_request_body(',
                '                self.rfile, self.headers,',
                '                transfer.EndWatchingFile(raw, expect_little_more, on_progress),',
                '                budget.byte_limit, disk=dest, plan=plan, deadline=deadline)',
                '        except TimeoutError as stall:',
                '            if not deadline.between_chunks:',
                '                raise',
                '            try:',
                '                written = transfer.store_upload(raw, dest, tid, budget)',
                '            except transfer.UploadLimitError:',
                '                raise',
                '            except ValueError:',
                '                raise stall from None',
                "            logging.info('upload %s: %d bytes received, a complete archive '",
                "                         'with no end marker', tid, deadline.transferred)",
                '            return written, False',
                "        logging.info('upload %s: %d bytes received', tid, wire_bytes)",
                '        return transfer.store_upload(raw, dest, tid, budget), True',
            ]),
            NL.join([
                '        sink = transfer.AsyncBufferedWriter(raw)',
                '        try:',
                '            try:',
                '                wire_bytes = transfer.read_request_body(',
                '                    self.rfile, self.headers,',
                '                    transfer.EndWatchingFile(sink, expect_little_more, on_progress),',
                '                    budget.byte_limit, disk=dest, plan=plan, deadline=deadline)',
                '                sink.close()',
                '            except TimeoutError as stall:',
                '                sink.close()',
                '                if not deadline.between_chunks:',
                '                    raise',
                '                try:',
                '                    written = transfer.store_upload(raw, dest, tid, budget)',
                '                except transfer.UploadLimitError:',
                '                    raise',
                '                except ValueError:',
                '                    raise stall from None',
                "                logging.info('upload %s: %d bytes received, a complete archive '",
                "                             'with no end marker', tid, deadline.transferred)",
                '                return written, False',
                '        finally:',
                '            sink.abort()',
                "        logging.info('upload %s: %d bytes received', tid, wire_bytes)",
                '        return transfer.store_upload(raw, dest, tid, budget), True',
            ]),
        ),
        (
            '            with tempfile.TemporaryFile(dir=settings.dest) as raw:',
            '            with tempfile.TemporaryFile(dir=settings.dest, buffering=4 * transfer.MIB) as raw:',
        ),
    ]
    for old, new in rx_io_pairs:
        if text.count(old) != 1:
            sys.exit(f'receiver.py: {old[:60]!r} moved; update patch-engine.py')
        text = text.replace(old, new, 1)
    receiver_path.write_text(text, encoding='utf-8')
    print('receiver.py: 4 MiB temp buffer + AsyncBufferedWriter')

# A Live Photo is a folder in the archive: the folder, the still, the video and
# metadata.plist, plus AppleDouble companions. About 80 of them in a 118-item
# transfer passed upstream's 512 members after the whole upload had arrived (#377).
# The byte and free-disk limits still bound what an upload can write.
_hook('transfer.py', [
    ('MAX_ARCHIVE_MEMBERS = 512' + NL,
     'MAX_ARCHIVE_MEMBERS = 20000  # nekodrop: hundreds of Live Photos at once (#377)' + NL),
], 'MAX_ARCHIVE_MEMBERS = 20000', 'large photo selections')

# iPhones can omit the zero HTTP chunk after a complete DVZip upload. Apply
# the short wait only to the first byte of the next chunk header.
_hook('transfer.py', [
    ('END_MARKER_WAIT_SECONDS = 0.5', 'COMPLETE_CHUNK_WAIT_SECONDS = 0.04\nEND_MARKER_WAIT_SECONDS = 0.5'),
    ('            plain = self._inflater.decompress(data, IO_CHUNK_BYTES)',
     '''            plain = self._inflater.decompress(data, IO_CHUNK_BYTES)
            if self._inflater.unused_data:
                raise ValueError('trailing data in compressed stream')'''),
    ('                self._inflate(bytes(piece))',
     '''                self._inflate(bytes(piece))
                if not self._block_left and not self._inflater.eof:
                    raise ValueError('truncated compressed block')'''),
    ('def _read_chunked(rfile, writer, deadline):',
     'def _read_chunked(rfile, writer, deadline, read_chunk_start):'),
    ('        line = rfile.readline(MAX_CHUNK_LINE_BYTES + 1)\n'
     '        deadline.between_chunks = False',
     '''        first = read_chunk_start(1)
        deadline.between_chunks = False
        line = first if first in (b'', b'\\n') else first + rfile.readline(MAX_CHUNK_LINE_BYTES)'''),
    # An iPhone that has sent its whole body (a plist for /Ask) may close the
    # connection instead of writing the closing zero chunk, and one that ends a
    # chunk with a lone LF leaves the old two-byte read waiting. Both used to
    # answer 400, which the phone showed as a refused transfer (#322).
    ('''        line = first if first in (b'', b'\\n') else first + rfile.readline(MAX_CHUNK_LINE_BYTES)
        deadline.note(len(line))
        if not line or len(line) > MAX_CHUNK_LINE_BYTES or not line.endswith(b'\\n'):
            raise RequestBodyError('invalid or overlong chunk-size line')''',
     '''        if not first:
            # An iPhone that has sent its whole body may close the connection
            # instead of writing the closing zero chunk; those bytes are
            # complete, and refusing them shows the transfer as refused.
            if writer.total:
                logging.info('chunked body ended without its closing chunk after '
                             '%d bytes', writer.total)
                return
            raise RequestBodyError('invalid or overlong chunk-size line')
        line = first if first == b'\\n' else first + rfile.readline(MAX_CHUNK_LINE_BYTES)
        deadline.note(len(line))
        if len(line) > MAX_CHUNK_LINE_BYTES or not line.endswith(b'\\n'):
            raise RequestBodyError('invalid or overlong chunk-size line')'''),
    ('''                trailers += len(line)
                if (not line or len(line) > MAX_CHUNK_LINE_BYTES
                        or trailers > MAX_TRAILER_BYTES):
                    raise RequestBodyError('invalid or overlong chunk trailers')''',
     '''                if not line:
                    return  # closed right after the closing chunk
                trailers += len(line)
                if len(line) > MAX_CHUNK_LINE_BYTES or trailers > MAX_TRAILER_BYTES:
                    raise RequestBodyError('invalid or overlong chunk trailers')'''),
    ('''        ending = rfile.read(2)
        deadline.note(len(ending))
        if ending != b'\\r\\n':
            raise RequestBodyError('chunk data missing CRLF')''',
     '''        # One byte at a time: a sender that ends a chunk with a lone LF must not
        # leave this waiting for a second byte until the idle timeout.
        ending = rfile.read(1)
        deadline.note(len(ending))
        if ending == b'\\r':
            more = rfile.read(1)
            deadline.note(len(more))
            ending += more
        if ending not in (b'\\r\\n', b'\\n'):
            raise RequestBodyError('chunk data missing CRLF')'''),
    ('                      deadline=None):\n    """Stream one framed request body',
     '                      deadline=None, read_chunk_start=None):\n    """Stream one framed request body'),
    ('        _read_chunked(rfile, writer, deadline)\n',
     '        _read_chunked(rfile, writer, deadline, read_chunk_start or rfile.read)\n'),
    ('        return self._block_left == 0 and self._scanner.complete',
     '''        return (self._scanner.complete and not self._held and self._block_left == 0
                and (self._inflater is None or
                     (self._inflater.eof and not self._inflater.unused_data)))'''),
    ('        self._complete = False\n        self._wire = 0',
     '        self._complete = False\n        self.at_stream_end = False\n        self._wire = 0'),
    ('        if not self._complete and self._watcher.feed(data):\n            self._complete = True',
     '''        self.at_stream_end = not self._complete and self._watcher.feed(data)
        if self.at_stream_end:
            self._complete = True'''),
], 'self.at_stream_end =', 'recognize complete DVZip streams between HTTP chunks')

_hook('receiver.py', [
    ('            deadline.idle_seconds = transfer.END_MARKER_WAIT_SECONDS\n'
     '            self.request.settimeout(deadline.idle_seconds)',
     '''            if plan[0] != 'chunked':
                deadline.idle_seconds = transfer.END_MARKER_WAIT_SECONDS
                self.request.settimeout(deadline.idle_seconds)'''),
    ('        sink = transfer.AsyncBufferedWriter(raw)\n        try:',
     '''        sink = transfer.AsyncBufferedWriter(raw)
        watched = transfer.EndWatchingFile(sink, expect_little_more, on_progress)

        def read_chunk_start(size):
            if not watched.at_stream_end:
                return self.rfile.read(size)
            self.request.settimeout(transfer.COMPLETE_CHUNK_WAIT_SECONDS)
            try:
                return self.rfile.read(size)
            finally:
                self.request.settimeout(deadline.idle_seconds)

        try:'''),
    ('                    transfer.EndWatchingFile(sink, expect_little_more, on_progress),\n'
     '                    budget.byte_limit, disk=dest, plan=plan, deadline=deadline)',
     '                    watched, budget.byte_limit, disk=dest, plan=plan, deadline=deadline,\n'
     '                    read_chunk_start=read_chunk_start)'),
], 'def read_chunk_start(size):', 'finish verified uploads with a missing HTTP end marker')

# engine.py: keep the Bluetooth beacon running while receiving.  An Apple
# device's AirDrop list shows only peers whose Bluetooth advertisement it has
# seen; today the beacon starts only while the client looks for receivers
# (sender.Beacon in the looking path), so a PC that is just receiving is
# invisible to iOS 18 / macOS 15 (#51).  Off unless NEKODROP_BLE_STANDBY=1.
_hook('engine.py', [
    (
        '        self.announcer = None' + NL + '        self._said = None' + NL,
        '        self.announcer = None' + NL +
        '        self.beacon = None  # nekodrop: advertised while receiving' + NL +
        '        self._said = None' + NL,
    ),
    (
        "        logging.info('receiving as %s on port %d into %s', self.settings.name," + NL +
        "                     self.settings.port, self.settings.dest)" + NL +
        '        self._say(True)' + NL,
        "        logging.info('receiving as %s on port %d into %s', self.settings.name," + NL +
        "                     self.settings.port, self.settings.dest)" + NL +
        "        if os.environ.get('NEKODROP_BLE_STANDBY') == '1':" + NL +
        '            try:' + NL +
        "                self.beacon = sender.Beacon(standby_pulse=0, role='standby')" + NL +
        '                self.beacon.__enter__()' + NL +
        '            except Exception as error:  # noqa: BLE001' + NL +
        "                logging.warning('standby beacon failed: %s', error)" + NL +
        '                self.beacon = None' + NL +
        '        self._say(True)' + NL,
    ),
    (
        '    def stop(self, reason=None):' + NL + '        if self.announcer:' + NL,
        '    def stop(self, reason=None):' + NL +
        '        if self.beacon:' + NL +
        '            try:' + NL +
        '                self.beacon.__exit__(None, None, None)' + NL +
        '            except Exception:  # noqa: BLE001' + NL +
        '                pass' + NL +
        '            self.beacon = None' + NL +
        '        if self.announcer:' + NL,
    ),
], 'NEKODROP_BLE_STANDBY')

# sender.py + engine.py: keep a peer alive during active bulk sends (so a >20 s
# upload does not falsely expire PEER_SILENCE_SECONDS mid-transfer), and
# schedule one BLE re-pulse after a successful send, giving the receiver time
# to settle before asking it to advertise AirDrop again.
_hook('sender.py', [
    (
        'import subprocess' + NL,
        'import subprocess' + NL + 'import tempfile' + NL + 'import threading' + NL,
    ),
    (
        'class Beacon:' + NL +
        '    """The Bluetooth advertisement that makes Apple devices nearby turn AWDL' + NL +
        '    on and announce AirDrop. Windows PowerShell sends it: it reaches the' + NL +
        '    Bluetooth API with nothing installed."""' + NL +
        '' + NL +
        '    def __init__(self, script=BEACON_SCRIPT):' + NL +
        '        self.script = script' + NL +
        '        self.process = None' + NL +
        '        self.on = False' + NL +
        "        self.said = ''  # why it is off" + NL,
        'class Beacon:' + NL +
        '    """The Bluetooth advertisement that makes Apple devices nearby turn AWDL' + NL +
        '    on and announce AirDrop. Windows PowerShell sends it: it reaches the' + NL +
        '    Bluetooth API with nothing installed."""' + NL +
        '' + NL +
        '    _lock = threading.Lock()' + NL +
        '    _owner = None' + NL +
        '    _refs = 0' + NL +
        '    _looking_refs = 0' + NL +
        '' + NL +
        "    def __init__(self, script=BEACON_SCRIPT, standby_pulse=0, role='looking'):" + NL +
        '        self.script = script' + NL +
        '        self.process = None' + NL +
        '        self.on = False' + NL +
        "        self.said = ''  # why it is off" + NL +
        '        self._pulse_file = None  # nekodrop: BLE re-pulse trigger' + NL +
        '        self._mode_file = None  # nekodrop: looking vs standby mode' + NL +
        '        self._standby_pulse = int(standby_pulse or 0)' + NL +
        '        self._role = role' + NL +
        '        self._proxy = False' + NL,
    ),
    (
        '    def __enter__(self):' + NL +
        "        shell = os.path.join(os.environ.get('SYSTEMROOT', r'C:\\Windows'), 'System32'," + NL +
        "                             'WindowsPowerShell', 'v1.0', 'powershell.exe')" + NL +
        '        try:' + NL +
        "            # A PC that never ran a script of its own refuses script files; this" + NL +
        "            # one is the project's, and the setting holds for this process only." + NL +
        '            self.process = subprocess.Popen(' + NL +
        "                [shell, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass'," + NL +
        "                 '-File', self.script]," + NL +
        '                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,' + NL +
        '                stderr=subprocess.STDOUT, text=True)' + NL +
        '            said = self.process.stdout.readline().strip()' + NL +
        '        except OSError as error:' + NL +
        '            said = str(error)' + NL +
        '        self.on = said == BEACON_READY' + NL +
        "        self.said = '' if self.on else said or 'no answer'" + NL,
        '    def _write_mode(self, mode):' + NL +
        '        if not self._mode_file:' + NL +
        '            return' + NL +
        '        try:' + NL +
        "            with open(self._mode_file, 'w', encoding='ascii') as handle:" + NL +
        "                handle.write(mode + '\\n')" + NL +
        '        except OSError:' + NL +
        '            pass' + NL +
        '' + NL +
        '    def __enter__(self):' + NL +
        '        # Single coordinated WinRT BLE publisher process-wide so repulse() always' + NL +
        '        # produces a genuine 2.5 s silent gap over the air instead of being masked' + NL +
        '        # by a second standby publisher.' + NL +
        '        with Beacon._lock:' + NL +
        '            owner = Beacon._owner' + NL +
        '            alive = (owner is not None and owner.on and' + NL +
        '                     (owner.process is None or owner.process.poll() is None))' + NL +
        '            if alive:' + NL +
        '                Beacon._refs += 1' + NL +
        "                if self._role == 'looking':" + NL +
        '                    Beacon._looking_refs += 1' + NL +
        "                    owner._write_mode('looking')" + NL +
        '                self._proxy = True' + NL +
        '                self.on = owner.on' + NL +
        '                self.said = owner.said' + NL +
        '                self.process = None' + NL +
        '                self._pulse_file = owner._pulse_file' + NL +
        '                self._mode_file = owner._mode_file' + NL +
        '                need_edge = self._role == \'looking\'' + NL +
        '            else:' + NL +
        '                need_edge = False' + NL +
        '                self._start_unlocked()' + NL +
        '        if need_edge:' + NL +
        '            # Looking attached to an already-running standby beacon: force one' + NL +
        '            # clean 2.5 s OFF->ON rising edge so iOS sharingd wakes immediately.' + NL +
        '            if owner.repulse():' + NL +
        "                logging.info('Bluetooth beacon re-pulsed (looking_start)')" + NL +
        '        return self' + NL +
        '' + NL +
        '    def _start_unlocked(self):' + NL +
        "        shell = os.path.join(os.environ.get('SYSTEMROOT', r'C:\\Windows'), 'System32'," + NL +
        "                             'WindowsPowerShell', 'v1.0', 'powershell.exe')" + NL +
        '        try:' + NL +
        "            # A PC that never ran a script of its own refuses script files; this" + NL +
        "            # one is the project's, and the setting holds for this process only." + NL +
        "            self._pulse_file = os.path.join(tempfile.gettempdir(), f'nekodrop-beacon-{os.getpid()}-{id(self)}.pulse')" + NL +
        "            self._mode_file = os.path.join(tempfile.gettempdir(), f'nekodrop-beacon-{os.getpid()}-{id(self)}.mode')" + NL +
        "            self._write_mode('looking' if self._role == 'looking' else 'standby')" + NL +
        '            env = os.environ.copy()' + NL +
        "            env['NEKODROP_BEACON_PULSE'] = self._pulse_file" + NL +
        "            env['NEKODROP_BEACON_MODE'] = self._mode_file" + NL +
        '            if self._standby_pulse > 0:' + NL +
        "                env['NEKODROP_BEACON_STANDBY_S'] = str(self._standby_pulse)" + NL +
        '            else:' + NL +
        "                env.pop('NEKODROP_BEACON_STANDBY_S', None)" + NL +
        '            self.process = subprocess.Popen(' + NL +
        "                [shell, '-NoProfile', '-NonInteractive', '-ExecutionPolicy', 'Bypass'," + NL +
        "                 '-File', self.script]," + NL +
        '                stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,' + NL +
        '                stderr=subprocess.STDOUT, text=True, env=env)' + NL +
        '            said = self.process.stdout.readline().strip()' + NL +
        '        except OSError as error:' + NL +
        '            said = str(error)' + NL +
        '        self.on = said == BEACON_READY' + NL +
        "        self.said = '' if self.on else said or 'no answer'" + NL +
        '        if self.on:' + NL +
        '            Beacon._owner = self' + NL +
        '            Beacon._refs = 1' + NL +
        "            Beacon._looking_refs = 1 if self._role == 'looking' else 0" + NL,
    ),
    (
        '    def __exit__(self, *_):' + NL +
        '        if self.process:' + NL +
        '            self.process.terminate()' + NL +
        '            self.process.wait()' + NL,
        '    def repulse(self):' + NL +
        '        """Signal airdrop-beacon.ps1 to stop for 2.5 s and restart advertising."""' + NL +
        '        if self._proxy:' + NL +
        '            with Beacon._lock:' + NL +
        '                owner = Beacon._owner' + NL +
        '            return owner.repulse() if owner and owner is not self else False' + NL +
        '        if not self.on or not self._pulse_file:' + NL +
        '            return False' + NL +
        '        try:' + NL +
        "            with open(self._pulse_file, 'w', encoding='ascii') as handle:" + NL +
        "                handle.write(f'{time.time():.6f}\\n')" + NL +
        '            return True' + NL +
        '        except OSError:' + NL +
        '            return False' + NL +
        '' + NL +
        '    def _close_owner(self):' + NL +
        '        if self.process:' + NL +
        '            self.process.terminate()' + NL +
        '            self.process.wait()' + NL +
        '            self.process = None' + NL +
        '        for path in (self._pulse_file, self._mode_file):' + NL +
        '            if path:' + NL +
        '                try:' + NL +
        '                    os.unlink(path)' + NL +
        '                except OSError:' + NL +
        '                    pass' + NL +
        '        self._pulse_file = None' + NL +
        '        self._mode_file = None' + NL +
        '' + NL +
        '    def __exit__(self, *_):' + NL +
        '        to_close = None' + NL +
        '        with Beacon._lock:' + NL +
        "            if self._role == 'looking' and Beacon._looking_refs > 0:" + NL +
        '                Beacon._looking_refs -= 1' + NL +
        '            if self._proxy:' + NL +
        '                self._proxy = False' + NL +
        '                if Beacon._refs > 0:' + NL +
        '                    Beacon._refs -= 1' + NL +
        '                if Beacon._owner is not None:' + NL +
        '                    if Beacon._refs == 0:' + NL +
        '                        to_close = Beacon._owner' + NL +
        '                        Beacon._owner = None' + NL +
        '                    elif Beacon._looking_refs == 0:' + NL +
        "                        Beacon._owner._write_mode('standby')" + NL +
        '            elif Beacon._owner is self:' + NL +
        '                if Beacon._refs > 0:' + NL +
        '                    Beacon._refs -= 1' + NL +
        '                if Beacon._refs == 0:' + NL +
        '                    to_close = self' + NL +
        '                    Beacon._owner = None' + NL +
        '                elif Beacon._looking_refs == 0:' + NL +
        "                    self._write_mode('standby')" + NL +
        '            else:' + NL +
        '                to_close = self' + NL +
        '        if to_close is not None:' + NL +
        '            to_close._close_owner()' + NL,
    ),
], 'NEKODROP_BEACON_PULSE')

_hook('engine.py', [
    (
        'FOLLOW_SECONDS = 15  # nekodrop: wait for a receiver that announces itself again' + NL,
        'FOLLOW_SECONDS = 15  # nekodrop: wait for a receiver that announces itself again' + NL +
        'BEACON_REPULSE_COOLDOWN_S = 15.0  # nekodrop: min gap between BLE re-pulses' + NL +
        'POST_SEND_HOLD_S = 8.0  # nekodrop: grace period for the receiver after sending' + NL,
    ),
    (
        '        self._gone_names = {}  # nekodrop: key -> name of receivers that went away' + NL,
        '        self._gone_names = {}  # nekodrop: key -> name of receivers that went away' + NL +
        '        self._beacon = None  # nekodrop: active BLE beacon for re-pulse' + NL +
        '        self._hold_until = {}  # nekodrop: key -> deadline while transfer is active' + NL +
        '        self._last_repulse = 0.0' + NL +
        '        self._post_send_repulse_at = None' + NL,
    ),
    (
        '    def peer(self, key):' + NL +
        '        with self._lock:' + NL +
        '            peer = self._peers.get(key)' + NL +
        '            return peer if peer and peer.name else None' + NL,
        '    def peer(self, key):' + NL +
        '        with self._lock:' + NL +
        '            peer = self._peers.get(key)' + NL +
        '            return peer if peer and peer.name else None' + NL +
        '' + NL +
        '    def keep_alive(self, key, seconds=6.0):' + NL +
        '        if not key:' + NL +
        '            return' + NL +
        '        deadline = time.monotonic() + seconds' + NL +
        '        with self._lock:' + NL +
        '            if deadline > self._hold_until.get(key, 0.0):' + NL +
        '                self._hold_until[key] = deadline' + NL +
        '' + NL +
        '    def release_hold(self, key):' + NL +
        '        with self._lock:' + NL +
        '            self._hold_until.pop(key, None)' + NL +
        '' + NL +
        '    def repulse_beacon(self, reason=None):' + NL +
        '        now = time.monotonic()' + NL +
        '        with self._lock:' + NL +
        '            beacon = self._beacon' + NL +
        '            if not beacon or not beacon.on:' + NL +
        '                return False' + NL +
        "            if reason == 'post_send':" + NL +
        '                self._post_send_repulse_at = now + POST_SEND_HOLD_S' + NL +
        '                return False' + NL +
        '            if reason is None and (self._post_send_repulse_at is None or now < self._post_send_repulse_at):' + NL +
        '                return False' + NL +
        '            if now - self._last_repulse < BEACON_REPULSE_COOLDOWN_S:' + NL +
        '                return False' + NL +
        '            if reason is None:' + NL +
        "                reason = 'post_send'" + NL +
        '                self._post_send_repulse_at = None' + NL +
        '            self._last_repulse = now' + NL +
        '        if beacon.repulse():' + NL +
        "            logging.info('Bluetooth beacon re-pulsed (%s)', reason)" + NL +
        '            return True' + NL +
        '        return False' + NL,
    ),
    (
        '            with sender.Beacon() as beacon:' + NL +
        "                self.events.say('looking', on=True, beacon=beacon.on, why=beacon.said)" + NL +
        '                while not stop.is_set():' + NL +
        '                    browser.poll()' + NL +
        '                    self._reconcile(browser.instances.devices(PEER_SILENCE_SECONDS),' + NL +
        '                                    scope, stop)' + NL,
        '            with sender.Beacon() as beacon:' + NL +
        '                with self._lock:' + NL +
        '                    self._beacon = beacon' + NL +
        '                try:' + NL +
        "                    self.events.say('looking', on=True, beacon=beacon.on, why=beacon.said)" + NL +
        '                    while not stop.is_set():' + NL +
        '                        browser.poll()' + NL +
        '                        self._reconcile(browser.instances.devices(PEER_SILENCE_SECONDS),' + NL +
        '                                        scope, stop)' + NL +
        '                        if not stop.is_set():' + NL +
        '                            self.repulse_beacon()' + NL +
        '                finally:' + NL +
        '                    with self._lock:' + NL +
        '                        self._beacon = None' + NL +
        '                        self._post_send_repulse_at = None' + NL,
    ),
    (
        '    def _reconcile(self, located, scope, stop):' + NL +
        '        now = time.monotonic()' + NL +
        '        gone, probes = [], []' + NL +
        '        with self._lock:' + NL,
        '    def _reconcile(self, located, scope, stop):' + NL +
        '        now = time.monotonic()' + NL +
        '        gone, probes = [], []' + NL +
        '        with self._lock:' + NL +
        '            held = [k for k, t in list(self._hold_until.items()) if now < t]' + NL +
        '            for k in [k for k, t in list(self._hold_until.items()) if now >= t]:' + NL +
        '                self._hold_until.pop(k, None)' + NL +
        '            if held:' + NL +
        '                located = {**located, **{k: (self._peers[k].address, self._peers[k].port) for k in held if k in self._peers and k not in located}}' + NL,
    ),
    (
        "        except sender.Unreachable as error:" + NL +
        "            logging.info('a receiver at %s does not answer yet: %s', peer.address, error)" + NL +
        '            found = False' + NL,
        "        except sender.Unreachable as error:" + NL +
        "            logging.info('a receiver at %s does not answer yet: %s', peer.address, error)" + NL +
        '            found = False' + NL +
        "            if not stop.is_set() and ('10061' in str(error) or 'refused' in str(error).lower()):" + NL +
        "                self.repulse_beacon('refused')" + NL,
    ),
    (
        '    def progress(self, done):' + NL +
        '        now = time.monotonic()' + NL +
        '        if now - self._said >= PROGRESS_GAP_SECONDS:' + NL +
        '            self._said = now' + NL +
        "            self.state('sending', done=min(done, self.total))" + NL,
        '    def progress(self, done):' + NL +
        "        keep = getattr(self, 'keep_alive', None)" + NL +
        '        if keep:' + NL +
        '            keep()' + NL +
        '        now = time.monotonic()' + NL +
        '        if now - self._said >= PROGRESS_GAP_SECONDS:' + NL +
        '            self._said = now' + NL +
        "            self.state('sending', done=min(done, self.total))" + NL,
    ),
    (
        '            self._watches[key] = watch' + NL +
        '        threading.Thread(target=self._run, args=(watch, peer, files, scope),' + NL,
        '            self._watches[key] = watch' + NL +
        '        watch.keep_alive = lambda: self.looking.keep_alive(peer_key, 6.0)' + NL +
        '        threading.Thread(target=self._run, args=(watch, peer, files, scope),' + NL,
    ),
    (
        "        watch.state('asking')" + NL +
        '        try:' + NL +
        '            if peer is None:' + NL +
        '                peer = self.looking.find(watch.peer_key, FOLLOW_SECONDS)' + NL +
        '                if peer is None:' + NL +
        "                    watch.state('failed', reason='gone')" + NL +
        '                    return' + NL +
        '            try:' + NL +
        '                outcome = sender.deliver(peer.address, peer.port, scope, self.context,' + NL +
        '                                         self.settings.name, files, watch)' + NL +
        '            except (ConnectionRefusedError, TimeoutError):' + NL +
        '                # Refused or silent before answering: the receiver may be' + NL +
        '                # announcing itself again on another port.' + NL +
        '                if watch.reached or watch.cancelled:' + NL +
        '                    raise' + NL +
        '                fresh = self.looking.find(watch.peer_key, FOLLOW_SECONDS)' + NL +
        '                if fresh is None or (fresh.address, fresh.port) == (peer.address, peer.port):' + NL +
        '                    raise' + NL +
        "                logging.info('receiver came back on port %d; sending again', fresh.port)" + NL +
        '                peer = fresh' + NL +
        '                outcome = sender.deliver(peer.address, peer.port, scope, self.context,' + NL +
        '                                         self.settings.name, files, watch)' + NL +
        '            watch.state(outcome, done=watch.total if outcome == sender.SENT else None)' + NL +
        '        except TimeoutError:' + NL +
        "            watch.state('failed', reason='stalled' if watch.was_accepted else 'no_answer')" + NL +
        '        except (OSError, http.client.HTTPException, ValueError) as error:' + NL +
        '            if watch.cancelled:' + NL +
        "                watch.state('cancelled')" + NL +
        '            else:' + NL +
        "                watch.state('failed', reason='broken' if watch.reached else 'unreachable'," + NL +
        '                            detail=str(error) or type(error).__name__)' + NL +
        '        finally:' + NL +
        '            with self._lock:' + NL +
        '                del self._watches[watch.key]' + NL,
        '        self.looking.keep_alive(watch.peer_key, 15.0)' + NL +
        "        watch.state('asking')" + NL +
        '        sent_ok = False' + NL +
        '        try:' + NL +
        '            if peer is None:' + NL +
        '                peer = self.looking.find(watch.peer_key, FOLLOW_SECONDS)' + NL +
        '                if peer is None:' + NL +
        "                    watch.state('failed', reason='gone')" + NL +
        '                    return' + NL +
        '            # iOS sharingd closes TCP port 8770 right after a transfer finishes' + NL +
        '            # until a fresh BLE rising edge wakes it (6-8 s), and for ~1-2 s' + NL +
        '            # right after waking it may accept TLS then close before answering' + NL +
        '            # /Ask (RemoteDisconnected / ConnectionResetError). Retry pre-/Ask' + NL +
        '            # failures for up to 12 s (checking for a new port too).' + NL +
        '            retry_deadline = time.monotonic() + 12.0' + NL +
        '            ask_drops = 0' + NL +
        '            while True:' + NL +
        '                try:' + NL +
        '                    outcome = sender.deliver(peer.address, peer.port, scope, self.context,' + NL +
        '                                             self.settings.name, files, watch)' + NL +
        '                    break' + NL +
        '                except (ConnectionRefusedError, TimeoutError,' + NL +
        '                        http.client.RemoteDisconnected, ConnectionResetError) as error:' + NL +
        '                    if watch.cancelled or watch.was_accepted:' + NL +
        '                        raise' + NL +
        '                    is_ask_drop = isinstance(error, (http.client.RemoteDisconnected,' + NL +
        '                                                     ConnectionResetError))' + NL +
        '                    if not is_ask_drop and watch.reached:' + NL +
        '                        raise' + NL +
        '                    if is_ask_drop and ask_drops < 3 and time.monotonic() < retry_deadline:' + NL +
        '                        ask_drops += 1' + NL +
        "                        logging.info('receiver closed connection before /Ask response (%s); '" + NL +
        "                                     'retrying (%d/3)', error or type(error).__name__, ask_drops)" + NL +
        "                        self.looking.repulse_beacon('send_refused')" + NL +
        '                        self.looking.keep_alive(watch.peer_key, 6.0)' + NL +
        '                        watch._connection = None' + NL +
        '                        time.sleep(1.5)' + NL +
        '                        if watch.cancelled:' + NL +
        '                            raise' + NL +
        '                        fresh = self.looking.peer(watch.peer_key)' + NL +
        '                        if fresh is not None:' + NL +
        '                            peer = fresh' + NL +
        '                        continue' + NL +
        '                    is_refused = isinstance(error, ConnectionRefusedError)' + NL +
        '                    if is_refused and time.monotonic() < retry_deadline:' + NL +
        "                        self.looking.repulse_beacon('send_refused')" + NL +
        '                        self.looking.keep_alive(watch.peer_key, 6.0)' + NL +
        '                        time.sleep(1.5)' + NL +
        '                        if watch.cancelled:' + NL +
        '                            raise' + NL +
        '                        fresh = self.looking.peer(watch.peer_key)' + NL +
        '                        if fresh is not None:' + NL +
        '                            peer = fresh' + NL +
        '                        continue' + NL +
        '                    if is_ask_drop:' + NL +
        '                        raise' + NL +
        '                    fresh = self.looking.find(watch.peer_key, FOLLOW_SECONDS)' + NL +
        '                    if fresh is None or (fresh.address, fresh.port) == (peer.address, peer.port):' + NL +
        '                        raise' + NL +
        "                    logging.info('receiver came back on port %d; sending again', fresh.port)" + NL +
        '                    peer = fresh' + NL +
        '                    outcome = sender.deliver(peer.address, peer.port, scope, self.context,' + NL +
        '                                             self.settings.name, files, watch)' + NL +
        '                    break' + NL +
        '            watch.state(outcome, done=watch.total if outcome == sender.SENT else None)' + NL +
        '            sent_ok = outcome == sender.SENT' + NL +
        '            if sent_ok:' + NL +
        "                self.looking.repulse_beacon('post_send')" + NL +
        '        except TimeoutError:' + NL +
        "            watch.state('failed', reason='stalled' if watch.was_accepted else 'no_answer')" + NL +
        '        except (OSError, http.client.HTTPException, ValueError) as error:' + NL +
        '            if watch.cancelled:' + NL +
        "                watch.state('cancelled')" + NL +
        '            else:' + NL +
        "                watch.state('failed', reason='broken' if watch.reached else 'unreachable'," + NL +
        '                            detail=str(error) or type(error).__name__)' + NL +
        '        finally:' + NL +
        '            if sent_ok:' + NL +
        '                self.looking.keep_alive(watch.peer_key, POST_SEND_HOLD_S)' + NL +
        '            else:' + NL +
        '                self.looking.release_hold(watch.peer_key)' + NL +
        '            with self._lock:' + NL +
        '                del self._watches[watch.key]' + NL,
    ),
], 'BEACON_REPULSE_COOLDOWN_S')

# Receive-side cancellation: allow {"do": "cancel", "id": "rN"} to abort an
# in-progress AirDrop /Upload immediately (closing the socket, discarding temp
# files, and reporting lost with reason='cancelled' instead of storing partial data).
_hook('engine.py', [
    (
        '        self.uploading = False' + NL +
        '        self.said = 0.0' + NL,
        '        self.uploading = False' + NL +
        '        self.said = 0.0' + NL +
        '        self.cancelled = False' + NL +
        '        self._abort = None' + NL,
    ),
    (
        '        self._waiting = {}' + NL +
        "        self._keys = (f'r{number}' for number in itertools.count(1))" + NL,
        '        self._waiting = {}' + NL +
        '        self._active = {}' + NL +
        "        self._keys = (f'r{number}' for number in itertools.count(1))" + NL,
    ),
    (
        '        accepted.uploading = True' + NL +
        '        accepted.total = total or accepted.total' + NL +
        '        accepted.folder = self.settings.dest' + NL +
        "        self.events.say('incoming', id=accepted.key, done=0, total=accepted.total)" + NL +
        '        return accepted' + NL,
        '        with self._lock:' + NL +
        '            if accepted.cancelled:' + NL +
        '                return None' + NL +
        '            accepted.uploading = True' + NL +
        '            self._active[accepted.key] = accepted' + NL +
        '        accepted.total = total or accepted.total' + NL +
        '        accepted.folder = self.settings.dest' + NL +
        "        self.events.say('incoming', id=accepted.key, done=0, total=accepted.total)" + NL +
        '        return accepted' + NL,
    ),
    (
        '    def stored(self, token, names):' + NL +
        "        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest," + NL +
        '                        names=names, live=transfer.live_photos(names))' + NL +
        NL +
        '    def upload_failed(self, token, reason):' + NL +
        "        self.events.say('lost', id=token.key, reason=reason)" + NL,
        '    def bind_abort(self, token, fn):' + NL +
        '        with self._lock:' + NL +
        '            token._abort = fn' + NL +
        '            cancelled = token.cancelled' + NL +
        '        if cancelled and fn:' + NL +
        '            try:' + NL +
        '                fn()' + NL +
        '            except OSError:' + NL +
        '                pass' + NL +
        NL +
        '    def cancel(self, key):' + NL +
        '        if self.answer(key, False):' + NL +
        '            return True' + NL +
        '        with self._lock:' + NL +
        '            token = self._active.get(key)' + NL +
        '            if token is None:' + NL +
        '                return False' + NL +
        '            token.cancelled = True' + NL +
        '            fn = token._abort' + NL +
        '        if fn:' + NL +
        '            try:' + NL +
        '                fn()' + NL +
        '            except OSError:' + NL +
        '                pass' + NL +
        '        return True' + NL +
        NL +
        '    def stored(self, token, names):' + NL +
        '        with self._lock:' + NL +
        '            self._active.pop(token.key, None)' + NL +
        '            token._abort = None' + NL +
        "        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest," + NL +
        '                        names=names, live=transfer.live_photos(names))' + NL +
        NL +
        '    def upload_failed(self, token, reason):' + NL +
        '        with self._lock:' + NL +
        '            self._active.pop(token.key, None)' + NL +
        '            token._abort = None' + NL +
        "        self.events.say('lost', id=token.key, reason=reason)" + NL,
    ),
    (
        "        elif do == 'cancel':" + NL +
        "            self.sending.cancel(str(command.get('id')))" + NL,
        "        elif do == 'cancel':" + NL +
        "            cancel_id = str(command.get('id'))" + NL +
        '            self.sending.cancel(cancel_id)' + NL +
        '            self.incoming.cancel(cancel_id)' + NL,
    ),
], 'def bind_abort(', 'AirDrop receive-side cancellation')

_hook('receiver.py', [
    (
        '        deadline = transfer.ReadDeadline()' + NL +
        '        plan = None' + NL +
        '        refused = None' + NL,
        '        def _abort_upload():' + NL +
        '            try:' + NL +
        '                self.request.shutdown(socket.SHUT_RDWR)' + NL +
        '            except OSError:' + NL +
        '                pass' + NL +
        '            try:' + NL +
        '                self.request.close()' + NL +
        '            except OSError:' + NL +
        '                pass' + NL +
        "        bind_abort = getattr(watcher, 'bind_abort', None)" + NL +
        '        if bind_abort:' + NL +
        '            bind_abort(token, _abort_upload)' + NL +
        '        deadline = transfer.ReadDeadline()' + NL +
        '        plan = None' + NL +
        '        refused = None' + NL,
    ),
    (
        '        finally:' + NL +
        '            transfer.UPLOAD_SLOTS.release()' + NL +
        '            self.request.settimeout(transfer.READ_IDLE_TIMEOUT_SECONDS)' + NL +
        '        if refused:' + NL +
        '            watcher.upload_failed(token, refused[1])' + NL +
        '            self.reject(*refused)' + NL +
        '            return' + NL,
        '        finally:' + NL +
        '            if bind_abort:' + NL +
        '                bind_abort(token, None)' + NL +
        '            transfer.UPLOAD_SLOTS.release()' + NL +
        "            if not getattr(token, 'cancelled', False):" + NL +
        '                try:' + NL +
        '                    self.request.settimeout(transfer.READ_IDLE_TIMEOUT_SECONDS)' + NL +
        '                except OSError:' + NL +
        '                    pass' + NL +
        "        if getattr(token, 'cancelled', False):" + NL +
        "            logging.info('upload %s: cancelled locally', tid)" + NL +
        "            watcher.upload_failed(token, 'cancelled')" + NL +
        '            self.close_connection = True' + NL +
        '            return' + NL +
        '        if refused:' + NL +
        '            watcher.upload_failed(token, refused[1])' + NL +
        '            self.reject(*refused)' + NL +
        '            return' + NL,
    ),
], 'def _abort_upload(', 'AirDrop receive-side cancellation')


# Sender address on transfer events: an ask may arrive before mDNS has listed
# the same phone.  The client then had only the display name to match by, so
# two devices with one name could merge, and an ask plus its later peer row
# showed the same device twice.  The HTTP handler already knows the sender's
# IPv6 address; carry it (and the peer id it doubles as for AirDrop) on asked,
# answered, incoming, stored and lost, and on peer.  Extra fields are ignored
# by older clients, and the wire commands are unchanged.
_hook('receiver.py', [
    (
        '    def upload_started(self, accepted, tid, total):' + NL,
        '    def upload_started(self, accepted, tid, total, address=None):' + NL,
    ),
    (
        '        token = watcher.upload_started(self.accepted, tid, announced_bytes(self.headers))' + NL,
        '        token = watcher.upload_started(self.accepted, tid, announced_bytes(self.headers),' + NL +
        '                                       self.client_address[0])' + NL,
    ),
], 'upload_started(self, accepted, tid, total, address=None)', 'sender address on upload events')

_hook('engine.py', [
    (
        '        self.key = key' + NL +
        '        self.total = total' + NL +
        '        self.folder = None' + NL,
        '        self.key = key' + NL +
        '        self.total = total' + NL +
        '        self.address = None' + NL +
        '        self.folder = None' + NL,
    ),
    (
        "    def _open(self, sender_name, model, files, links, waits, urls=None, contact=False, icon=''):" + NL,
        "    def _open(self, sender_name, model, files, links, waits, urls=None, contact=False, icon=''," + NL +
        '              address=None):' + NL,
    ),
    (
        "        self.events.say('asked', id=key, sender=sender_name, model=model, files=files," + NL +
        '                        links=links, urls=urls or [], contact=contact, icon=icon, total=total, waits=waits)' + NL +
        '        return Accepted(key, total)' + NL,
        "        self.events.say('asked', id=key, sender=sender_name, model=model, files=files," + NL +
        '                        links=links, urls=urls or [], contact=contact, icon=icon, total=total, waits=waits,' + NL +
        '                        peer=address, address=address)' + NL +
        '        accepted = Accepted(key, total)' + NL +
        '        accepted.address = address' + NL +
        '        return accepted' + NL,
    ),
    (
        "        accepted = self._open(ask.get('SenderComputerName'), ask.get('SenderModelName')," + NL +
        '                              announced_files(ask), links, waits, urls=urls, contact=contact, icon=icon)' + NL,
        "        accepted = self._open(ask.get('SenderComputerName'), ask.get('SenderModelName')," + NL +
        '                              announced_files(ask), links, waits, urls=urls, contact=contact, icon=icon,' + NL +
        '                              address=address)' + NL,
    ),
    (
        '        self.events.say(\'answered\', id=accepted.key, how=how)' + NL,
        '        self.events.say(\'answered\', id=accepted.key, how=how,' + NL +
        '                        peer=accepted.address, address=accepted.address)' + NL,
    ),
    (
        "            self.events.say('lost', id=accepted.key, reason='nothing arrived')" + NL,
        "            self.events.say('lost', id=accepted.key, reason='nothing arrived'," + NL +
        '                            peer=accepted.address, address=accepted.address)' + NL,
    ),
    (
        '    def upload_started(self, accepted, tid, total):' + NL,
        '    def upload_started(self, accepted, tid, total, address=None):' + NL,
    ),
    (
        '            accepted = self._open(None, None, [], 0, False)' + NL,
        '            accepted = self._open(None, None, [], 0, False, address=address)' + NL,
    ),
    (
        '            self.events.say(\'answered\', id=accepted.key, how=\'accepted\')' + NL,
        '            self.events.say(\'answered\', id=accepted.key, how=\'accepted\',' + NL +
        '                            peer=accepted.address, address=accepted.address)' + NL,
    ),
    (
        '        accepted.total = total or accepted.total' + NL +
        '        accepted.folder = self.settings.dest' + NL +
        "        self.events.say('incoming', id=accepted.key, done=0, total=accepted.total)" + NL,
        '        accepted.total = total or accepted.total' + NL +
        '        accepted.folder = self.settings.dest' + NL +
        '        if accepted.address is None:' + NL +
        '            accepted.address = address' + NL +
        "        self.events.say('incoming', id=accepted.key, done=0, total=accepted.total," + NL +
        '                        peer=accepted.address, address=accepted.address)' + NL,
    ),
    (
        "        self.events.say('incoming', id=token.key, done=shown, total=token.total)" + NL,
        "        self.events.say('incoming', id=token.key, done=shown, total=token.total," + NL +
        '                        peer=token.address, address=token.address)' + NL,
    ),
    (
        "        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest," + NL +
        '                        names=names, live=transfer.live_photos(names))' + NL,
        "        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest," + NL +
        '                        names=names, live=transfer.live_photos(names),' + NL +
        '                        peer=token.address, address=token.address)' + NL,
    ),
    (
        "        self.events.say('lost', id=token.key, reason=reason)" + NL,
        "        self.events.say('lost', id=token.key, reason=reason," + NL +
        '                        peer=token.address, address=token.address)' + NL,
    ),
    (
        "            self.events.say('peer', id=key, name=peer.name, model=peer.model)" + NL,
        "            self.events.say('peer', id=key, name=peer.name, model=peer.model," + NL +
        '                            address=peer.address)' + NL,
    ),
], 'peer=accepted.address', 'sender address on transfer events')


# Native AirDrop URL sending: send http(s) URLs in POST /Ask with
# TransferType={'links': {}} and Items=[...], completing on HTTP 200 with no
# POST /Upload (matching Apple AirDrop Safari/browser share behavior).
_hook('sender.py', [
    (
        'def outgoing(paths):' + NL,
        'def outgoing_urls(urls):' + NL +
        '    """Validate http(s) URLs to send natively via AirDrop /Ask Items."""' + NL +
        '    cleaned = [str(u).strip() for u in urls if str(u).strip()]' + NL +
        '    if not cleaned:' + NL +
        "        raise Unsendable('not_a_link', 'no URL to send')" + NL +
        '    for url in cleaned:' + NL +
        '        if not transfer.is_web_link(url):' + NL +
        "            raise Unsendable('not_a_link', f'{url} is not a web URL')" + NL +
        '    return cleaned' + NL +
        NL +
        NL +
        'def link_ask_body(sender_name, urls, transfer_id):' + NL +
        '    """The /Ask plist for native web links (no /Upload follows)."""' + NL +
        '    return {' + NL +
        "        'TransferID': {'id': transfer_id}," + NL +
        "        'TransferType': {'links': {}}," + NL +
        "        'SenderID': secrets.token_hex(6)," + NL +
        "        'BundleID': 'com.apple.mobilesafari'," + NL +
        "        'SenderComputerName': sender_name," + NL +
        "        'SenderModelName': DEFAULT_MODEL," + NL +
        '        **nekodrop_identity.sender_extra(),' + NL +
        "        'Items': list(urls)," + NL +
        "        'Files': []," + NL +
        "        'ConvertMediaFormats': False," + NL +
        '    }' + NL +
        NL +
        NL +
        'def outgoing(paths):' + NL,
    ),
    (
        'def send(address, port, scope, context, sender_name, files):' + NL,
        'def deliver_urls(address, port, scope, context, sender_name, urls, watch=None):' + NL +
        '    """Ask the receiver to accept native web link(s); AirDrop completes on' + NL +
        '    /Ask HTTP 200 with no /Upload. Returns SENT or DECLINED."""' + NL +
        '    watch = watch or Watch()' + NL +
        '    connection = Connection(address, port, scope, context, ASK_SECONDS)' + NL +
        '    try:' + NL +
        '        transfer_id = str(uuid.uuid4()).upper()' + NL +
        '        connection.connect()' + NL +
        '        watch.connected(connection)' + NL +
        "        status, answer = post_plist(connection, '/Ask'," + NL +
        '                                    link_ask_body(sender_name, urls, transfer_id))' + NL +
        "        logging.debug('answer to the link ask: status %d, %s', status, outline(answer))" + NL +
        '        if status != 200:' + NL +
        "            logging.warning('link declined (status %d)', status)" + NL +
        '            return DECLINED' + NL +
        "        logging.info('link accepted (%d url(s))', len(urls))" + NL +
        '        watch.accepted(0)' + NL +
        '        return SENT' + NL +
        '    finally:' + NL +
        '        connection.close()' + NL +
        NL +
        NL +
        'def send(address, port, scope, context, sender_name, files):' + NL,
    ),
], 'def deliver_urls(', 'native AirDrop URL sending')

_hook('engine.py', [
    (
        '    def start(self, key, peer_key, paths, scope):' + NL,
        '    def start(self, key, peer_key, paths, scope, urls=None):' + NL,
    ),
    (
        '        try:' + NL +
        '            files = sender.outgoing(paths)' + NL +
        '        except sender.Unsendable as error:' + NL +
        '            failed(error.kind, str(error))' + NL +
        '            return' + NL +
        '        except OSError as error:' + NL +
        "            failed('unreadable', str(error))" + NL +
        '            return' + NL +
        '        watch = SendWatch(self.events, key, sender.archive_bytes(files))' + NL,
        '        try:' + NL +
        '            valid_urls = sender.outgoing_urls(urls) if urls else None' + NL +
        '            files = [] if valid_urls else sender.outgoing(paths)' + NL +
        '        except sender.Unsendable as error:' + NL +
        '            failed(error.kind, str(error))' + NL +
        '            return' + NL +
        '        except OSError as error:' + NL +
        "            failed('unreadable', str(error))" + NL +
        '            return' + NL +
        '        watch = SendWatch(self.events, key, 0 if valid_urls else sender.archive_bytes(files))' + NL,
    ),
    (
        '        threading.Thread(target=self._run, args=(watch, peer, files, scope),' + NL,
        '        threading.Thread(target=self._run, args=(watch, peer, files, scope, valid_urls),' + NL,
    ),
    (
        '    def _run(self, watch, peer, files, scope):' + NL,
        '    def _run(self, watch, peer, files, scope, urls=None):' + NL,
    ),
    (
        '            while True:' + NL +
        '                try:' + NL +
        '                    outcome = sender.deliver(peer.address, peer.port, scope, self.context,' + NL +
        '                                             self.settings.name, files, watch)' + NL +
        '                    break' + NL,
        '            def deliver_once(target):' + NL +
        '                if urls:' + NL +
        '                    return sender.deliver_urls(target.address, target.port, scope, self.context,' + NL +
        '                                               self.settings.name, urls, watch)' + NL +
        '                return sender.deliver(target.address, target.port, scope, self.context,' + NL +
        '                                      self.settings.name, files, watch)' + NL +
        '            while True:' + NL +
        '                try:' + NL +
        '                    outcome = deliver_once(peer)' + NL +
        '                    break' + NL,
    ),
    (
        "                    logging.info('receiver came back on port %d; sending again', fresh.port)" + NL +
        '                    peer = fresh' + NL +
        '                    outcome = sender.deliver(peer.address, peer.port, scope, self.context,' + NL +
        '                                             self.settings.name, files, watch)' + NL +
        '                    break' + NL,
        "                    logging.info('receiver came back on port %d; sending again', fresh.port)" + NL +
        '                    peer = fresh' + NL +
        '                    outcome = deliver_once(peer)' + NL +
        '                    break' + NL,
    ),
    (
        "        elif do == 'send':" + NL +
        "            self.sending.start(str(command.get('id')), command.get('peer')," + NL +
        "                               [str(path) for path in command.get('files') or []], self.scope)" + NL,
        "        elif do == 'send':" + NL +
        "            urls = [str(u) for u in command.get('urls') or []]" + NL +
        "            self.sending.start(str(command.get('id')), command.get('peer')," + NL +
        "                               [str(path) for path in command.get('files') or []]," + NL +
        '                               self.scope, urls=urls or None)' + NL,
    ),
], 'sender.deliver_urls(', 'native AirDrop URL sending')


# Pause the looking beacon while a file is being received (#393).  Wi-Fi and
# Bluetooth share one radio on combo cards, so with the window open the beacon
# cost an MT7922 three quarters of its receive speed.  Short receives leave it
# alone (every restart is a wake edge for nearby iPhones), and a send keeps it
# on, because the phone it is sending to may still have to be woken.
_hook('sender.py', [
    (
        '    def _close_owner(self):' + NL,
        '    def hold(self, on):' + NL +
        '        """Pause (or resume) advertising; airdrop-beacon.ps1 watches the file."""' + NL +
        '        path = self._pulse_file' + NL +
        '        if not self.on or not path:' + NL +
        '            return False' + NL +
        '        try:' + NL +
        '            if on:' + NL +
        "                with open(path + '.hold', 'w', encoding='ascii'):" + NL +
        '                    pass' + NL +
        "            elif os.path.exists(path + '.hold'):" + NL +
        "                os.unlink(path + '.hold')" + NL +
        '            return True' + NL +
        '        except OSError:' + NL +
        '            return False' + NL +
        '' + NL +
        '    def _close_owner(self):' + NL,
    ),
    (
        '        for path in (self._pulse_file, self._mode_file):' + NL,
        "        hold_file = self._pulse_file + '.hold' if self._pulse_file else None" + NL +
        '        for path in (self._pulse_file, self._mode_file, hold_file):' + NL,
    ),
], 'def hold(self, on)', 'beacon pause while receiving')

_hook('engine.py', [
    (
        'POST_SEND_HOLD_S = 8.0  # nekodrop: grace period for the receiver after sending' + NL,
        'POST_SEND_HOLD_S = 8.0  # nekodrop: grace period for the receiver after sending' + NL +
        'BEACON_YIELD_AFTER_S = 3.0  # nekodrop: a receive this long pauses the beacon' + NL +
        'BEACON_RESUME_AFTER_S = 5.0  # nekodrop: quiet time before it comes back' + NL,
    ),
    (
        '        self._active = {}' + NL,
        '        self._active = {}' + NL +
        '        self._receiving_since = None  # nekodrop: start of the current run of receives' + NL,
    ),
    (
        '            self._active[accepted.key] = accepted' + NL,
        '            if not self._active:' + NL +
        '                self._receiving_since = time.monotonic()' + NL +
        '            self._active[accepted.key] = accepted' + NL,
    ),
    (
        '    def bind_abort(self, token, fn):' + NL,
        '    def receiving_for(self):' + NL +
        '        """Seconds since files started coming in, or None when none are."""' + NL +
        '        with self._lock:' + NL +
        '            if not self._active or self._receiving_since is None:' + NL +
        '                return None' + NL +
        '            return time.monotonic() - self._receiving_since' + NL +
        '' + NL +
        '    def bind_abort(self, token, fn):' + NL,
    ),
    (
        '        self._post_send_repulse_at = None' + NL +
        '' + NL +
        '    def peer(self, key):' + NL,
        '        self._post_send_repulse_at = None' + NL +
        '        self.receiving_for = lambda: None  # nekodrop: set by Engine' + NL +
        '        self._beacon_held = False' + NL +
        '        self._last_receiving = 0.0' + NL +
        '' + NL +
        '    def yield_beacon(self):' + NL +
        '        now = time.monotonic()' + NL +
        '        since = self.receiving_for()' + NL +
        '        with self._lock:' + NL +
        '            beacon = self._beacon' + NL +
        '            sending = any(now < t for t in self._hold_until.values())' + NL +
        '            if since is not None:' + NL +
        '                self._last_receiving = now' + NL +
        '            held = self._beacon_held' + NL +
        '            if sending:' + NL +
        '                want = False' + NL +
        '            elif held:' + NL +
        '                want = now - self._last_receiving < BEACON_RESUME_AFTER_S' + NL +
        '            else:' + NL +
        '                want = since is not None and since >= BEACON_YIELD_AFTER_S' + NL +
        '            if not beacon or want == held:' + NL +
        '                return' + NL +
        '        if beacon.hold(want):' + NL +
        '            with self._lock:' + NL +
        '                self._beacon_held = want' + NL +
        "            logging.info('Bluetooth beacon %s', 'paused while receiving' if want else 'resumed')" + NL +
        '' + NL +
        '    def peer(self, key):' + NL,
    ),
    (
        '            if now - self._last_repulse < BEACON_REPULSE_COOLDOWN_S:' + NL,
        '            if self._beacon_held or now - self._last_repulse < BEACON_REPULSE_COOLDOWN_S:' + NL,
    ),
    (
        '                        if not stop.is_set():' + NL +
        '                            self.repulse_beacon()' + NL +
        '                finally:' + NL +
        '                    with self._lock:' + NL +
        '                        self._beacon = None' + NL,
        '                        if not stop.is_set():' + NL +
        '                            self.yield_beacon()' + NL +
        '                            self.repulse_beacon()' + NL +
        '                finally:' + NL +
        '                    if self._beacon_held:' + NL +
        '                        beacon.hold(False)  # a standby beacon may outlive this one' + NL +
        '                    with self._lock:' + NL +
        '                        self._beacon_held = False' + NL +
        '                        self._beacon = None' + NL,
    ),
    (
        '        self.sending = Sending(events, self.settings, self.looking, self.looking.context)' + NL,
        '        self.looking.receiving_for = self.incoming.receiving_for' + NL +
        '        self.sending = Sending(events, self.settings, self.looking, self.looking.context)' + NL,
    ),
], 'def yield_beacon(', 'beacon pause while receiving')

# Preserve original file timestamps from CPIO headers and AppleDouble companions.
_hook('cpio.py', [
    (
        'def _new_ascii_fields(rest):' + NL +
        '    fields = [_number(rest[i:i + 8], 16) for i in range(0, 104, 8)]' + NL +
        '    return fields[1], fields[11], fields[6]' + NL,
        'def _portable_mtime(rest):' + NL +
        '    return _number(rest[42:53], 8)' + NL +
        NL +
        NL +
        'def _new_ascii_fields(rest):' + NL +
        '    fields = [_number(rest[i:i + 8], 16) for i in range(0, 104, 8)]' + NL +
        '    return fields[1], fields[11], fields[6]' + NL +
        NL +
        NL +
        'def _new_ascii_mtime(rest):' + NL +
        '    return _number(rest[40:48], 16)' + NL,
    ),
    (
        'class _Format:' + NL +
        '    def __init__(self, rest_bytes, fields, alignment):' + NL +
        '        self.rest_bytes = rest_bytes' + NL +
        '        self.header_bytes = MAGIC_BYTES + rest_bytes' + NL +
        '        self.fields = fields' + NL +
        '        self.alignment = alignment' + NL,
        'class _Format:' + NL +
        '    def __init__(self, rest_bytes, fields, alignment, mtime=None):' + NL +
        '        self.rest_bytes = rest_bytes' + NL +
        '        self.header_bytes = MAGIC_BYTES + rest_bytes' + NL +
        '        self.fields = fields' + NL +
        '        self.alignment = alignment' + NL +
        '        self.mtime = mtime or (lambda _rest: 0)' + NL,
    ),
    (
        "FORMATS = {b'070707': _Format(70, _portable_fields, 1)," + NL +
        "           b'070701': _Format(104, _new_ascii_fields, 4)," + NL +
        "           b'070702': _Format(104, _new_ascii_fields, 4)}" + NL,
        "FORMATS = {b'070707': _Format(70, _portable_fields, 1, _portable_mtime)," + NL +
        "           b'070701': _Format(104, _new_ascii_fields, 4, _new_ascii_mtime)," + NL +
        "           b'070702': _Format(104, _new_ascii_fields, 4, _new_ascii_mtime)}" + NL,
    ),
    (
        '    def __init__(self, source, name, mode, size):' + NL +
        '        self.pathname = name' + NL +
        '        self.size = size' + NL +
        '        self.isfile = stat.S_ISREG(mode)' + NL,
        '    def __init__(self, source, name, mode, size, mtime=0):' + NL +
        '        self.pathname = name' + NL +
        '        self.size = size' + NL +
        '        self.mtime = mtime' + NL +
        '        self.isfile = stat.S_ISREG(mode)' + NL,
    ),
    (
        '        mode, name_bytes, size = layout.fields(_read_exact(source, layout.rest_bytes))' + NL +
        '        _check_name_bytes(name_bytes)' + NL +
        '        name = _name_from(_read_exact(source, name_bytes))' + NL +
        '        _read_exact(source, layout.padding(layout.header_bytes + name_bytes))' + NL +
        '        if name == TRAILER:' + NL +
        '            return' + NL +
        '        entry = Entry(source, name, mode, size)' + NL,
        '        rest = _read_exact(source, layout.rest_bytes)' + NL +
        '        mode, name_bytes, size = layout.fields(rest)' + NL +
        '        mtime = layout.mtime(rest)' + NL +
        '        _check_name_bytes(name_bytes)' + NL +
        '        name = _name_from(_read_exact(source, name_bytes))' + NL +
        '        _read_exact(source, layout.padding(layout.header_bytes + name_bytes))' + NL +
        '        if name == TRAILER:' + NL +
        '            return' + NL +
        '        entry = Entry(source, name, mode, size, mtime)' + NL,
    ),
], 'def _portable_mtime(', 'CPIO header mtime parsing')

_hook('transfer.py', [
    (
        'import socket' + NL,
        'import socket' + NL +
        'import struct' + NL,
    ),
    (
        'LIVE_PHOTO_VIDEO_SUFFIX = \'.mov\'' + NL,
        'LIVE_PHOTO_VIDEO_SUFFIX = \'.mov\'' + NL +
        "PRESERVE_TIMESTAMPS = os.environ.get('NEKODROP_PRESERVE_TIMESTAMPS', '1') != '0'" + NL +
        'MIN_VALID_TIMESTAMP = 315532800  # 1980-01-01 00:00:00 UTC' + NL +
        'APPLEDOUBLE_EPOCH_OFFSET = 946684800  # 2000-01-01 00:00:00 UTC' + NL +
        'APPLEDOUBLE_MAGIC_V2 = b\'\\x00\\x05\\x16\\x07\\x00\\x02\\x00\\x00\'' + NL +
        'MAX_APPLEDOUBLE_BYTES = 64 * KIB' + NL,
    ),
    (
        'class Stored(str):' + NL +
        '    """The name a file was stored under. `live_photo` is the folder the two' + NL +
        '    files of a Live Photo came in, and None for any other file."""' + NL +
        NL +
        '    def __new__(cls, name, live_photo=None):' + NL +
        '        stored = super().__new__(cls, name)' + NL +
        '        stored.live_photo = live_photo' + NL +
        '        return stored' + NL,
        'def _valid_timestamp(value):' + NL +
        '    if value is None:' + NL +
        '        return None' + NL +
        '    try:' + NL +
        '        ts = float(value)' + NL +
        '    except (TypeError, ValueError, OverflowError):' + NL +
        '        return None' + NL +
        '    if MIN_VALID_TIMESTAMP <= ts <= time.time() + 172800:' + NL +
        '        return ts' + NL +
        '    return None' + NL +
        NL +
        NL +
        'def _parse_appledouble_dates(raw):' + NL +
        '    """Extract (ctime, mtime, atime) Unix timestamps from an AppleDouble v2' + NL +
        '    Entry ID 7 (File Dates Info) record if present."""' + NL +
        '    if len(raw) < 26 or raw[:8] != APPLEDOUBLE_MAGIC_V2:' + NL +
        '        return None, None, None' + NL +
        '    count = min(int.from_bytes(raw[24:26], \'big\'), 32)' + NL +
        '    pos = 26' + NL +
        '    for _ in range(count):' + NL +
        '        if pos + 12 > len(raw):' + NL +
        '            break' + NL +
        '        eid, off, length = struct.unpack(\'>III\', raw[pos:pos + 12])' + NL +
        '        pos += 12' + NL +
        '        if eid == 7 and length >= 16 and off + 16 <= len(raw):' + NL +
        '            c_rel, m_rel, _b_rel, a_rel = struct.unpack(\'>iiii\', raw[off:off + 16])' + NL +
        '            unset = -2147483648' + NL +
        '            ct = None if c_rel == unset else _valid_timestamp(c_rel + APPLEDOUBLE_EPOCH_OFFSET)' + NL +
        '            mt = None if m_rel == unset else _valid_timestamp(m_rel + APPLEDOUBLE_EPOCH_OFFSET)' + NL +
        '            at = None if a_rel == unset else _valid_timestamp(a_rel + APPLEDOUBLE_EPOCH_OFFSET)' + NL +
        '            return ct, mt, at' + NL +
        '    return None, None, None' + NL +
        NL +
        NL +
        'def _apply_file_timestamps(path, ctime=None, mtime=None, atime=None):' + NL +
        '    """Set creation, modification, and access timestamps on `path`, aligning' + NL +
        '    any missing timestamp to the primary original timestamp."""' + NL +
        '    base = mtime if mtime is not None else (ctime if ctime is not None else atime)' + NL +
        '    if base is None:' + NL +
        '        return' + NL +
        '    final_m = mtime if mtime is not None else base' + NL +
        '    final_c = ctime if ctime is not None else final_m' + NL +
        '    final_a = atime if atime is not None else final_m' + NL +
        '    if os.name == \'nt\':' + NL +
        '        try:' + NL +
        '            import ctypes' + NL +
        '            from ctypes import wintypes' + NL +
        '            kernel32 = ctypes.WinDLL(\'kernel32\', use_last_error=True)' + NL +
        '            create_file = kernel32.CreateFileW' + NL +
        '            create_file.argtypes = [' + NL +
        '                wintypes.LPCWSTR, wintypes.DWORD, wintypes.DWORD,' + NL +
        '                ctypes.c_void_p, wintypes.DWORD, wintypes.DWORD, wintypes.HANDLE]' + NL +
        '            create_file.restype = wintypes.HANDLE' + NL +
        '            set_file_time = kernel32.SetFileTime' + NL +
        '            p_ft = ctypes.POINTER(wintypes.FILETIME)' + NL +
        '            set_file_time.argtypes = [wintypes.HANDLE, p_ft, p_ft, p_ft]' + NL +
        '            set_file_time.restype = wintypes.BOOL' + NL +
        '            close_handle = kernel32.CloseHandle' + NL +
        '            close_handle.argtypes = [wintypes.HANDLE]' + NL +
        '            close_handle.restype = wintypes.BOOL' + NL +
        '            invalid = wintypes.HANDLE(-1).value' + NL +
        '            handle = create_file(' + NL +
        '                path, 0x0100, 0x00000007, None, 3, 0x02000000, None)' + NL +
        '            if handle is not None and handle != invalid:' + NL +
        '                try:' + NL +
        '                    def _ft(ts):' + NL +
        '                        ticks = int((ts + 11644473600.0) * 10000000)' + NL +
        '                        return wintypes.FILETIME(ticks & 0xFFFFFFFF, (ticks >> 32) & 0xFFFFFFFF)' + NL +
        '                    ft_c, ft_a, ft_m = _ft(final_c), _ft(final_a), _ft(final_m)' + NL +
        '                    if set_file_time(handle, ctypes.byref(ft_c), ctypes.byref(ft_a), ctypes.byref(ft_m)):' + NL +
        '                        return' + NL +
        '                finally:' + NL +
        '                    close_handle(handle)' + NL +
        '        except Exception:' + NL +
        '            pass' + NL +
        '    with contextlib.suppress(OSError):' + NL +
        '        os.utime(path, (final_a, final_m))' + NL +
        NL +
        NL +
        'class Stored(str):' + NL +
        '    """The name a file was stored under. `live_photo` is the folder the two' + NL +
        '    files of a Live Photo came in, and None for any other file."""' + NL +
        NL +
        '    def __new__(cls, name, live_photo=None, mtime=None, ctime=None, atime=None):' + NL +
        '        stored = super().__new__(cls, name)' + NL +
        '        stored.live_photo = live_photo' + NL +
        '        stored.mtime = mtime' + NL +
        '        stored.ctime = ctime' + NL +
        '        stored.atime = atime' + NL +
        '        return stored' + NL,
    ),
    (
        'def _extract(archive, dest, budget, created):' + NL +
        '    written = []' + NL +
        '    live_photo_numbers = {}' + NL +
        '    for entry in cpio.read_entries(archive):' + NL +
        '        budget.count_member()' + NL +
        '        logging.debug(\'archive member %r, %d bytes, %s\', entry.pathname, entry.size,' + NL +
        '                      \'a file\' if entry.isfile else \'not a file\')' + NL +
        '        # Archive paths are split on "/" alone: a name may itself hold' + NL +
        '        # backslashes. AppleDouble companions ("._name") carry Finder metadata' + NL +
        '        # only, and a Live Photo\'s metadata only pairs its two files for Photos.' + NL +
        '        leaf = entry.pathname.rsplit(\'/\', 1)[-1]' + NL +
        '        live_photo = live_photo_folder(entry.pathname)' + NL +
        '        if (not entry.isfile or leaf.startswith(\'._\')' + NL +
        '                or (live_photo and leaf == LIVE_PHOTO_METADATA)):' + NL +
        '            continue' + NL,
        'def _extract(archive, dest, budget, created):' + NL +
        '    written = []' + NL +
        '    live_photo_numbers = {}' + NL +
        '    appledouble_dates = {}' + NL +
        '    extracted = []' + NL +
        '    for entry in cpio.read_entries(archive):' + NL +
        '        budget.count_member()' + NL +
        '        logging.debug(\'archive member %r, %d bytes, %s\', entry.pathname, entry.size,' + NL +
        '                      \'a file\' if entry.isfile else \'not a file\')' + NL +
        '        # Archive paths are split on "/" alone: a name may itself hold' + NL +
        '        # backslashes. AppleDouble companions ("._name") may carry File Dates' + NL +
        '        # Info, and a Live Photo\'s metadata only pairs its two files for Photos.' + NL +
        '        parent, _, leaf = entry.pathname.rpartition(\'/\')' + NL +
        '        live_photo = live_photo_folder(entry.pathname)' + NL +
        '        if entry.isfile and leaf.startswith(\'._\') and len(leaf) > 2:' + NL +
        '            if 0 < entry.size <= MAX_APPLEDOUBLE_BYTES:' + NL +
        '                ad_dates = _parse_appledouble_dates(b\'\'.join(entry.blocks()))' + NL +
        '                if any(ad_dates):' + NL +
        '                    appledouble_dates[(parent, leaf[2:])] = ad_dates' + NL +
        '            continue' + NL +
        '        if (not entry.isfile or leaf.startswith(\'._\')' + NL +
        '                or (live_photo and leaf == LIVE_PHOTO_METADATA)):' + NL +
        '            continue' + NL,
    ),
    (
        '        mark_as_downloaded(os.path.join(dest, name))' + NL +
        '        written.append(Stored(name, live_photo))' + NL +
        '    return written' + NL,
        '        full_path = os.path.join(dest, name)' + NL +
        '        mark_as_downloaded(full_path)' + NL +
        '        extracted.append(((parent, leaf), len(written), full_path, getattr(entry, \'mtime\', 0)))' + NL +
        '        written.append(Stored(name, live_photo))' + NL +
        '    for comp_key, idx, full_path, raw_mtime in extracted:' + NL +
        '        ad_c, ad_m, ad_a = appledouble_dates.get(comp_key, (None, None, None))' + NL +
        '        mt = ad_m if ad_m is not None else _valid_timestamp(raw_mtime)' + NL +
        '        ct, at = ad_c, ad_a' + NL +
        '        prev = written[idx]' + NL +
        '        written[idx] = Stored(str(prev), prev.live_photo, mtime=mt, ctime=ct, atime=at)' + NL +
        '        if PRESERVE_TIMESTAMPS and (mt is not None or ct is not None or at is not None):' + NL +
        '            _apply_file_timestamps(full_path, ct, mt, at)' + NL +
        '    return written' + NL,
    ),
], 'def _parse_appledouble_dates(', 'AirDrop CPIO and AppleDouble timestamp preservation')

_hook('engine.py', [
    (
        '        self.redact = False' + NL +
        '        self.interface_index = 0' + NL,
        '        self.redact = False' + NL +
        '        self.interface_index = 0' + NL +
        "        self.preserve_timestamps = os.environ.get('NEKODROP_PRESERVE_TIMESTAMPS', '1') != '0'" + NL +
        '        transfer.PRESERVE_TIMESTAMPS = self.preserve_timestamps' + NL,
    ),
    (
        "    def stored(self, token, names):" + NL +
        "        with self._lock:" + NL +
        "            self._active.pop(token.key, None)" + NL +
        "            token._abort = None" + NL +
        "        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest," + NL +
        "                        names=names, live=transfer.live_photos(names)," + NL +
        "                        peer=token.address, address=token.address)" + NL,
        "    def stored(self, token, names):" + NL +
        "        with self._lock:" + NL +
        "            self._active.pop(token.key, None)" + NL +
        "            token._abort = None" + NL +
        "        times = {}" + NL +
        "        if getattr(self.settings, 'preserve_timestamps', True):" + NL +
        "            for item in names:" + NL +
        "                mt = getattr(item, 'mtime', None)" + NL +
        "                ct = getattr(item, 'ctime', None)" + NL +
        "                at = getattr(item, 'atime', None)" + NL +
        "                if mt is not None or ct is not None or at is not None:" + NL +
        "                    rec = {}" + NL +
        "                    if mt is not None:" + NL +
        "                        rec['mtime'] = mt" + NL +
        "                    if ct is not None:" + NL +
        "                        rec['ctime'] = ct" + NL +
        "                    if at is not None:" + NL +
        "                        rec['atime'] = at" + NL +
        "                    times[str(item)] = rec" + NL +
        "        extra = {'times': times} if times else {}" + NL +
        "        self.events.say('stored', id=token.key, folder=token.folder or self.settings.dest," + NL +
        "                        names=names, live=transfer.live_photos(names)," + NL +
        "                        peer=token.address, address=token.address, **extra)" + NL,
    ),
    (
        "        if 'ask' in command:" + NL +
        "            self.settings.ask = bool(command['ask'])" + NL,
        "        if 'ask' in command:" + NL +
        "            self.settings.ask = bool(command['ask'])" + NL +
        "        if 'preserveTimestamps' in command:" + NL +
        "            self.settings.preserve_timestamps = bool(command['preserveTimestamps'])" + NL +
        "            transfer.PRESERVE_TIMESTAMPS = self.settings.preserve_timestamps" + NL,
    ),
], 'preserveTimestamps', 'engine preserveTimestamps setting and stored event metadata')


# Faster iPhone AirDrop discovery and beacon cold-start:
# - Pass NEKODROP_BEACON_PARENT_PID so airdrop-beacon.ps1 skips WMI Get-CimInstance.
# - Immediately retry /Discover once after 150 ms when iOS sharingd closes the
#   very first post-wake TLS connection (RemoteDisconnected) before responding,
#   avoiding a wasted 2.0 s PROBE_PAUSE_SECONDS wait on every fresh discovery.
# - Align next_probe to 3.5 s (past the 2.5 s BLE OFF gap) when ConnectionRefused
#   triggers a BLE repulse instead of probing prematurely while BLE is off.
_hook('sender.py', [
    (
        "            env['NEKODROP_BEACON_MODE'] = self._mode_file" + NL,
        "            env['NEKODROP_BEACON_MODE'] = self._mode_file" + NL +
        "            env['NEKODROP_BEACON_PARENT_PID'] = str(os.getpid())" + NL,
    ),
], 'NEKODROP_BEACON_PARENT_PID', 'pass parent PID to airdrop-beacon.ps1')

_hook('engine.py', [
    (
        'BEACON_RESUME_AFTER_S = 5.0  # nekodrop: quiet time before it comes back' + NL,
        'BEACON_RESUME_AFTER_S = 5.0  # nekodrop: quiet time before it comes back' + NL +
        'DISCOVER_WARMUP_RETRY_S = 0.15  # nekodrop: fast retry on first iOS RemoteDisconnected' + NL +
        'REPULSE_PROBE_WAIT_S = 3.5  # nekodrop: wait past 2.5 s BLE OFF gap before re-probing' + NL,
    ),
    (
        NL.join([
            '    def _probe(self, key, peer, scope, stop):',
            '        try:',
            '            found = sender.receiver_identity(peer.address, peer.port, scope, self.context)',
            '        except sender.Unwilling as error:',
            "            logging.info('a receiver at %s refuses this computer: %s', peer.address, error)",
            '            found = None',
            '        except sender.Unreachable as error:',
            "            logging.info('a receiver at %s does not answer yet: %s', peer.address, error)",
            '            found = False',
            "            if not stop.is_set() and ('10061' in str(error) or 'refused' in str(error).lower()):",
            "                self.repulse_beacon('refused')",
            '        with self._lock:',
            '            peer.probing = False',
            '            # None is a receiver that keeps its name for those it knows, or',
            '            # would not have our certificate at all.',
            '            peer.shy = found is None',
            '            peer.next_probe = time.monotonic() + (',
            '                UNWILLING_PAUSE_SECONDS if peer.shy else PROBE_PAUSE_SECONDS)',
            '            still_there = self._peers.get(key) is peer and not stop.is_set()',
            '            if found and still_there:',
            '                peer.name, peer.model = found',
        ]),
        NL.join([
            '    def _probe(self, key, peer, scope, stop):',
            '        pulsed = False',
            '        found = False',
            '        for attempt in range(2):',
            '            try:',
            '                found = sender.receiver_identity(peer.address, peer.port, scope, self.context)',
            '                break',
            '            except sender.Unwilling as error:',
            "                logging.info('a receiver at %s refuses this computer: %s', peer.address, error)",
            '                found = None',
            '                break',
            '            except sender.Unreachable as error:',
            '                err_s = str(error).lower()',
            '                # iOS sharingd frequently drops the first /Discover right after BLE wake',
            '                # and answers within ~100 ms on an immediate second TLS connection.',
            "                if attempt == 0 and not stop.is_set() and ('remote end closed' in err_s or 'remotedisconnected' in err_s):",
            "                    logging.info('a receiver at %s closed warmup /Discover; retrying in %d ms',",
            '                                 peer.address, int(DISCOVER_WARMUP_RETRY_S * 1000))',
            '                    if not stop.wait(DISCOVER_WARMUP_RETRY_S):',
            '                        continue',
            "                logging.info('a receiver at %s does not answer yet: %s', peer.address, error)",
            '                found = False',
            "                if not stop.is_set() and ('10061' in err_s or 'refused' in err_s):",
            "                    pulsed = bool(self.repulse_beacon('refused'))",
            '                break',
            '        with self._lock:',
            '            peer.probing = False',
            '            # None is a receiver that keeps its name for those it knows, or',
            '            # would not have our certificate at all.',
            '            peer.shy = found is None',
            '            pause = (UNWILLING_PAUSE_SECONDS if peer.shy else',
            '                     (REPULSE_PROBE_WAIT_S if pulsed else PROBE_PAUSE_SECONDS))',
            '            peer.next_probe = time.monotonic() + pause',
            '            still_there = self._peers.get(key) is peer and not stop.is_set()',
            '            if found and still_there:',
            '                peer.name, peer.model = found',
        ]),
    ),
], 'DISCOVER_WARMUP_RETRY_S = 0.15', 'fast /Discover warmup retry and BLE probe alignment')

text = engine.read_text(encoding='utf-8')
if "getattr(browser, 'link_faulted', False)" not in text:
    old = '''                        self._reconcile(browser.instances.devices(PEER_SILENCE_SECONDS),
                                        scope, stop)'''
    new = '''                        peers = ({} if getattr(browser, 'link_faulted', False) is True
                                 else browser.instances.devices(PEER_SILENCE_SECONDS))
                        self._reconcile(peers, scope, stop)'''
    if text.count(old) != 1:
        sys.exit('engine.py interface retry: peer reconciliation moved; update patch-engine.py')
    engine.write_text(text.replace(old, new, 1), encoding='utf-8')


# Outbound AirDrop FileIcon preview: accept an optional pre-encoded JP2/JPEG
# thumbnail (base64 in the {"do": "send", "icon": ...} command from the client)
# and attach it as FileIcon in POST /Ask so iPhone / Mac accept prompts display
# a thumbnail preview without adding image dependencies to the bundled Python.
_hook('sender.py', [
    (
        'def ask_body(sender_name, files, transfer_id):' + NL +
        '    """The request to send, with the keys an iPhone\'s own has, less its Apple' + NL +
        '    identity and its preview picture."""' + NL +
        '    return {' + NL,
        'FILE_ICON_MAX_BYTES = 98304' + NL +
        NL +
        NL +
        'def ask_body(sender_name, files, transfer_id, file_icon=None):' + NL +
        '    """The request to send, with the keys an iPhone\'s own has, optionally' + NL +
        '    carrying an Apple-native FileIcon preview thumbnail."""' + NL +
        '    body = {' + NL,
    ),
    (
        "        'ConvertMediaFormats': False," + NL +
        '    }' + NL +
        NL +
        NL +
        'def _blocks(path):' + NL,
        "        'ConvertMediaFormats': False," + NL +
        '    }' + NL +
        '    if isinstance(file_icon, (bytes, bytearray)) and 16 <= len(file_icon) <= FILE_ICON_MAX_BYTES:' + NL +
        "        body['FileIcon'] = bytes(file_icon)" + NL +
        '    return body' + NL +
        NL +
        NL +
        'def _blocks(path):' + NL,
    ),
    (
        'def deliver(address, port, scope, context, sender_name, files, watch=None):' + NL,
        'def deliver(address, port, scope, context, sender_name, files, watch=None, file_icon=None):' + NL,
    ),
    (
        '        status, answer = post_plist(connection, \'/Ask\',' + NL +
        '                                    ask_body(sender_name, files, transfer_id))' + NL,
        '        status, answer = post_plist(connection, \'/Ask\',' + NL +
        '                                    ask_body(sender_name, files, transfer_id, file_icon=file_icon))' + NL,
    ),
], 'FILE_ICON_MAX_BYTES = 98304', 'outbound FileIcon preview in /Ask')

_hook('engine.py', [
    (
        NL + 'import secrets' + NL,
        NL + 'import base64' + NL + 'import secrets' + NL,
    ),
    (
        '    def start(self, key, peer_key, paths, scope, urls=None):' + NL,
        '    def start(self, key, peer_key, paths, scope, urls=None, file_icon=None):' + NL,
    ),
    (
        '        threading.Thread(target=self._run, args=(watch, peer, files, scope, valid_urls),' + NL,
        '        threading.Thread(target=self._run, args=(watch, peer, files, scope, valid_urls, file_icon),' + NL,
    ),
    (
        '    def _run(self, watch, peer, files, scope, urls=None):' + NL,
        '    def _run(self, watch, peer, files, scope, urls=None, file_icon=None):' + NL,
    ),
    (
        '                return sender.deliver(target.address, target.port, scope, self.context,' + NL +
        '                                      self.settings.name, files, watch)' + NL,
        '                if file_icon:' + NL +
        '                    return sender.deliver(target.address, target.port, scope, self.context,' + NL +
        '                                          self.settings.name, files, watch, file_icon=file_icon)' + NL +
        '                return sender.deliver(target.address, target.port, scope, self.context,' + NL +
        '                                      self.settings.name, files, watch)' + NL,
    ),
    (
        "        elif do == 'send':" + NL +
        "            urls = [str(u) for u in command.get('urls') or []]" + NL +
        "            self.sending.start(str(command.get('id')), command.get('peer')," + NL +
        "                               [str(path) for path in command.get('files') or []]," + NL +
        '                               self.scope, urls=urls or None)' + NL,
        "        elif do == 'send':" + NL +
        "            urls = [str(u) for u in command.get('urls') or []]" + NL +
        '            file_icon = None' + NL +
        "            raw_icon = command.get('icon')" + NL +
        '            if isinstance(raw_icon, str) and 16 <= len(raw_icon) <= 140000:' + NL +
        '                try:' + NL +
        '                    decoded_icon = base64.b64decode(raw_icon, validate=True)' + NL +
        '                    if 16 <= len(decoded_icon) <= sender.FILE_ICON_MAX_BYTES:' + NL +
        '                        file_icon = decoded_icon' + NL +
        '                except Exception:' + NL +
        '                    file_icon = None' + NL +
        "            self.sending.start(str(command.get('id')), command.get('peer')," + NL +
        "                               [str(path) for path in command.get('files') or []]," + NL +
        '                               self.scope, urls=urls or None, file_icon=file_icon)' + NL,
    ),
], 'decoded_icon = base64.b64decode', 'engine send command optional base64 FileIcon')

# Pause background /Discover probes for unnamed peers while an inbound /Upload
# is actively streaming, and apply exponential backoff (2 -> 8 -> 20 -> 60 s)
# to repeatedly unreachable peers so distant neighbors (-85 dBm) do not flood the
# AWDL channel with 15-retry 6 Mbps TX storms while active transfers run.
_hook('engine.py', [
    (
        'UNWILLING_PAUSE_SECONDS = 10' + NL,
        'UNWILLING_PAUSE_SECONDS = 10' + NL +
        'UNREACHABLE_BACKOFF_SECONDS = (2, 8, 20, 60)' + NL,
    ),
    (
        NL.join([
            'class Peer:',
            '    def __init__(self, address, port):',
            '        self.address = address',
            '        self.port = port',
            '        self.name = None',
            '        self.model = None',
            '        self.probing = False',
            '        self.next_probe = 0.0',
            '        self.shy = False  # answers only devices it knows',
        ]),
        NL.join([
            'class Peer:',
            '    def __init__(self, address, port):',
            '        self.address = address',
            '        self.port = port',
            '        self.name = None',
            '        self.model = None',
            '        self.probing = False',
            '        self.next_probe = 0.0',
            '        self.fail_count = 0',
            '        self.shy = False  # answers only devices it knows',
        ]),
    ),
    (
        NL.join([
            '        if beacon.repulse():',
            "            logging.info('Bluetooth beacon re-pulsed (%s)', reason)",
            '            return True',
        ]),
        NL.join([
            '        if beacon.repulse():',
            '            with self._lock:',
            '                for p in self._peers.values():',
            '                    if not p.name:',
            '                        p.fail_count = 0',
            "            logging.info('Bluetooth beacon re-pulsed (%s)', reason)",
            '            return True',
        ]),
    ),
    (
        NL.join([
            '    def _reconcile(self, located, scope, stop):',
            '        now = time.monotonic()',
            '        gone, probes = [], []',
        ]),
        NL.join([
            '    def _reconcile(self, located, scope, stop):',
            '        now = time.monotonic()',
            '        receiving = self.receiving_for() is not None',
            '        gone, probes = [], []',
        ]),
    ),
    (
        NL.join([
            '            for key, (address, port) in located.items():',
            '                peer = self._peers.setdefault(key, Peer(address, port))',
            '                peer.address, peer.port = address, port',
            '                if not peer.name and not peer.probing and now >= peer.next_probe:',
        ]),
        NL.join([
            '            for key, (address, port) in located.items():',
            '                peer = self._peers.setdefault(key, Peer(address, port))',
            '                endpoint_changed = (peer.address != address or peer.port != port)',
            '                peer.address, peer.port = address, port',
            '                if endpoint_changed and not peer.name:',
            '                    peer.fail_count = 0',
            '                    peer.next_probe = 0.0',
            '                if not receiving and not peer.name and not peer.probing and now >= peer.next_probe:',
        ]),
    ),
    (
        NL.join([
            '            peer.shy = found is None',
            '            pause = (UNWILLING_PAUSE_SECONDS if peer.shy else',
            '                     (REPULSE_PROBE_WAIT_S if pulsed else PROBE_PAUSE_SECONDS))',
            '            peer.next_probe = time.monotonic() + pause',
        ]),
        NL.join([
            '            peer.shy = found is None',
            '            if found:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + PROBE_PAUSE_SECONDS',
            '            elif peer.shy:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + UNWILLING_PAUSE_SECONDS',
            '            elif pulsed:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + REPULSE_PROBE_WAIT_S',
            '            else:',
            "                peer.fail_count = getattr(peer, 'fail_count', 0) + 1",
            '                b_idx = min(peer.fail_count - 1, len(UNREACHABLE_BACKOFF_SECONDS) - 1)',
            '                peer.next_probe = time.monotonic() + UNREACHABLE_BACKOFF_SECONDS[b_idx]',
        ]),
    ),
], 'UNREACHABLE_BACKOFF_SECONDS = (2, 8, 20, 60)', 'pause background /Discover probes during receive + unreachable-peer exponential backoff')


# Large-media /Upload preparation grace (120 s) + immediate abandoned-/Ask cleanup:
# Multi-GB videos or iCloud-backed photos can take > 30 s to prepare on iOS after
# /Ask 200 OK; if the sender closes or resets the socket before /Upload instead,
# Handler.finish() notifies ask_abandoned() immediately so UI does not hang for 120 s.
_hook('receiver.py', [
    (
        '    def log_message(self, fmt, *args):' + NL,
        '    def finish(self):' + NL +
        '        try:' + NL +
        '            accepted = self.accepted' + NL +
        '            self.accepted = None' + NL +
        "            if accepted is not None and not getattr(accepted, 'links_already_stored', False):" + NL +
        "                on_abandoned = getattr(self.server.watcher, 'ask_abandoned', None)" + NL +
        '                if callable(on_abandoned):' + NL +
        '                    try:' + NL +
        '                        on_abandoned(accepted)' + NL +
        '                    except Exception:' + NL +
        '                        pass' + NL +
        '        finally:' + NL +
        '            super().finish()' + NL +
        '' + NL +
        '    def log_message(self, fmt, *args):' + NL,
    ),
], 'def finish(self):', 'notify watcher immediately when sender closes before /Upload')

_hook('engine.py', [
    (
        'UPLOAD_DUE_SECONDS = 30' + NL,
        'UPLOAD_DUE_SECONDS = 120' + NL,
    ),
    (
        '        self.uploading = False' + NL +
        '        self.said = 0.0' + NL,
        '        self.uploading = False' + NL +
        '        self.said = 0.0' + NL +
        '        self.due_timer = None' + NL,
    ),
    (
        NL.join([
            '        if not links:',
            '            due = threading.Timer(UPLOAD_DUE_SECONDS, self._overdue, [accepted])',
            '            due.daemon = True',
            '            due.start()',
            '        return accepted',
        ]),
        NL.join([
            '        if not links:',
            '            due = threading.Timer(UPLOAD_DUE_SECONDS, self._overdue, [accepted])',
            '            due.daemon = True',
            '            accepted.due_timer = due',
            '            due.start()',
            '        return accepted',
        ]),
    ),
    (
        NL.join([
            '    def _overdue(self, accepted):',
            '        if not accepted.uploading:',
            '            accepted.uploading = True',
            "            self.events.say('lost', id=accepted.key, reason='nothing arrived',",
            '                            peer=accepted.address, address=accepted.address)',
        ]),
        NL.join([
            '    def _overdue(self, accepted):',
            '        with self._lock:',
            '            if accepted.uploading or accepted.cancelled:',
            '                return',
            '            accepted.uploading = True',
            '            accepted.due_timer = None',
            "        self.events.say('lost', id=accepted.key, reason='nothing arrived',",
            '                        peer=accepted.address, address=accepted.address)',
            '',
            '    def ask_abandoned(self, accepted):',
            '        """Sender closed or reset the /Ask connection before starting /Upload."""',
            '        with self._lock:',
            '            if accepted.uploading or accepted.cancelled:',
            '                return',
            '            accepted.uploading = True',
            '            timer = accepted.due_timer',
            '            accepted.due_timer = None',
            '        if timer is not None:',
            '            timer.cancel()',
            "        self.events.say('lost', id=accepted.key, reason='connection lost before upload',",
            '                        peer=accepted.address, address=accepted.address)',
        ]),
    ),
    (
        NL.join([
            '        elif accepted.uploading:',
            '            return None',
            '        with self._lock:',
            '            if accepted.cancelled:',
            '                return None',
            '            accepted.uploading = True',
            '            if not self._active:',
            '                self._receiving_since = time.monotonic()',
            '            self._active[accepted.key] = accepted',
        ]),
        NL.join([
            '        timer = None',
            '        with self._lock:',
            '            if accepted.uploading or accepted.cancelled:',
            '                return None',
            '            accepted.uploading = True',
            '            timer = accepted.due_timer',
            '            accepted.due_timer = None',
            '            if not self._active:',
            '                self._receiving_since = time.monotonic()',
            '            self._active[accepted.key] = accepted',
            '        if timer is not None:',
            '            timer.cancel()',
        ]),
    ),
], 'def ask_abandoned(self, accepted):', '120 s upload prep grace + immediate abandoned-ask cleanup')


# #231: tolerate in-place AWDL MAC / fe80:: IPv6 rotation without restarting
# Looking, the BLE beacon, or the HTTPS receiver on port 8771:
# - mdns.Browser.update_own_address(): keeps Windows Winsock multicast loopback
#   filtering in sync so the rotated local IPv6 is never listed as a remote peer.
# - mdns.Announcer.update_address(): atomically updates the advertised AAAA
#   record and broadcasts a CACHE_FLUSH packet without stopping the responder.
# - Engine._watch_link() + sync_local_address(): handles same-ifIndex IPv6
#   rotation in place and reconciles eagerly around connect/probe so transient
#   WSAEADDRNOTAVAIL/ENETUNREACH/ECONNABORTED/EHOSTUNREACH errors retry cleanly.
_hook('mdns.py', [
    (
        '    def devices(self, within=None):' + NL,
        '    def drop_address(self, address):' + NL +
        '        """Drop any cached instance whose resolved AAAA or SRV source matches `address`."""' + NL +
        '        target = _parse_ipv6(address)' + NL +
        '        if target is None:' + NL +
        '            return' + NL +
        '        dead_hosts = {host for host, addr in self._addresses.items()' + NL +
        '                      if _parse_ipv6(addr) == target}' + NL +
        '        for host in dead_hosts:' + NL +
        '            self._addresses.pop(host, None)' + NL +
        '        dead_names = {' + NL +
        '            name for name, (host, _, source) in self._services.items()' + NL +
        '            if host in dead_hosts or _parse_ipv6(source) == target' + NL +
        '        }' + NL +
        '        for name in dead_names:' + NL +
        '            self._names.discard(name)' + NL +
        '            self._services.pop(name, None)' + NL +
        '            self._heard.pop(name, None)' + NL +
        '' + NL +
        '    def devices(self, within=None):' + NL,
    ),
    (
        '        self._own_address = _parse_ipv6(_addr)' + NL,
        '        self._own_lock = threading.Lock()' + NL +
        '        self._own_address = _parse_ipv6(_addr)' + NL +
        '        self._purge_addrs = set()' + NL,
    ),
    (
        '    def close(self):' + NL +
        '        self.sock.close()' + NL,
        '    def update_own_address(self, address):' + NL +
        '        """Update self-loopback filter and schedule purge of pre-sync self records."""' + NL +
        '        new_ip = _parse_ipv6(address)' + NL +
        '        with self._own_lock:' + NL +
        '            old_ip = self._own_address' + NL +
        '            self._own_address = new_ip' + NL +
        '            if old_ip is not None:' + NL +
        '                self._purge_addrs.add(old_ip)' + NL +
        '            if new_ip is not None:' + NL +
        '                self._purge_addrs.add(new_ip)' + NL +
        '' + NL +
        '    def _drain_purges(self):' + NL +
        '        with self._own_lock:' + NL +
        '            if not self._purge_addrs:' + NL +
        '                return' + NL +
        '            to_drop = tuple(self._purge_addrs)' + NL +
        '            self._purge_addrs.clear()' + NL +
        '        for addr in to_drop:' + NL +
        '            self.instances.drop_address(addr)' + NL +
        '' + NL +
        '    def close(self):' + NL +
        '        self.sock.close()' + NL,
    ),
    (
        NL.join([
            '    def poll(self):',
            '        """Ask if it is time to, wait for one packet, and return what can be',
            '        reached so far."""',
            '        if not _mdns_retry_socket(self, QUERY_PERIOD_S, time.sleep):',
            '            return {}',
        ]),
        NL.join([
            '    def poll(self):',
            '        """Ask if it is time to, wait for one packet, and return what can be',
            '        reached so far."""',
            '        self._drain_purges()',
            '        if not _mdns_retry_socket(self, QUERY_PERIOD_S, time.sleep):',
            '            return {}',
        ]),
    ),
    (
        NL.join([
            '        try:',
            '            packet, sender = self.sock.recvfrom(MAX_PACKET)',
            '        except TimeoutError:',
            '            return self.instances.located()',
            '        except OSError as error:',
            '            if _mdns_link_failure(self, error):',
            '                return {}',
            "            logging.warning('mdns: receive failed: %s', error)",
            '            time.sleep(MIN_REPLY_GAP_S)',
            '            return self.instances.located()',
            "        src = sender[0].split('%')[0]",
            '        if sender[3] == self.interface_index and (self._own_address is None or _parse_ipv6(src) != self._own_address):',
            '            _mdns_link_works(self)',
            '            self.heard += bool(response_records(packet))',
            '            self.instances.feed(packet, src)',
            '        return self.instances.located()',
        ]),
        NL.join([
            '        try:',
            '            packet, sender = self.sock.recvfrom(MAX_PACKET)',
            '        except TimeoutError:',
            '            self._drain_purges()',
            '            return self.instances.located()',
            '        except OSError as error:',
            '            if _mdns_link_failure(self, error):',
            '                return {}',
            "            logging.warning('mdns: receive failed: %s', error)",
            '            time.sleep(MIN_REPLY_GAP_S)',
            '            self._drain_purges()',
            '            return self.instances.located()',
            "        src = sender[0].split('%')[0]",
            '        with self._own_lock:',
            '            own = self._own_address',
            '        if sender[3] == self.interface_index and (own is None or _parse_ipv6(src) != own):',
            '            _mdns_link_works(self)',
            '            self.heard += bool(response_records(packet))',
            '            self.instances.feed(packet, src)',
            '        self._drain_purges()',
            '        return self.instances.located()',
        ]),
    ),
    (
        NL.join([
            'def _mdns_retry_socket(owner, timeout, wait):',
            "    due = getattr(owner, '_mdns_retry_at', None)",
            '    if due is None:',
            '        return True',
            '    remaining = due - time.monotonic()',
            '    if remaining > 0:',
            '        wait(min(remaining, QUERY_PERIOD_S))',
            '        return False',
            '    fresh = None',
            '    try:',
            '        fresh = open_socket(owner.interface_index)',
            '        fresh.settimeout(timeout)',
            '    except OSError as error:',
            '        if fresh is not None:',
            '            fresh.close()',
            '        _mdns_link_failure(owner, error, already_retrying=True)',
            '        return False',
            '    old, owner.sock = owner.sock, fresh',
            '    old.close()',
            '    # Keep the accumulated delay until IO succeeds; merely opening a socket',
            '    # does not mean this interface has a usable route.',
            '    owner._mdns_retry_at = None',
            '    return True',
        ]),
        NL.join([
            'def _mdns_retry_socket(owner, timeout, wait):',
            "    lock_fn = getattr(owner, '_state_lock', None)",
            '    lock = lock_fn() if callable(lock_fn) else None',
            '    if lock is not None:',
            '        with lock:',
            "            due = getattr(owner, '_mdns_retry_at', None)",
            '    else:',
            "        due = getattr(owner, '_mdns_retry_at', None)",
            '    if due is None:',
            '        return True',
            '    remaining = due - time.monotonic()',
            '    if remaining > 0:',
            '        wait(min(remaining, QUERY_PERIOD_S))',
            '        return False',
            '    fresh = None',
            '    try:',
            '        fresh = open_socket(owner.interface_index)',
            '        fresh.settimeout(timeout)',
            '    except OSError as error:',
            '        if fresh is not None:',
            '            fresh.close()',
            '        if lock is not None:',
            '            with lock:',
            '                _mdns_link_failure(owner, error, already_retrying=True)',
            '        else:',
            '            _mdns_link_failure(owner, error, already_retrying=True)',
            '        return False',
            '    if lock is not None:',
            '        with lock:',
            '            old, owner.sock = owner.sock, fresh',
            '            # Keep the accumulated delay until IO succeeds; merely opening a socket',
            '            # does not mean this interface has a usable route.',
            '            owner._mdns_retry_at = None',
            '    else:',
            '        old, owner.sock = owner.sock, fresh',
            '        owner._mdns_retry_at = None',
            '    old.close()',
            '    return True',
        ]),
    ),
    (
        '        self.stopping = threading.Event()' + NL +
        "        self.thread = threading.Thread(target=self._run, name='mdns', daemon=True)" + NL,
        '        self.stopping = threading.Event()' + NL +
        '        self._lock = threading.Lock()' + NL +
        '        self._announcement = self.service.response()' + NL +
        '        self._closed = False' + NL +
        '        self.on_query = None' + NL +
        '        self._last_query_sender = None' + NL +
        '        self._reannounce_timer = None' + NL +
        '        self._pending_unicast = set()' + NL +
        "        self.thread = threading.Thread(target=self._run, name='mdns', daemon=True)" + NL,
    ),
    (
        '    def stop(self):' + NL +
        '        self.stopping.set()' + NL +
        '        self.thread.join()' + NL +
        '        self._send(self.service.response(alive=False))' + NL +
        '        self.sock.close()' + NL,
        '    def _state_lock(self):' + NL +
        "        lock = getattr(self, '_lock', None)" + NL +
        '        if lock is None:' + NL +
        '            lock = threading.Lock()' + NL +
        '            self._lock = lock' + NL +
        '        return lock' + NL +
        '' + NL +
        '    def update_address(self, address):' + NL +
        '        """Atomically update announced AAAA and send CACHE_FLUSH without restart."""' + NL +
        '        if self.stopping.is_set():' + NL +
        '            return' + NL +
        "        new_ip = ipaddress.IPv6Address(str(address).split('%')[0])" + NL +
        '        with self._state_lock():' + NL +
        "            if self.stopping.is_set() or getattr(self, '_closed', False) or new_ip == self.service.address:" + NL +
        '                return' + NL +
        '            self.service.address = new_ip' + NL +
        '            packet = self.service.response()' + NL +
        '            self._announcement = packet' + NL +
        "            if getattr(self, '_mdns_retry_at', None) is not None:" + NL +
        '                self._mdns_retry_at = None' + NL +
        '            self._send_locked(packet)' + NL +
        '        self.schedule_reannounce(0.15)' + NL +
        '' + NL +
        '    def announce_now(self, unicast_target=None):' + NL +
        '        if self.stopping.is_set():' + NL +
        '            return' + NL +
        '        with self._state_lock():' + NL +
        "            if self.stopping.is_set() or getattr(self, '_closed', False):" + NL +
        '                return' + NL +
        "            packet = getattr(self, '_announcement', None) or self.service.response()" + NL +
        "            pending = getattr(self, '_pending_unicast', None)" + NL +
        '            targets = list(pending) if pending else []' + NL +
        '            if pending:' + NL +
        '                pending.clear()' + NL +
        '            if unicast_target is not None and unicast_target not in targets:' + NL +
        '                targets.append(unicast_target)' + NL +
        '            for target in targets:' + NL +
        '                self._send_locked(packet, target)' + NL +
        '            self._send_locked(packet)' + NL +
        '' + NL +
        '    def schedule_reannounce(self, delay=0.13, unicast_target=None):' + NL +
        '        if self.stopping.is_set():' + NL +
        '            return' + NL +
        '        with self._state_lock():' + NL +
        "            if self.stopping.is_set() or getattr(self, '_closed', False):" + NL +
        '                return' + NL +
        '            if unicast_target is not None:' + NL +
        "                pending = getattr(self, '_pending_unicast', None)" + NL +
        '                if pending is None:' + NL +
        '                    pending = set()' + NL +
        '                    self._pending_unicast = pending' + NL +
        '                if len(pending) < 8:' + NL +
        '                    pending.add(unicast_target)' + NL +
        "            old = getattr(self, '_reannounce_timer', None)" + NL +
        '            if old is not None:' + NL +
        '                old.cancel()' + NL +
        '            t = threading.Timer(max(0.01, float(delay)), self.announce_now)' + NL +
        '            t.daemon = True' + NL +
        '            self._reannounce_timer = t' + NL +
        '            t.start()' + NL +
        '' + NL +
        '    def stop(self):' + NL +
        '        self.stopping.set()' + NL +
        '        with self._state_lock():' + NL +
        "            timer = getattr(self, '_reannounce_timer', None)" + NL +
        '            self._reannounce_timer = None' + NL +
        "            pending = getattr(self, '_pending_unicast', None)" + NL +
        '            if pending:' + NL +
        '                pending.clear()' + NL +
        '        if timer is not None:' + NL +
        '            timer.cancel()' + NL +
        '        if self.thread.ident is not None:' + NL +
        '            self.thread.join()' + NL +
        '        with self._state_lock():' + NL +
        "            if not getattr(self, '_closed', False):" + NL +
        '                goodbye = self.service.response(alive=False)' + NL +
        '                self._send_locked(goodbye)' + NL +
        '                self._closed = True' + NL +
        '                self.sock.close()' + NL,
    ),
    (
        NL.join([
            '    def _send_to(self, packet, target):',
            "        if getattr(self, '_mdns_retry_at', None) is not None:",
            '            return',
            '        try:',
            '            self.sock.sendto(packet, target)',
            '            _mdns_link_works(self)',
            '        except OSError as error:',
            '            if not self.stopping.is_set() and not _mdns_link_failure(self, error):',
            "                logging.warning('mdns: send failed: %s', error)",
        ]),
        NL.join([
            '    def _send_locked(self, packet, target=None):',
            "        if getattr(self, '_closed', False):",
            '            return',
            "        if getattr(self, '_mdns_retry_at', None) is not None:",
            '            return',
            '        if target is None:',
            '            target = (GROUP, PORT, 0, self.interface_index)',
            '        try:',
            '            self.sock.sendto(packet, target)',
            '            _mdns_link_works(self)',
            '        except OSError as error:',
            '            if not self.stopping.is_set() and not _mdns_link_failure(self, error):',
            "                logging.warning('mdns: send failed: %s', error)",
            '',
            '    def _send_to(self, packet, target):',
            '        with self._state_lock():',
            '            if self.stopping.is_set():',
            '                return',
            '            self._send_locked(packet, target)',
        ]),
    ),
    (
        NL.join([
            '        except OSError as error:',
            '            if not self.stopping.is_set() and not _mdns_link_failure(self, error):',
            "                logging.warning('mdns: receive failed: %s', error)",
            '                self.stopping.wait(MIN_REPLY_GAP_S)',
            '            return False',
            '        if sender[3] != self.interface_index or _parse_ipv6(sender[0]) == self.service.address:',
            '            return False',
            '        _mdns_link_works(self)',
        ]),
        NL.join([
            '        except OSError as error:',
            '            with self._state_lock():',
            '                handled = self.stopping.is_set() or _mdns_link_failure(self, error)',
            '            if not handled:',
            "                logging.warning('mdns: receive failed: %s', error)",
            '                self.stopping.wait(MIN_REPLY_GAP_S)',
            '            return False',
            '        with self._state_lock():',
            '            own_addr = self.service.address',
            '            if sender[3] != self.interface_index or _parse_ipv6(sender[0]) == own_addr:',
            '                return False',
            '            _mdns_link_works(self)',
        ]),
    ),
    (
        NL.join([
            '    def _run(self):',
            '        announcement = self.service.response()',
            "        last_announce = last_reply = float('-inf')",
            '        recent_unicast = {}',
            '        while not self.stopping.is_set():',
            '            if not _mdns_retry_socket(self, ANNOUNCE_PERIOD_S, self.stopping.wait):',
            '                continue',
            '            now = time.monotonic()',
            '            if now - last_announce >= ANNOUNCE_PERIOD_S:',
            '                self._send(announcement)',
            '                last_announce = now',
            "                if getattr(self, '_mdns_retry_at', None) is not None:",
            '                    continue',
            '            asked = self._asked()',
            '            now = time.monotonic()',
            '            if not asked or self.stopping.is_set():',
            '                continue',
            '            host = self.service.host_name.lower()',
            '            if all(name == host and rtype in (TYPE_A, TYPE_AAAA) for name, rtype in asked):',
            '                reply = self.service.address_response({rtype for _, rtype in asked})',
            '            else:',
            '                reply = announcement',
        ]),
        NL.join([
            '    def _run(self):',
            '        lock = self._state_lock()',
            '        with lock:',
            "            if not hasattr(self, '_announcement'):",
            '                self._announcement = self.service.response()',
            "        last_announce = last_reply = float('-inf')",
            '        recent_unicast = {}',
            '        while not self.stopping.is_set():',
            '            if not _mdns_retry_socket(self, ANNOUNCE_PERIOD_S, self.stopping.wait):',
            '                continue',
            '            with lock:',
            '                announcement = self._announcement',
            '            now = time.monotonic()',
            '            if now - last_announce >= ANNOUNCE_PERIOD_S:',
            '                self._send(announcement)',
            '                last_announce = now',
            '                with lock:',
            "                    retrying = getattr(self, '_mdns_retry_at', None) is not None",
            '                if retrying:',
            '                    continue',
            '            asked = self._asked()',
            '            now = time.monotonic()',
            '            if not asked or self.stopping.is_set():',
            '                continue',
            '            host = self.service.host_name.lower()',
            '            with lock:',
            '                announcement = self._announcement',
            '                if all(name == host and rtype in (TYPE_A, TYPE_AAAA) for name, rtype in asked):',
            '                    reply = self.service.address_response({rtype for _, rtype in asked})',
            '                else:',
            '                    reply = announcement',
        ]),
    ),
    (
        NL.join([
            '        self._last_qu_sender = (sender[0], sender[1], 0, self.interface_index) if (asked and any_qu) else None',
            '        if asked:',
        ]),
        NL.join([
            '        self._last_qu_sender = (sender[0], sender[1], 0, self.interface_index) if (asked and any_qu) else None',
            "        self._last_query_sender = sender[0].split('%')[0] if asked else None",
            '        if asked:',
        ]),
    ),
    (
        NL.join([
            '            if now - last_reply >= MIN_REPLY_GAP_S:',
            '                self._send(reply)',
            '                last_reply = now',
            '                if reply is announcement:',
            '                    last_announce = now',
        ]),
        NL.join([
            '            if now - last_reply >= MIN_REPLY_GAP_S:',
            '                self._send(reply)',
            '                last_reply = now',
            '                if reply is announcement:',
            '                    last_announce = now',
            "            cb = getattr(self, 'on_query', None)",
            "            q_sender = getattr(self, '_last_query_sender', None)",
            '            if callable(cb) and q_sender:',
            '                try:',
            '                    cb(q_sender, asked)',
            '                except Exception:',
            "                    logging.debug('mdns: on_query callback failed', exc_info=True)",
        ]),
    ),
], 'def schedule_reannounce(self, delay=0.13, unicast_target=None):', 'hot mDNS AAAA, self-filter update, on_query hook, and lock-safe staggered re-announce')

_hook('engine.py', [
    (
        'SPARE_PORTS = (*range(8771, 8780), *range(18771, 18780), *range(28771, 28780))  # nekodrop: firewall allows these; avoids Hyper-V excluded blocks (#30)' + NL,
        'SPARE_PORTS = (*range(8771, 8780), *range(18771, 18780), *range(28771, 28780))  # nekodrop: firewall allows these; avoids Hyper-V excluded blocks (#30)' + NL +
        'LOCAL_ROTATION_WINERRORS = (10049, 10051, 10053, 10065)' + NL +
        'LOCAL_ROTATION_ERRNOS = tuple(e for e in (errno.EADDRNOTAVAIL, errno.ENETUNREACH, errno.EHOSTUNREACH) if e)' + NL +
        '' + NL +
        '' + NL +
        'def _is_local_addr_rotation_error(error):' + NL +
        "    return (getattr(error, 'winerror', None) in LOCAL_ROTATION_WINERRORS" + NL +
        "            or getattr(error, 'errno', None) in LOCAL_ROTATION_ERRNOS)" + NL,
    ),
    (
        '    def stop(self, reason=None):' + NL,
        '    def update_address(self, index, address):' + NL +
        '        """Hot-update mDNS AAAA after in-place AWDL MAC rotation (same ifIndex)."""' + NL +
        '        if not self.server:' + NL +
        '            return False' + NL +
        '        self.settings.interface_index = index' + NL +
        '        if self.announcer:' + NL +
        '            self.announcer.update_address(address)' + NL +
        "        logging.info('receiving address rotated on ifIndex %d -> %s (port %d kept)'," + NL +
        '                     index, address, self.settings.port)' + NL +
        '        return True' + NL +
        '' + NL +
        '    def stop(self, reason=None):' + NL,
    ),
    (
        '        self._beacon_held = False' + NL +
        '        self._last_receiving = 0.0' + NL,
        '        self._beacon_held = False' + NL +
        '        self._last_receiving = 0.0' + NL +
        '        self._browser = None' + NL +
        '        self._local_address = None' + NL +
        '        self._addr_gen = 0' + NL +
        '        self.sync_local_address = lambda: False' + NL,
    ),
    (
        NL.join([
            '    def link(self, scope):',
            '        """Called with the adapter\'s index when the link comes up, and with',
            '        None when it goes down."""',
            '        self._halt()',
            '        self._scope = scope',
            '        if scope is not None and self.wanted.is_set():',
            '            self._begin()',
        ]),
        NL.join([
            '    @property',
            '    def addr_gen(self):',
            '        with self._lock:',
            '            return self._addr_gen',
            '',
            '    def on_local_address_changed(self, address=None):',
            '        """Update Browser self-filter and wake unnamed probes after local MAC rotation."""',
            '        with self._lock:',
            '            self._addr_gen += 1',
            '            if address:',
            '                self._local_address = address',
            '            browser = self._browser',
            '            for p in self._peers.values():',
            '                if not p.name:',
            '                    p.next_probe = 0.0',
            '        if address and browser is not None:',
            "            upd = getattr(browser, 'update_own_address', None)",
            '            if callable(upd):',
            '                upd(address)',
            '',
            '    def link(self, scope):',
            '        """Called with the adapter\'s index when the link comes up, and with',
            '        None when it goes down."""',
            '        self._halt()',
            '        with self._lock:',
            '            self._local_address = None',
            '        self._scope = scope',
            '        if scope is not None and self.wanted.is_set():',
            '            self._begin()',
        ]),
    ),
    (
        NL.join([
            '        try:',
            '            browser = mdns.Browser(receiver.SERVICE_TYPE, scope)',
            '        except OSError as error:',
            "            logging.warning('cannot look for receivers: %s', error)",
            "            self.events.say('looking', on=False, why=str(error))",
            '            return',
            '        try:',
        ]),
        NL.join([
            '        try:',
            '            browser = mdns.Browser(receiver.SERVICE_TYPE, scope)',
            '        except OSError as error:',
            "            logging.warning('cannot look for receivers: %s', error)",
            "            self.events.say('looking', on=False, why=str(error))",
            '            return',
            '        with self._lock:',
            '            self._browser = browser',
            '            known_addr = self._local_address',
            '        if known_addr:',
            "            upd = getattr(browser, 'update_own_address', None)",
            '            if callable(upd):',
            '                upd(known_addr)',
            '        try:',
        ]),
    ),
    (
        NL.join([
            '        finally:',
            '            browser.close()',
        ]),
        NL.join([
            '        finally:',
            '            with self._lock:',
            '                if self._browser is browser:',
            '                    self._browser = None',
            '            browser.close()',
        ]),
    ),
    (
        NL.join([
            '    def _probe(self, key, peer, scope, stop):',
            '        pulsed = False',
            '        found = False',
            '        for attempt in range(2):',
            '            try:',
            '                found = sender.receiver_identity(peer.address, peer.port, scope, self.context)',
            '                break',
            '            except sender.Unwilling as error:',
            "                logging.info('a receiver at %s refuses this computer: %s', peer.address, error)",
            '                found = None',
            '                break',
            '            except sender.Unreachable as error:',
            '                err_s = str(error).lower()',
            '                # iOS sharingd frequently drops the first /Discover right after BLE wake',
            '                # and answers within ~100 ms on an immediate second TLS connection.',
            "                if attempt == 0 and not stop.is_set() and ('remote end closed' in err_s or 'remotedisconnected' in err_s):",
            "                    logging.info('a receiver at %s closed warmup /Discover; retrying in %d ms',",
            '                                 peer.address, int(DISCOVER_WARMUP_RETRY_S * 1000))',
            '                    if not stop.wait(DISCOVER_WARMUP_RETRY_S):',
            '                        continue',
            "                logging.info('a receiver at %s does not answer yet: %s', peer.address, error)",
            '                found = False',
            "                if not stop.is_set() and ('10061' in err_s or 'refused' in err_s):",
            "                    pulsed = bool(self.repulse_beacon('refused'))",
            '                break',
            '        with self._lock:',
            '            peer.probing = False',
            '            # None is a receiver that keeps its name for those it knows, or',
            '            # would not have our certificate at all.',
            '            peer.shy = found is None',
            '            if found:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + PROBE_PAUSE_SECONDS',
            '            elif peer.shy:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + UNWILLING_PAUSE_SECONDS',
            '            elif pulsed:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + REPULSE_PROBE_WAIT_S',
            '            else:',
            "                peer.fail_count = getattr(peer, 'fail_count', 0) + 1",
            '                b_idx = min(peer.fail_count - 1, len(UNREACHABLE_BACKOFF_SECONDS) - 1)',
            '                peer.next_probe = time.monotonic() + UNREACHABLE_BACKOFF_SECONDS[b_idx]',
        ]),
        NL.join([
            '    def _probe(self, key, peer, scope, stop):',
            '        pulsed = False',
            '        found = False',
            "        sync_fn = getattr(self, 'sync_local_address', None)",
            '        if callable(sync_fn):',
            '            sync_fn()',
            '        addr_gen = self.addr_gen',
            '        for attempt in range(2):',
            '            try:',
            '                found = sender.receiver_identity(peer.address, peer.port, scope, self.context)',
            '                break',
            '            except sender.Unwilling as error:',
            "                logging.info('a receiver at %s refuses this computer: %s', peer.address, error)",
            '                found = None',
            '                break',
            '            except sender.Unreachable as error:',
            '                if callable(sync_fn):',
            '                    sync_fn()',
            '                err_s = str(error).lower()',
            "                err_msg = err_s.split(' ', 1)[1] if ' ' in err_s else err_s",
            '                # iOS sharingd frequently drops the first /Discover right after BLE wake',
            '                # and answers within ~100 ms on an immediate second TLS connection.',
            "                is_warmup_drop = ('remote end closed' in err_msg or 'remotedisconnected' in err_msg)",
            '                rotated = (self.addr_gen != addr_gen)',
            '                is_addr_rot = rotated or (',
            "                    err_s.startswith('tcp:') and",
            "                    any(tok in err_msg for tok in ('10049', '10051', '10053', '10065',",
            "                                                   'eaddrnotavail', 'enetunreach',",
            "                                                   'ehostunreach', 'not valid in its context')))",
            '                if attempt == 0 and (is_warmup_drop or is_addr_rot) and not stop.is_set():',
            '                    addr_gen = self.addr_gen',
            '                    wait_s = 1.8 if is_addr_rot else DISCOVER_WARMUP_RETRY_S',
            "                    logging.info('a receiver at %s hit %s on /Discover; retrying in %d ms',",
            '                                 peer.address,',
            "                                 'local address rotation' if is_addr_rot else 'warmup drop',",
            '                                 int(wait_s * 1000))',
            '                    if not stop.wait(wait_s):',
            '                        if callable(sync_fn):',
            '                            sync_fn()',
            '                        addr_gen = self.addr_gen',
            '                        continue',
            '                    found = False',
            '                    break',
            "                logging.info('a receiver at %s does not answer yet: %s', peer.address, error)",
            '                found = False',
            "                if not stop.is_set() and ('10061' in err_msg or 'refused' in err_msg):",
            "                    pulsed = bool(self.repulse_beacon('refused'))",
            '                break',
            '        with self._lock:',
            '            peer.probing = False',
            '            # None is a receiver that keeps its name for those it knows, or',
            '            # would not have our certificate at all.',
            '            peer.shy = found is None',
            '            if not found and self._addr_gen != addr_gen:',
            '                # The local address rotated mid-probe: probe again at once.',
            '                peer.fail_count = 0',
            '                peer.next_probe = 0.0',
            '            elif found:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + PROBE_PAUSE_SECONDS',
            '            elif peer.shy:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + UNWILLING_PAUSE_SECONDS',
            '            elif pulsed:',
            '                peer.fail_count = 0',
            '                peer.next_probe = time.monotonic() + REPULSE_PROBE_WAIT_S',
            '            else:',
            "                peer.fail_count = getattr(peer, 'fail_count', 0) + 1",
            '                b_idx = min(peer.fail_count - 1, len(UNREACHABLE_BACKOFF_SECONDS) - 1)',
            '                peer.next_probe = time.monotonic() + UNREACHABLE_BACKOFF_SECONDS[b_idx]',
        ]),
    ),
    (
        NL.join([
            '            retry_deadline = time.monotonic() + 12.0',
            '            ask_drops = 0',
            '            def deliver_once(target):',
            '                if urls:',
            '                    return sender.deliver_urls(target.address, target.port, scope, self.context,',
            '                                               self.settings.name, urls, watch)',
            '                if file_icon:',
            '                    return sender.deliver(target.address, target.port, scope, self.context,',
            '                                          self.settings.name, files, watch, file_icon=file_icon)',
            '                return sender.deliver(target.address, target.port, scope, self.context,',
            '                                      self.settings.name, files, watch)',
            '            while True:',
            '                try:',
            '                    outcome = deliver_once(peer)',
            '                    break',
            '                except (ConnectionRefusedError, TimeoutError,',
            '                        http.client.RemoteDisconnected, ConnectionResetError) as error:',
            '                    if watch.cancelled or watch.was_accepted:',
            '                        raise',
            '                    is_ask_drop = isinstance(error, (http.client.RemoteDisconnected,',
            '                                                     ConnectionResetError))',
            '                    if not is_ask_drop and watch.reached:',
            '                        raise',
            '                    if is_ask_drop and ask_drops < 3 and time.monotonic() < retry_deadline:',
            '                        ask_drops += 1',
            "                        logging.info('receiver closed connection before /Ask response (%s); '",
            "                                     'retrying (%d/3)', error or type(error).__name__, ask_drops)",
            "                        self.looking.repulse_beacon('send_refused')",
            '                        self.looking.keep_alive(watch.peer_key, 6.0)',
            '                        watch._connection = None',
            '                        time.sleep(1.5)',
            '                        if watch.cancelled:',
            '                            raise',
            '                        fresh = self.looking.peer(watch.peer_key)',
            '                        if fresh is not None:',
            '                            peer = fresh',
            '                        continue',
            '                    is_refused = isinstance(error, ConnectionRefusedError)',
            '                    if is_refused and time.monotonic() < retry_deadline:',
            "                        self.looking.repulse_beacon('send_refused')",
            '                        self.looking.keep_alive(watch.peer_key, 6.0)',
            '                        time.sleep(1.5)',
            '                        if watch.cancelled:',
            '                            raise',
            '                        fresh = self.looking.peer(watch.peer_key)',
            '                        if fresh is not None:',
            '                            peer = fresh',
            '                        continue',
            '                    if is_ask_drop:',
            '                        raise',
        ]),
        NL.join([
            '            started = time.monotonic()',
            '            retry_deadline = started + 12.0',
            '            hard_deadline = started + 35.0',
            '            ask_drops = 0',
            '            addr_rot_retries = 0',
            '            def deliver_once(target):',
            '                if urls:',
            '                    return sender.deliver_urls(target.address, target.port, scope, self.context,',
            '                                               self.settings.name, urls, watch)',
            '                if file_icon:',
            '                    return sender.deliver(target.address, target.port, scope, self.context,',
            '                                          self.settings.name, files, watch, file_icon=file_icon)',
            '                return sender.deliver(target.address, target.port, scope, self.context,',
            '                                      self.settings.name, files, watch)',
            '            while True:',
            "                sync_fn = getattr(self.looking, 'sync_local_address', None)",
            '                if callable(sync_fn):',
            '                    sync_fn()',
            "                raw_gen = getattr(self.looking, 'addr_gen', 0)",
            '                addr_gen = raw_gen if isinstance(raw_gen, int) else 0',
            '                try:',
            '                    outcome = deliver_once(peer)',
            '                    break',
            '                except (ConnectionRefusedError, TimeoutError,',
            '                        http.client.RemoteDisconnected, ConnectionResetError, OSError) as error:',
            '                    if watch.cancelled or watch.was_accepted:',
            '                        raise',
            '                    if callable(sync_fn):',
            '                        sync_fn()',
            "                    cur_raw_gen = getattr(self.looking, 'addr_gen', 0)",
            '                    cur_gen = cur_raw_gen if isinstance(cur_raw_gen, int) else 0',
            '                    rotated = (cur_gen != addr_gen)',
            '                    is_addr_rot = (not watch.was_accepted and (',
            '                        _is_local_addr_rotation_error(error) or',
            '                        (rotated and isinstance(error, (TimeoutError, OSError)))))',
            '                    is_ask_drop = isinstance(error, (http.client.RemoteDisconnected,',
            '                                                     ConnectionResetError))',
            '                    if not (is_addr_rot or is_ask_drop or isinstance(error, (ConnectionRefusedError, TimeoutError))):',
            '                        raise',
            '                    if not (is_ask_drop or is_addr_rot) and watch.reached:',
            '                        raise',
            '                    now = time.monotonic()',
            '                    if is_addr_rot and addr_rot_retries < 3 and now < hard_deadline:',
            '                        addr_rot_retries += 1',
            "                        pulsed = bool(self.looking.repulse_beacon('send_rotated'))",
            '                        self.looking.keep_alive(watch.peer_key, 15.0)',
            '                        retry_deadline = min(hard_deadline, max(retry_deadline, now + (12.0 if pulsed else 8.0)))',
            "                        logging.info('local AWDL address rotated during connect (%s); retrying (%d/3, pulsed=%s)',",
            '                                     error, addr_rot_retries, pulsed)',
            '                        watch._connection = None',
            '                        time.sleep(3.5 if pulsed else 1.8)',
            '                        if watch.cancelled:',
            '                            raise',
            '                        fresh = self.looking.peer(watch.peer_key)',
            '                        if fresh is not None:',
            '                            peer = fresh',
            '                        continue',
            '                    if is_addr_rot:',
            '                        raise',
            '                    if is_ask_drop and ask_drops < 3 and now < retry_deadline:',
            '                        ask_drops += 1',
            "                        logging.info('receiver closed connection before /Ask response (%s); '",
            "                                     'retrying (%d/3)', error or type(error).__name__, ask_drops)",
            "                        pulsed = bool(self.looking.repulse_beacon('send_refused'))",
            '                        if pulsed:',
            '                            retry_deadline = min(hard_deadline, max(retry_deadline, now + 12.0))',
            '                        self.looking.keep_alive(watch.peer_key, 6.0)',
            '                        watch._connection = None',
            '                        time.sleep(1.5)',
            '                        if watch.cancelled:',
            '                            raise',
            '                        fresh = self.looking.peer(watch.peer_key)',
            '                        if fresh is not None:',
            '                            peer = fresh',
            '                        continue',
            '                    is_refused = isinstance(error, ConnectionRefusedError)',
            '                    if is_refused and now < retry_deadline:',
            "                        pulsed = bool(self.looking.repulse_beacon('send_refused'))",
            '                        if pulsed:',
            '                            retry_deadline = min(hard_deadline, max(retry_deadline, now + 12.0))',
            '                        self.looking.keep_alive(watch.peer_key, 6.0)',
            '                        time.sleep(1.5)',
            '                        if watch.cancelled:',
            '                            raise',
            '                        fresh = self.looking.peer(watch.peer_key)',
            '                        if fresh is not None:',
            '                            peer = fresh',
            '                        continue',
            '                    if is_ask_drop:',
            '                        raise',
        ]),
    ),
    (
        NL.join([
            '        self.looking.receiving_for = self.incoming.receiving_for',
            '        self.sending = Sending(events, self.settings, self.looking, self.looking.context)',
            '        self.stopping = threading.Event()',
            '        self.scope = None',
            '        self._lock = threading.Lock()',
        ]),
        NL.join([
            '        self.looking.receiving_for = self.incoming.receiving_for',
            '        self.looking.sync_local_address = self.sync_local_address',
            '        self.sending = Sending(events, self.settings, self.looking, self.looking.context)',
            '        self.stopping = threading.Event()',
            '        self.scope = None',
            '        self._lock = threading.Lock()',
            '        self._link_poll_lock = threading.Lock()',
            '        self._link_current = None',
            '        self._next_bind = 0.0',
        ]),
    ),
    (
        NL.join([
            '    def _watch_link(self):',
            '        current = None',
            '        next_bind = 0.0',
            '        while not self.stopping.is_set():',
            '            found = self._found()',
            '            if found != current:',
            '                with self._lock:',
            '                    self.receiving.stop()',
            '                    self.scope = found[0] if found else None',
            '                    self.looking.link(self.scope)',
            '                current = found',
            '                next_bind = 0.0',
            "                self.events.say('link', up=bool(found))",
            '            if found and not self.receiving.server and time.monotonic() >= next_bind:',
            '                next_bind = time.monotonic() + BIND_RETRY_SECONDS',
            '                self.receiving.start(*found)',
            '            self.stopping.wait(LINK_POLL_SECONDS)',
        ]),
        NL.join([
            '    def sync_local_address(self):',
            '        """Synchronously reconcile same-ifIndex IPv6 rotation before/after connect."""',
            '        if self.stopping.is_set() or self.loopback:',
            '            return False',
            '        with self._link_poll_lock:',
            '            current = self._link_current',
            '            if not current:',
            '                return False',
            '            found = self._found()',
            '            if not found or found == current or found[0] != current[0]:',
            '                return False',
            '            with self._lock:',
            '                # Update Browser self-filter BEFORE Announcer multicasts CACHE_FLUSH',
            '                # from the new IPv6 so Winsock loopback never lists us as a peer.',
            '                self.looking.on_local_address_changed(found[1])',
            '                if not self.receiving.update_address(*found):',
            '                    self._next_bind = 0.0',
            '            self._link_current = found',
            '            return True',
            '',
            '    def _watch_link(self):',
            '        self._link_current = None',
            '        self._next_bind = 0.0',
            '        while not self.stopping.is_set():',
            '            link_event = None',
            '            to_start = None',
            '            with self._link_poll_lock:',
            '                found = self._found()',
            '                current = self._link_current',
            '                if found != current:',
            '                    same_iface = bool(current and found and found[0] == current[0])',
            '                    if same_iface:',
            '                        with self._lock:',
            '                            self.looking.on_local_address_changed(found[1])',
            '                            if not self.receiving.update_address(*found):',
            '                                self._next_bind = 0.0',
            '                        self._link_current = found',
            '                    else:',
            '                        with self._lock:',
            '                            self.receiving.stop()',
            '                            self.scope = found[0] if found else None',
            '                            self.looking.link(self.scope)',
            '                        self._link_current = found',
            '                        self._next_bind = 0.0',
            '                        link_event = bool(found)',
            '                if found and not self.receiving.server and time.monotonic() >= self._next_bind:',
            '                    self._next_bind = time.monotonic() + BIND_RETRY_SECONDS',
            '                    to_start = found',
            '            if link_event is not None:',
            "                self.events.say('link', up=link_event)",
            '            if to_start is not None:',
            '                self.receiving.start(*to_start)',
            '                with self._link_poll_lock:',
            '                    if (self._link_current and self._link_current != to_start',
            '                            and self._link_current[0] == to_start[0]):',
            '                        with self._lock:',
            '                            self.receiving.update_address(*self._link_current)',
            '            self.stopping.wait(LINK_POLL_SECONDS)',
        ]),
    ),
], 'def on_local_address_changed(self, address=None):', 'same-ifIndex IPv6 rotation tolerance + live address sync')

# Active-transfer TCP keepalive (SIO_KEEPALIVE_VALS) + 45 s /Upload read idle
# timeout + clean disconnect handling (including Windows WSAENETRESET 10052 and
# ssl.SSLError, without misreporting them as HTTP 507 storage failures).
_hook('transfer.py', [
    (
        'READ_IDLE_TIMEOUT_SECONDS = 120  # nekodrop: survive an AWDL stall in a large upload' + NL,
        'READ_IDLE_TIMEOUT_SECONDS = 120  # nekodrop: survive an AWDL stall in a large upload' + NL +
        '# Tighter active-upload read idle timeout (aligned with iOS ~45 s AirDrop timeout)' + NL +
        '# while READ_IDLE_TIMEOUT_SECONDS stays 120 s for idle keep-alive sockets.' + NL +
        'UPLOAD_READ_IDLE_TIMEOUT_SECONDS = 45' + NL,
    ),
], 'UPLOAD_READ_IDLE_TIMEOUT_SECONDS = 45', 'active /Upload 45 s read idle timeout constant')

_hook('receiver.py', [
    (
        'class HandshakeFailed(Exception):' + NL,
        'UPLOAD_KEEPALIVE_IDLE_MS = 5000' + NL +
        'UPLOAD_KEEPALIVE_INTERVAL_MS = 1500' + NL +
        '_DISCONNECT_WINERRORS = frozenset({10050, 10051, 10052, 10053, 10054, 10057, 10058, 10065})' + NL +
        '_DISCONNECT_ERRNOS = frozenset({' + NL +
        "    getattr(errno, name, None) for name in (" + NL +
        "        'ENETDOWN', 'ENETUNREACH', 'ENETRESET', 'ECONNABORTED'," + NL +
        "        'ECONNRESET', 'ENOTCONN', 'ESHUTDOWN', 'EHOSTUNREACH'," + NL +
        '    )' + NL +
        '} - {None})' + NL +
        '' + NL +
        '' + NL +
        'def _is_socket_disconnect(error):' + NL +
        '    """True for network/TLS disconnect OSErrors including Windows WSAENETRESET (10052)."""' + NL +
        '    if isinstance(error, (ConnectionError, ssl.SSLError)):' + NL +
        '        return True' + NL +
        "    if getattr(error, 'winerror', None) in _DISCONNECT_WINERRORS:" + NL +
        '        return True' + NL +
        "    return getattr(error, 'errno', None) in _DISCONNECT_ERRNOS" + NL +
        '' + NL +
        '' + NL +
        'def _set_tcp_keepalive(sock, enable, idle_ms=UPLOAD_KEEPALIVE_IDLE_MS,' + NL +
        '                       interval_ms=UPLOAD_KEEPALIVE_INTERVAL_MS):' + NL +
        '    """Toggle kernel TCP keepalive probes during an active /Upload."""' + NL +
        '    try:' + NL +
        "        if hasattr(socket, 'SIO_KEEPALIVE_VALS') and hasattr(sock, 'ioctl'):" + NL +
        '            vals = (1, int(idle_ms), int(interval_ms)) if enable else (0, 0, 0)' + NL +
        '            sock.ioctl(socket.SIO_KEEPALIVE_VALS, vals)' + NL +
        "        elif hasattr(sock, 'setsockopt'):" + NL +
        '            sock.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1 if enable else 0)' + NL +
        '    except (OSError, TypeError, ValueError):' + NL +
        '        pass' + NL +
        '' + NL +
        '' + NL +
        'class HandshakeFailed(Exception):' + NL,
    ),
    (
        '    def upload_failed(self, token, reason):' + NL +
        '        pass' + NL,
        '    def upload_failed(self, token, reason):' + NL +
        '        pass' + NL +
        '' + NL +
        '    def discovered(self, address):' + NL +
        '        pass' + NL,
    ),
    (
        '        if isinstance(sys.exc_info()[1], (ConnectionError, ssl.SSLEOFError, HandshakeFailed)):' + NL,
        '        exc = sys.exc_info()[1]' + NL +
        '        if isinstance(exc, HandshakeFailed) or _is_socket_disconnect(exc):' + NL,
    ),
    (
        NL.join([
            "        if self.path == '/Discover':",
            '            status_code = 200 if nekodrop_identity.is_contact(sender_record) else 100',
            '            self.answer(self.identity_plist(status_code=status_code))',
        ]),
        NL.join([
            "        if self.path == '/Discover':",
            "            cb = getattr(self.server.watcher, 'discovered', None)",
            '            if callable(cb):',
            '                cb(self.client_address[0])',
            '            status_code = 200 if nekodrop_identity.is_contact(sender_record) else 100',
            '            self.answer(self.identity_plist(status_code=status_code))',
        ]),
    ),
    (
        NL.join([
            '        deadline = transfer.ReadDeadline()',
            '        plan = None',
            '        refused = None',
            '        try:',
        ]),
        NL.join([
            '        deadline = transfer.ReadDeadline()',
            '        deadline.idle_seconds = min(transfer.READ_IDLE_TIMEOUT_SECONDS, transfer.UPLOAD_READ_IDLE_TIMEOUT_SECONDS)',
            '        plan = None',
            '        refused = None',
            '        disconnected = None',
            '        try:',
            '            try:',
            '                self.request.settimeout(deadline.idle_seconds)',
            '            except OSError:',
            '                pass',
            '            _set_tcp_keepalive(self.request, True)',
        ]),
    ),
    (
        NL.join([
            '        except transfer.RequestBodyError as error:',
            '            refused = error.status, str(error)',
            '        except OSError as error:',
            "            refused = 507, f'storage failed: {error}'",
            '        except Exception as error:',
            "            refused = 422, f'upload is not a valid bounded DVZip archive: {error}'",
            '        finally:',
            '            if bind_abort:',
            '                bind_abort(token, None)',
            '            transfer.UPLOAD_SLOTS.release()',
            "            if not getattr(token, 'cancelled', False):",
            '                try:',
            '                    self.request.settimeout(transfer.READ_IDLE_TIMEOUT_SECONDS)',
            '                except OSError:',
            '                    pass',
            "        if getattr(token, 'cancelled', False):",
            "            logging.info('upload %s: cancelled locally', tid)",
            "            watcher.upload_failed(token, 'cancelled')",
            '            self.close_connection = True',
            '            return',
            '        if refused:',
            '            watcher.upload_failed(token, refused[1])',
            '            self.reject(*refused)',
            '            return',
        ]),
        NL.join([
            '        except transfer.RequestBodyError as error:',
            '            refused = error.status, str(error)',
            '        except OSError as error:',
            '            if _is_socket_disconnect(error):',
            "                disconnected = f'upload {tid}: connection lost ({error})'",
            '            else:',
            "                refused = 507, f'storage failed: {error}'",
            '        except Exception as error:',
            "            refused = 422, f'upload is not a valid bounded DVZip archive: {error}'",
            '        finally:',
            '            if bind_abort:',
            '                bind_abort(token, None)',
            '            transfer.UPLOAD_SLOTS.release()',
            '            _set_tcp_keepalive(self.request, False)',
            "            if not getattr(token, 'cancelled', False):",
            '                try:',
            '                    self.request.settimeout(transfer.READ_IDLE_TIMEOUT_SECONDS)',
            '                except OSError:',
            '                    pass',
            "        if getattr(token, 'cancelled', False):",
            "            logging.info('upload %s: cancelled locally', tid)",
            "            watcher.upload_failed(token, 'cancelled')",
            '            self.close_connection = True',
            '            return',
            '        if disconnected:',
            "            logging.warning('%s aborted: %s', self.path, disconnected)",
            '            watcher.upload_failed(token, disconnected)',
            '            self.close_connection = True',
            '            return',
            '        if refused:',
            '            watcher.upload_failed(token, refused[1])',
            '            self.reject(*refused)',
            '            return',
        ]),
    ),
], 'def _is_socket_disconnect(', 'upload TCP keepalive + 45 s idle timeout + clean disconnect + /Discover hook')

_hook('sender.py', [
    (
        NL.join([
            '            for opt in ((socket.IPPROTO_TCP, socket.TCP_NODELAY, 1),',
            '                        (socket.SOL_SOCKET, socket.SO_SNDBUF, 4 * 1024 * 1024),',
            '                        (socket.SOL_SOCKET, socket.SO_RCVBUF, 4 * 1024 * 1024)):',
            '                try:',
            '                    sock.setsockopt(*opt)',
            '                except OSError:',
            '                    pass',
        ]),
        NL.join([
            '            for opt in ((socket.IPPROTO_TCP, socket.TCP_NODELAY, 1),',
            '                        (socket.SOL_SOCKET, socket.SO_SNDBUF, 4 * 1024 * 1024),',
            '                        (socket.SOL_SOCKET, socket.SO_RCVBUF, 4 * 1024 * 1024)):',
            '                try:',
            '                    sock.setsockopt(*opt)',
            '                except OSError:',
            '                    pass',
            "            if hasattr(socket, 'SIO_KEEPALIVE_VALS') and hasattr(sock, 'ioctl'):",
            '                try:',
            '                    sock.ioctl(socket.SIO_KEEPALIVE_VALS, (1, 8000, 2000))',
            '                except (OSError, TypeError, ValueError):',
            '                    pass',
        ]),
    ),
], 'SIO_KEEPALIVE_VALS, (1, 8000, 2000)', 'outbound /Ask and /Upload kernel TCP keepalive')

# Hidden-window inbound discovery guard: when Looking is OFF (window closed) and
# a peer repeats _airdrop._tcp.local mDNS queries across >= 0.30 s without
# connecting to our receiver port (filtering initial 5-50 ms mDNSResponder bursts
# and suppressing during active receive, pending /Ask, or outbound send), schedule
# one staggered multicast+unicast mDNS repeat and one bounded 3.8 s unicast TCP
# probe (no BLE) so awdld's black-hole watchdog can heal an idle Apple N1 black
# hole and sync the rotated AAAA even when the user never opens the send window.
_hook('engine.py', [
    (
        'BEACON_RESUME_AFTER_S = 5.0  # nekodrop: quiet time before it comes back' + NL,
        'BEACON_RESUME_AFTER_S = 5.0  # nekodrop: quiet time before it comes back' + NL +
        'INBOUND_QUERY_MIN_GAP_S = 0.30' + NL +
        'INBOUND_QUERY_WINDOW_S = 10.0' + NL +
        'INBOUND_CONNECT_FRESH_S = 10.0' + NL +
        'INBOUND_REANNOUNCE_COOLDOWN_S = 4.0' + NL +
        'INBOUND_BH_PROBE_COOLDOWN_S = 15.0' + NL +
        'INBOUND_BH_PROBE_TIMEOUT_S = 3.8' + NL +
        'INBOUND_BH_MAX_CONCURRENT = 2' + NL +
        'INBOUND_PEER_CACHE_MAX = 64' + NL,
    ),
    (
        "        self._keys = (f'r{number}' for number in itertools.count(1))" + NL,
        "        self._keys = (f'r{number}' for number in itertools.count(1))" + NL +
        '        self.on_inbound_connect = lambda address: None' + NL,
    ),
    (
        NL.join([
            '    def asked(self, ask, address, left):',
            '        urls = transfer.extract_web_links(ask)',
        ]),
        NL.join([
            '    def discovered(self, address):',
            '        try:',
            '            self.on_inbound_connect(address)',
            '        except Exception:',
            '            pass',
            '',
            '    def asked(self, ask, address, left):',
            '        try:',
            '            self.on_inbound_connect(address)',
            '        except Exception:',
            '            pass',
            '        urls = transfer.extract_web_links(ask)',
        ]),
    ),
    (
        NL.join([
            '    def receiving_for(self):',
            '        """Seconds since files started coming in, or None when none are."""',
            '        with self._lock:',
            '            if not self._active or self._receiving_since is None:',
            '                return None',
            '            return time.monotonic() - self._receiving_since',
        ]),
        NL.join([
            '    def receiving_for(self):',
            '        """Seconds since files started coming in, or None when none are."""',
            '        with self._lock:',
            '            if not self._active or self._receiving_since is None:',
            '                return None',
            '            return time.monotonic() - self._receiving_since',
            '',
            '    def is_busy(self):',
            '        """True while an /Ask prompt is awaiting user answer or an upload is streaming."""',
            '        with self._lock:',
            '            return bool(self._active or self._waiting)',
        ]),
    ),
    (
        NL.join([
            '    def cancel(self, key):',
            '        with self._lock:',
            '            watch = self._watches.get(key)',
            '        if watch:',
            '            watch.cancel()',
        ]),
        NL.join([
            '    def has_active(self):',
            '        """True while any outbound transfer is active (even if window was closed)."""',
            '        with self._lock:',
            '            return bool(self._watches)',
            '',
            '    def cancel(self, key):',
            '        with self._lock:',
            '            watch = self._watches.get(key)',
            '        if watch:',
            '            watch.cancel()',
        ]),
    ),
    (
        NL.join([
            '        self.announcer = None',
            '        self.beacon = None  # nekodrop: advertised while receiving',
            '        self._said = None',
        ]),
        NL.join([
            '        self.announcer = None',
            '        self.beacon = None  # nekodrop: advertised while receiving',
            '        self._said = None',
            '        self.is_looking = lambda: False',
            '        self.has_active_transfer = lambda: False',
            '        self.sync_local_address = lambda: False',
            '        self._inbound_lock = threading.Lock()',
            '        self._last_peer_connect = {}',
            '        self._query_times = {}',
            '        self._last_reannounce = {}',
            '        self._last_bh_probe = {}',
            '        self._bh_probing = set()',
            '        self._inbound_stop = threading.Event()',
        ]),
    ),
    (
        NL.join([
            '                self.announcer = mdns.Announcer(',
            "                    mdns.Service(receiver.SERVICE_TYPE, service_id, f'{service_id}.local',",
            "                                 address, self.settings.port, f'flags={self.settings.flags}'),",
            '                    index)',
            '                self.announcer.start()',
        ]),
        NL.join([
            '                with self._inbound_lock:',
            '                    self._inbound_stop.set()',
            '                    self._inbound_stop = threading.Event()',
            '                    self._last_peer_connect.clear()',
            '                    self._query_times.clear()',
            '                    self._last_reannounce.clear()',
            '                    self._last_bh_probe.clear()',
            '                self.announcer = mdns.Announcer(',
            "                    mdns.Service(receiver.SERVICE_TYPE, service_id, f'{service_id}.local',",
            "                                 address, self.settings.port, f'flags={self.settings.flags}'),",
            '                    index)',
            '                self.announcer.on_query = self._on_mdns_query',
            '                self.announcer.start()',
        ]),
    ),
    (
        NL.join([
            '    def stop(self, reason=None):',
            '        if self.beacon:',
        ]),
        NL.join([
            '    @staticmethod',
            '    def _canon_ip(address):',
            '        ip = mdns._parse_ipv6(address)',
            '        if ip is not None:',
            '            return str(ip)',
            "        return str(address or '').split('%')[0].strip().lower()",
            '',
            '    @staticmethod',
            '    def _prune_peer_map(mapping, now, ttl):',
            '        if len(mapping) < INBOUND_PEER_CACHE_MAX:',
            '            return',
            '        for k in [k for k, t in list(mapping.items()) if now - t > ttl]:',
            '            mapping.pop(k, None)',
            '        while len(mapping) >= INBOUND_PEER_CACHE_MAX:',
            '            oldest = min(mapping, key=mapping.get)',
            '            mapping.pop(oldest, None)',
            '',
            '    def note_inbound_connect(self, address):',
            '        norm = self._canon_ip(address)',
            '        if not norm:',
            '            return',
            '        now = time.monotonic()',
            '        with self._inbound_lock:',
            '            self._prune_peer_map(self._last_peer_connect, now, INBOUND_CONNECT_FRESH_S * 3)',
            '            self._last_peer_connect[norm] = now',
            '            self._query_times.pop(norm, None)',
            '            self._last_reannounce.pop(norm, None)',
            '            self._last_bh_probe.pop(norm, None)',
            '',
            '    def _on_mdns_query(self, sender_ip, asked):',
            '        stop_ev = self._inbound_stop',
            '        if stop_ev.is_set() or self.has_active_transfer():',
            '            return',
            '        if not any(name == receiver.SERVICE_TYPE or rtype in (mdns.TYPE_PTR, mdns.TYPE_SRV, mdns.TYPE_TXT, mdns.TYPE_AAAA) for name, rtype in asked):',
            '            return',
            '        norm = self._canon_ip(sender_ip)',
            '        if not norm:',
            '            return',
            '        now = time.monotonic()',
            '        do_reannounce = False',
            '        do_probe = False',
            '        scope = self.settings.interface_index',
            '        ann = self.announcer',
            '        with self._inbound_lock:',
            '            stop_ev = self._inbound_stop',
            '            if stop_ev.is_set():',
            '                return',
            "            if now - self._last_peer_connect.get(norm, float('-inf')) < INBOUND_CONNECT_FRESH_S:",
            '                return',
            '            first_q = self._query_times.get(norm)',
            '            self._prune_peer_map(self._query_times, now, INBOUND_QUERY_WINDOW_S * 3)',
            '            if first_q is None or (now - first_q) > INBOUND_QUERY_WINDOW_S:',
            '                self._query_times[norm] = now',
            '                return',
            '            if (now - first_q) < INBOUND_QUERY_MIN_GAP_S:',
            '                return',
            '            self._query_times[norm] = now',
            "            if now - self._last_reannounce.get(norm, float('-inf')) >= INBOUND_REANNOUNCE_COOLDOWN_S:",
            '                self._prune_peer_map(self._last_reannounce, now, INBOUND_REANNOUNCE_COOLDOWN_S * 2)',
            '                self._last_reannounce[norm] = now',
            '                do_reannounce = True',
            '            if (not self.is_looking() and norm not in self._bh_probing',
            '                    and len(self._bh_probing) < INBOUND_BH_MAX_CONCURRENT',
            "                    and now - self._last_bh_probe.get(norm, float('-inf')) >= INBOUND_BH_PROBE_COOLDOWN_S",
            '                    and scope):',
            '                self._prune_peer_map(self._last_bh_probe, now, INBOUND_BH_PROBE_COOLDOWN_S * 2)',
            '                self._bh_probing.add(norm)',
            '                self._last_bh_probe[norm] = now',
            '                do_probe = True',
            '        if do_reannounce and ann is not None and not stop_ev.is_set():',
            '            u_target = (norm, mdns.PORT, 0, scope) if scope else None',
            '            ann.schedule_reannounce(0.13, unicast_target=u_target)',
            '        if do_probe:',
            '            threading.Thread(target=self._probe_inbound_blackhole, args=(norm, scope, stop_ev, ann),',
            "                             name='inbound-bh-probe', daemon=True).start()",
            '',
            '    def _probe_inbound_blackhole(self, peer_ip, scope, stop_ev=None, ann=None):',
            "        logging.info('inbound guard: %s repeated mDNS queries while idle; checking unicast reachability', peer_ip)",
            '        if stop_ev is None:',
            '            stop_ev = self._inbound_stop',
            '        sock = None',
            '        need_sync = False',
            '        try:',
            '            if stop_ev.is_set() or self.is_looking() or self.has_active_transfer():',
            '                return',
            '            sock = socket.socket(socket.AF_INET6, socket.SOCK_STREAM)',
            '            sock.settimeout(INBOUND_BH_PROBE_TIMEOUT_S)',
            '            sock.connect((peer_ip, 8770, 0, scope))',
            "            logging.info('inbound guard: %s reachable (tcp:8770 open)', peer_ip)",
            '        except ConnectionRefusedError:',
            "            logging.info('inbound guard: %s reachable (tcp:8770 refused/RST)', peer_ip)",
            '        except TimeoutError:',
            '            need_sync = True',
            "            logging.info('inbound guard: %s timed out after %.1fs (watchdog may have rotated MAC)', peer_ip, INBOUND_BH_PROBE_TIMEOUT_S)",
            '        except OSError as error:',
            '            if _is_local_addr_rotation_error(error):',
            '                need_sync = True',
            "                logging.info('inbound guard: local address rotated during probe of %s (%s)', peer_ip, error)",
            '            else:',
            "                logging.info('inbound guard: probe of %s ended (%s)', peer_ip, error)",
            '        finally:',
            '            if sock is not None:',
            '                with contextlib.suppress(OSError):',
            '                    sock.close()',
            '            with self._inbound_lock:',
            '                self._bh_probing.discard(peer_ip)',
            '        if need_sync and not stop_ev.is_set() and not self.has_active_transfer():',
            "            sync_fn = getattr(self, 'sync_local_address', None)",
            '            if callable(sync_fn):',
            '                sync_fn()',
            '            cur_ann = self.announcer',
            '            if cur_ann is not None and (ann is None or cur_ann is ann) and not stop_ev.is_set():',
            '                u_target = (peer_ip, mdns.PORT, 0, scope) if scope else None',
            '                cur_ann.schedule_reannounce(0.45, unicast_target=u_target)',
            '',
            '    def stop(self, reason=None):',
            '        with self._inbound_lock:',
            '            self._inbound_stop.set()',
            '            self._last_peer_connect.clear()',
            '            self._query_times.clear()',
            '            self._last_reannounce.clear()',
            '            self._last_bh_probe.clear()',
            '        if self.beacon:',
        ]),
    ),
    (
        NL.join([
            '        self.looking.sync_local_address = self.sync_local_address',
            '        self.sending = Sending(events, self.settings, self.looking, self.looking.context)',
        ]),
        NL.join([
            '        self.looking.sync_local_address = self.sync_local_address',
            '        self.sending = Sending(events, self.settings, self.looking, self.looking.context)',
            '        self.incoming.on_inbound_connect = self.receiving.note_inbound_connect',
            '        self.receiving.is_looking = self.looking.wanted.is_set',
            '        self.receiving.has_active_transfer = lambda: self.incoming.is_busy() or self.sending.has_active()',
            '        self.receiving.sync_local_address = self.sync_local_address',
        ]),
    ),
], 'unicast_target=u_target', 'hidden-window inbound mDNS re-announce + Apple N1 black-hole unicast check')
