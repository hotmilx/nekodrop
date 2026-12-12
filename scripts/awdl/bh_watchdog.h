/* SPDX-License-Identifier: GPL-3.0-or-later */
/* Unicast black-hole watchdog for Apple N1 / iOS 26 AWDL peers.
 *
 * Apple N1 firmware can silently drop all unicast frames from a cached peer
 * MAC after HW ACK (acked=1, 0 replies) while continuing to transmit AWDL
 * Action frames (MIF/PSF) every ~65 ms. Once wedged, the state persists per
 * source MAC until the peer ages out (>12 s) or a fresh source MAC triggers a
 * clean PEER_ADD entry.
 *
 * This header-only state machine detects that signature conservatively:
 *   1. Multiple unicast TX frames sent to a specific peer with zero unicast RX
 *      replies over a sustained window (2.5 s when idle, 6.0 s if unicast RX
 *      was active within the last 10 s so transient RF fades never interrupt
 *      an ongoing file transfer).
 *   2. That SAME peer continued sending AWDL Action frames at least 1.0 s
 *      AFTER our first unanswered unicast TX (proving the peer is awake and
 *      on-channel, not asleep or out of range).
 *   3. Rate-limited by a 15 s anti-flap cooldown (and 5 s backoff on local
 *      rotation failure).
 */
#pragma once

#include <stdint.h>
#include <string.h>

#define BH_WD_PEERS 4
#define BH_WD_IDLE_MIN_TX 3u
#define BH_WD_IDLE_MIN_ELAPSED_US 2500000ULL
#define BH_WD_ACTIVE_MIN_TX 5u
#define BH_WD_ACTIVE_MIN_ELAPSED_US 6000000ULL
#define BH_WD_RECENT_RX_US 10000000ULL
#define BH_WD_ACTION_ADVANCE_US 1000000ULL
#define BH_WD_BURST_RESET_US 15000000ULL
#define BH_WD_COOLDOWN_US 15000000ULL
#define BH_WD_FAIL_BACKOFF_US 5000000ULL
/* Suppress global MAC rotation for distant/weak-signal peers (e.g. -85..-72 dBm
 * in another room or neighbor apartment) whose unanswered TCP SYNs are RF loss
 * (acked=0) rather than an Apple N1 black hole (acked=1). Values 0 or <= -127
 * mean "RSSI unavailable" and are not suppressed. */
#define BH_WD_MIN_RSSI_DBM (-68)

struct bh_peer_slot {
	uint8_t mac[6];
	uint32_t tx_count;
	uint64_t first_tx_us;
	uint64_t last_tx_us;
};

struct bh_watchdog {
	int enabled;
	uint64_t last_rx_us;
	uint64_t last_rotate_us;
	uint64_t last_fail_us;
	uint32_t rotate_count;
	struct bh_peer_slot slots[BH_WD_PEERS];
	/* Snapshot populated whenever bh_watchdog_on_tx returns 1 (for logging). */
	uint32_t trigger_tx;
	uint64_t trigger_elapsed_us;
};

static inline void bh_watchdog_init(struct bh_watchdog *wd, int enabled) {
	memset(wd, 0, sizeof(*wd));
	wd->enabled = enabled ? 1 : 0;
}

static inline void bh_watchdog_clear_slots(struct bh_watchdog *wd) {
	memset(wd->slots, 0, sizeof(wd->slots));
}

/* Any over-the-air unicast Data RX resets pending unanswered TX bursts across
 * all peers so we never rotate our local MAC while any peer transfer is live. */
static inline void bh_watchdog_on_rx(struct bh_watchdog *wd, uint64_t now_us) {
	wd->last_rx_us = now_us;
	bh_watchdog_clear_slots(wd);
}

/* Call ONLY after MAC + Wintun IPv6 rotation has actually succeeded. */
static inline void bh_watchdog_note_rotated(struct bh_watchdog *wd, uint64_t now_us) {
	wd->last_rotate_us = now_us;
	wd->last_fail_us = 0;
	wd->rotate_count++;
	bh_watchdog_clear_slots(wd);
}

/* Call when a rotation attempt failed so we back off instead of spinning. */
static inline void bh_watchdog_note_failed(struct bh_watchdog *wd, uint64_t now_us) {
	wd->last_fail_us = now_us;
}

