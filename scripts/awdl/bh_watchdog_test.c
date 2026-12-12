/* SPDX-License-Identifier: GPL-3.0-or-later */
/* Deterministic unit & randomized-sequence invariant tests for bh_watchdog.h. */
#include <stdint.h>
#include <stdio.h>
#include <string.h>

#include "bh_watchdog.h"

static int failures;

static void expect(int ok, const char *what) {
	if (!ok) {
		fprintf(stderr, "FAIL: %s\n", what);
		failures++;
	}
}

int main(void) {
	const uint8_t peer_a[6] = {0x4e, 0xa6, 0x2c, 0x07, 0x85, 0x30};
	const uint8_t peer_b[6] = {0x62, 0x11, 0x22, 0x33, 0x44, 0x55};
	struct bh_watchdog wd;

	/* 1. Cold/idle black hole: TCP SYN at 0s, 1s, 3s while peer MIFs advance -> fires at 3s */
	bh_watchdog_init(&wd, 1);
	expect(bh_watchdog_on_tx(&wd, peer_a, 10000000ULL, 10000000ULL, -45) == 0,
	       "tx #1 at t=0 does not fire");
	expect(bh_watchdog_on_tx(&wd, peer_a, 11000000ULL, 10950000ULL, -45) == 0,
	       "tx #2 at t=1s does not fire");
	expect(bh_watchdog_on_tx(&wd, peer_a, 13000000ULL, 12950000ULL, -45) == 1,
	       "tx #3 at t=3s with advancing peer MIF fires rotation");
	expect(wd.trigger_tx == 3u && wd.trigger_elapsed_us == 3000000ULL,
	       "trigger snapshot records count and elapsed");
	bh_watchdog_note_rotated(&wd, 13000000ULL);
	expect(wd.rotate_count == 1u, "rotate_count increments on success");

	/* 2. Anti-flap 15 s cooldown: immediate post-rotation silence does NOT re-fire */
	for (uint64_t t = 14000000ULL; t <= 27000000ULL; t += 1000000ULL) {
		expect(bh_watchdog_on_tx(&wd, peer_a, t, t - 50000ULL, -45) == 0,
		       "cooldown suppresses rotation for 15s");
	}
	/* After 15 s cooldown (t=28.5s), sustained unanswered TX can fire again */
	expect(bh_watchdog_on_tx(&wd, peer_a, 28500000ULL, 28450000ULL, -45) == 1,
	       "rotation allowed again once 15s cooldown elapses");
	bh_watchdog_note_rotated(&wd, 28500000ULL);

	/* 3. Asleep / out-of-range peer (peer_last_action_us frozen) NEVER triggers rotation */
	bh_watchdog_init(&wd, 1);
	for (uint64_t t = 50000000ULL; t <= 60000000ULL; t += 500000ULL) {
		expect(bh_watchdog_on_tx(&wd, peer_a, t, 49900000ULL, -45) == 0,
		       "frozen peer action timestamp never triggers rotation");
	}

	/* 4. Normal reply (bh_watchdog_on_rx) resets burst and protects active transfers */
	bh_watchdog_init(&wd, 1);
	bh_watchdog_on_rx(&wd, 100000000ULL);
	/* 4 TX over 4.5 s right after RX must NOT trigger (active threshold is 5 TX / 6.0 s) */
	expect(bh_watchdog_on_tx(&wd, peer_a, 101000000ULL, 100950000ULL, -48) == 0, "active tx #1");
	expect(bh_watchdog_on_tx(&wd, peer_a, 102000000ULL, 101950000ULL, -48) == 0, "active tx #2");
	expect(bh_watchdog_on_tx(&wd, peer_a, 103500000ULL, 103450000ULL, -48) == 0, "active tx #3");
	expect(bh_watchdog_on_tx(&wd, peer_a, 105500000ULL, 105450000ULL, -48) == 0,
	       "transient 4.5s RF dip during active transfer does NOT kill socket");
	/* Sustained 6.0s + 5 TX during active session DOES heal */
	expect(bh_watchdog_on_tx(&wd, peer_a, 107100000ULL, 107050000ULL, -48) == 1,
	       "sustained 6s active-session black hole does trigger rotation");

	/* 5. Failure backoff: failed rotation does NOT consume 15s cooldown, backs off 5s */
	bh_watchdog_init(&wd, 1);
	bh_watchdog_on_tx(&wd, peer_a, 20000000ULL, 20000000ULL, -50);
	bh_watchdog_on_tx(&wd, peer_a, 21000000ULL, 21000000ULL, -50);
	expect(bh_watchdog_on_tx(&wd, peer_a, 23000000ULL, 23000000ULL, -50) == 1, "initial trigger");
	bh_watchdog_note_failed(&wd, 23000000ULL);
	expect(wd.rotate_count == 0u, "failed rotation does not increment rotate_count");
	expect(bh_watchdog_on_tx(&wd, peer_a, 25000000ULL, 25000000ULL, -50) == 0,
	       "5s fail backoff suppresses immediate spin");
	expect(bh_watchdog_on_tx(&wd, peer_a, 28500000ULL, 28500000ULL, -50) == 1,
	       "retries cleanly after 5s fail backoff");

	/* 6. Isolated sparse packets (>15 s apart) expire and NEVER false-trigger */
	bh_watchdog_init(&wd, 1);
	expect(bh_watchdog_on_tx(&wd, peer_a, 10000000ULL, 10000000ULL, -45) == 0, "sparse #1");
	expect(bh_watchdog_on_tx(&wd, peer_a, 30000000ULL, 30000000ULL, -45) == 0, "sparse #2");
	expect(bh_watchdog_on_tx(&wd, peer_a, 50000000ULL, 50000000ULL, -45) == 0,
	       "sparse packets >15s apart never accumulate into false black hole");

	/* 7. Multi-peer isolation: peer_a silence + peer_b single TX never crosses state */
	bh_watchdog_init(&wd, 1);
	expect(bh_watchdog_on_tx(&wd, peer_a, 10000000ULL, 10000000ULL, -45) == 0, "peer_a #1");
	expect(bh_watchdog_on_tx(&wd, peer_a, 11000000ULL, 10000000ULL, -45) == 0, "peer_a #2 stale");
	/* peer_b first TX at t=13s must NOT inherit peer_a's t=10s first_tx_us */
	expect(bh_watchdog_on_tx(&wd, peer_b, 13000000ULL, 12950000ULL, -45) == 0,
	       "peer_b does not inherit peer_a elapsed time");

	/* 8. Disabled (-R) never triggers */
	bh_watchdog_init(&wd, 0);
	for (uint64_t t = 10000000ULL; t <= 30000000ULL; t += 500000ULL) {
		expect(bh_watchdog_on_tx(&wd, peer_a, t, t, -45) == 0, "disabled watchdog never fires");
	}

	/* 9. Weak-signal distant peer (-84..-69 dBm, e.g. another room / neighbor fluttering
	 *    to -72 dBm) NEVER triggers global MAC rotation, while unknown RSSI (0 / -127)
	 *    and close RSSI (-68..-40) still work. */
	bh_watchdog_init(&wd, 1);
	for (uint64_t t = 10000000ULL; t <= 20000000ULL; t += 1000000ULL) {
		expect(bh_watchdog_on_tx(&wd, peer_b, t, t - 20000ULL, -84) == 0,
		       "weak -84 dBm peer never triggers global MAC rotation");
	}
	bh_watchdog_init(&wd, 1);
	for (uint64_t t = 10000000ULL; t <= 16000000ULL; t += 1000000ULL) {
		expect(bh_watchdog_on_tx(&wd, peer_b, t, t - 20000ULL, -72) == 0,
		       "neighbor fluttering to -72 dBm never triggers global MAC rotation");
	}
	bh_watchdog_init(&wd, 1);
	for (uint64_t t = 10000000ULL; t <= 16000000ULL; t += 1000000ULL) {
		expect(bh_watchdog_on_tx(&wd, peer_b, t, t - 20000ULL, -69) == 0,
		       "just-below-threshold -69 dBm peer never triggers global MAC rotation");
	}
	/* Once the same peer moves into the room (-60 dBm), protection activates cleanly */
	expect(bh_watchdog_on_tx(&wd, peer_b, 30000000ULL, 30000000ULL, -60) == 0, "close peer #1");
	expect(bh_watchdog_on_tx(&wd, peer_b, 31000000ULL, 30950000ULL, -60) == 0, "close peer #2");
	expect(bh_watchdog_on_tx(&wd, peer_b, 33000000ULL, 32950000ULL, -60) == 1,
	       "moved-close -60 dBm peer heals cleanly");
	/* Boundary -68 dBm and unavailable RSSI (0 and -127) remain enabled */
	bh_watchdog_init(&wd, 1);
	bh_watchdog_on_tx(&wd, peer_a, 10000000ULL, 10000000ULL, -68);
	bh_watchdog_on_tx(&wd, peer_a, 11000000ULL, 10950000ULL, -68);
	expect(bh_watchdog_on_tx(&wd, peer_a, 13000000ULL, 12950000ULL, -68) == 1,
	       "boundary -68 dBm peer triggers rotation");
	bh_watchdog_init(&wd, 1);
	bh_watchdog_on_tx(&wd, peer_a, 10000000ULL, 10000000ULL, 0);
	bh_watchdog_on_tx(&wd, peer_a, 11000000ULL, 10950000ULL, 0);
	expect(bh_watchdog_on_tx(&wd, peer_a, 13000000ULL, 12950000ULL, 0) == 1,
	       "unavailable RSSI (0) still allows rotation");
	bh_watchdog_init(&wd, 1);
	bh_watchdog_on_tx(&wd, peer_a, 10000000ULL, 10000000ULL, -127);
	bh_watchdog_on_tx(&wd, peer_a, 11000000ULL, 10950000ULL, -127);
	expect(bh_watchdog_on_tx(&wd, peer_a, 13000000ULL, 12950000ULL, -127) == 1,
	       "unavailable RSSI (-127 sentinel) still allows rotation");

	/* 10. Randomized sequence invariant test (500 steps):
	 *     - Never fires within 15s of previous rotation
	 *     - Never fires if peer_last_action_us < first_tx_us + 1s
	 *     - Never fires when peer_rssi is in (-127, -68)
	 *     - Never fires on healthy periodic RX (<1s RTT) */
	bh_watchdog_init(&wd, 1);
	uint32_t rng = 0x51a7c0deu;
	uint64_t now = 1000000ULL;
	uint64_t last_rot = 0;
	for (int step = 0; step < 500; step++) {
		rng = rng * 1664525u + 1013904223u;
		now += 100000ULL + (rng % 900000ULL);
		const uint8_t *dst = (rng & 1u) ? peer_a : peer_b;
		if ((rng % 5u) == 0) {
			bh_watchdog_on_rx(&wd, now);
			continue;
		}
		uint64_t peer_act = (rng & 2u) ? (now - 30000ULL) : 0ULL;
		int rssi = (rng & 4u) ? -84 : -48;
		int fired = bh_watchdog_on_tx(&wd, dst, now, peer_act, rssi);
		if (fired) {
			expect(last_rot == 0 || (now - last_rot) >= BH_WD_COOLDOWN_US,
			       "random invariant: respects 15s cooldown");
			expect(peer_act != 0ULL, "random invariant: requires fresh peer action");
			expect(rssi >= BH_WD_MIN_RSSI_DBM, "random invariant: never fires on weak RSSI");
			bh_watchdog_note_rotated(&wd, now);
			last_rot = now;
		}
	}

	/* Healthy continuous ping/TCP with 200ms replies: 0 rotations over 200 steps */
	bh_watchdog_init(&wd, 1);
	now = 1000000ULL;
	for (int i = 0; i < 200; i++) {
		now += 500000ULL;
		expect(bh_watchdog_on_tx(&wd, peer_a, now, now, -45) == 0, "healthy tx never rotates");
		now += 200000ULL;
		bh_watchdog_on_rx(&wd, now);
	}
	expect(wd.rotate_count == 0u, "healthy traffic produces zero rotations");

	/* 11. L4 protocol filter: TCP SYN/Keepalive-ACK & ICMPv6 Echo Request expect reply;
	 *     TCP RST, ICMPv6 NA, truncated TCP, and UDP:5353 mDNS QU do NOT. */
	uint8_t eth[76];
	memset(eth, 0, sizeof(eth));
	eth[12] = 0x86;
	eth[13] = 0xdd;
	eth[14] = 0x60; /* IPv6 */
	eth[20] = 6;    /* TCP */
	eth[67] = 0x02; /* SYN */
	expect(bh_watchdog_eth_expects_reply(eth, 74) == 1, "IPv6 TCP SYN expects reply");
	eth[67] = 0x10; /* ACK (e.g. Windows SIO_KEEPALIVE_VALS 75-byte probe) */
	expect(bh_watchdog_eth_expects_reply(eth, 75) == 1, "IPv6 TCP keepalive ACK expects reply");
	eth[67] = 0x04; /* RST */
	expect(bh_watchdog_eth_expects_reply(eth, 74) == 0, "IPv6 TCP RST excluded");
	eth[67] = 0x14; /* RST+ACK */
	expect(bh_watchdog_eth_expects_reply(eth, 74) == 0, "IPv6 TCP RST+ACK excluded");
	eth[67] = 0x02;
	expect(bh_watchdog_eth_expects_reply(eth, 60) == 0, "truncated IPv6 TCP (<68B) excluded");
	eth[20] = 58;   /* ICMPv6 */
	eth[54] = 128;  /* Echo Request */
	expect(bh_watchdog_eth_expects_reply(eth, 62) == 1, "ICMPv6 Echo Request expects reply");
	eth[54] = 136;  /* Neighbor Advertisement (unsolicited/reply) */
	expect(bh_watchdog_eth_expects_reply(eth, 62) == 0, "ICMPv6 NA does not trigger watchdog");
	eth[20] = 17;   /* UDP (e.g. mDNS QU reply on :5353) */
	expect(bh_watchdog_eth_expects_reply(eth, 62) == 0, "IPv6 UDP:5353 mDNS QU excluded");
	expect(bh_watchdog_eth_expects_reply(eth, 40) == 0, "truncated frame excluded");

	return failures ? 1 : 0;
}
