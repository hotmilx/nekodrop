// SPDX-License-Identifier: GPL-2.0-only
/* Small, testable policy for the station's host TX queue: whether frames may
 * leave the host now, and whether the radio main loop should treat the station
 * as busy. Keeping this pure makes the yield/pause and BA-teardown cases
 * testable without a card. */
#pragma once

#include <cstdint>

namespace sta_tx {

inline constexpr unsigned kHostQueueLimit = 512;

inline bool can_send(bool running, bool yielded, bool paused) {
  return running && !yielded && !paused;
}

inline bool host_queue_full(unsigned queued) {
  return queued >= kHostQueueLimit;
}

inline bool pending(bool running, bool yielded, bool paused, bool host_queue, unsigned firmware_queue) {
  return can_send(running, yielded, paused) && (host_queue || firmware_queue > 0);
}

/* STBC TX requires two active TX chains plus AP RX STBC capability (HT Cap
 * bits 8-9, VHT Cap bits 8-10). Setting STBC_MSK with a single TX chain
 * (e.g. Intel 9462 1x1, tx_ant=0x1) asserts UMAC on TLC_MNG_CONFIG_CMD (#336). */
inline bool allow_stbc_tx(uint8_t tx_ant, bool vht, uint16_t ap_ht_cap, uint32_t ap_vht_cap) {
  if ((tx_ant & 3u) != 3u) return false;
  return vht ? (((ap_vht_cap >> 8) & 7u) != 0) : (((ap_ht_cap >> 8) & 3u) != 0);
}

} // namespace sta_tx