/* Returns 1 iff Ethernet frame `eth` carries an IPv6 payload that expects a
 * unicast reply from the peer: TCP (Next Header 6, excluding RST) or ICMPv6
 * Echo Request (Next Header 58, Type 128). Excludes fire-and-forget UDP (e.g.
 * mDNS QU replies on UDP:5353), ICMPv6 NA, and TCP RST so healthy browsing and
 * socket teardown never trigger false rotations. */
static inline int bh_watchdog_eth_expects_reply(const uint8_t *eth, int len) {
	if (!eth || len < 54)
		return 0;
	if (eth[12] != 0x86u || eth[13] != 0xddu)
		return 0;
	if ((eth[14] >> 4) != 6u)
		return 0;
	uint8_t next_hdr = eth[20];
	if (next_hdr == 6u) { /* TCP (14B Eth + 40B IPv6 + >=14B TCP flags at byte 67) */
		if (len < 68)
			return 0;
		return (eth[67] & 0x04u) == 0u; /* Exclude TCP RST / RST+ACK */
	}
	if (next_hdr == 58u && len >= 55 && eth[54] == 128u) /* ICMPv6 Echo Request */
		return 1;
	return 0;
}

/* Records one unicast Data TX to `dst_mac`. Returns 1 iff MAC rotation should
 * fire now; caller must then call bh_watchdog_note_rotated() or
 * bh_watchdog_note_failed() based on the real outcome.
 * `peer_rssi` is the peer's latest Action-frame RSSI in dBm (0 or <= -127 if
 * unavailable). */
static inline int bh_watchdog_on_tx(struct bh_watchdog *wd, const uint8_t dst_mac[6],
				    uint64_t now_us, uint64_t peer_last_action_us,
				    int peer_rssi) {
	if (!wd->enabled)
		return 0;
	if (peer_rssi > -127 && peer_rssi < BH_WD_MIN_RSSI_DBM)
		return 0;

	int idx = -1;
	int empty_idx = -1;
	int oldest_idx = 0;
	for (int i = 0; i < BH_WD_PEERS; i++) {
		if (wd->slots[i].tx_count > 0 && memcmp(wd->slots[i].mac, dst_mac, 6) == 0) {
			idx = i;
			break;
		}
		if (wd->slots[i].tx_count == 0 && empty_idx < 0)
			empty_idx = i;
		if (wd->slots[i].last_tx_us < wd->slots[oldest_idx].last_tx_us)
			oldest_idx = i;
	}
	if (idx < 0) {
		idx = (empty_idx >= 0) ? empty_idx : oldest_idx;
		memset(&wd->slots[idx], 0, sizeof(wd->slots[idx]));
		memcpy(wd->slots[idx].mac, dst_mac, 6);
	}

	struct bh_peer_slot *s = &wd->slots[idx];
	if (s->tx_count == 0 || now_us < s->last_tx_us ||
	    (now_us - s->last_tx_us) > BH_WD_BURST_RESET_US) {
		s->first_tx_us = now_us;
		s->tx_count = 1u;
	} else {
		s->tx_count++;
	}
	s->last_tx_us = now_us;

	if (now_us < s->first_tx_us)
		return 0;
	uint64_t elapsed = now_us - s->first_tx_us;

	int recent_rx = (wd->last_rx_us != 0 && now_us >= wd->last_rx_us &&
			 (now_us - wd->last_rx_us) < BH_WD_RECENT_RX_US);
	uint32_t need_tx = recent_rx ? BH_WD_ACTIVE_MIN_TX : BH_WD_IDLE_MIN_TX;
	uint64_t need_el = recent_rx ? BH_WD_ACTIVE_MIN_ELAPSED_US : BH_WD_IDLE_MIN_ELAPSED_US;

	if (s->tx_count < need_tx || elapsed < need_el)
		return 0;
	if (peer_last_action_us < s->first_tx_us + BH_WD_ACTION_ADVANCE_US)
		return 0;
	if (wd->last_rotate_us != 0 && now_us >= wd->last_rotate_us &&
	    (now_us - wd->last_rotate_us) < BH_WD_COOLDOWN_US)
		return 0;
	if (wd->last_fail_us != 0 && now_us >= wd->last_fail_us &&
	    (now_us - wd->last_fail_us) < BH_WD_FAIL_BACKOFF_US)
		return 0;

	wd->trigger_tx = s->tx_count;
	wd->trigger_elapsed_us = elapsed;
	return 1;
}
