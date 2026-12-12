// SPDX-License-Identifier: GPL-2.0-only
#include "awdl_peer_table.h"

#include <array>
#include <cassert>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <deque>
#include <vector>

namespace {

std::vector<uint8_t> make_awdl_action_frame(const uint8_t src[6], uint16_t aw_counter,
                                            uint16_t down_tu, const uint8_t chseq[16]) {
  std::vector<uint8_t> f(40, 0);
  f[0] = 0xd0u;
  static constexpr uint8_t kAwdlBssid[6] = {0x00, 0x25, 0x00, 0xff, 0x94, 0x73};
  std::memcpy(f.data() + 4, kAwdlBssid, 6);
  std::memcpy(f.data() + 10, src, 6);
  std::memcpy(f.data() + 16, kAwdlBssid, 6);
  f[24] = 0x7fu;
  f[25] = 0x00u;
  f[26] = 0x17u;
  f[27] = 0xf2u;
  f[28] = 0x08u;

  /* TLV 4 (Synchronization Parameters, 31 bytes). */
  f.push_back(4u);
  f.push_back(31u);
  f.push_back(0u);
  const size_t tlv4 = f.size();
  f.resize(tlv4 + 31u, 0);
  f[tlv4 + 1] = static_cast<uint8_t>(down_tu & 0xffu);
  f[tlv4 + 2] = static_cast<uint8_t>(down_tu >> 8);
  f[tlv4 + 5] = 16u; /* awPeriodTU = 16 */
  f[tlv4 + 27] = 4u; /* presence_mode = 4 */
  f[tlv4 + 29] = static_cast<uint8_t>(aw_counter & 0xffu);
  f[tlv4 + 30] = static_cast<uint8_t>(aw_counter >> 8);

  /* TLV 18 (Channel Sequence, 6 + 32 = 38 bytes, encoding=1 legacy). */
  f.push_back(18u);
  f.push_back(38u);
  f.push_back(0u);
  f.push_back(15u);   /* count - 1 */
  f.push_back(1u);    /* encoding = 1 (legacy: flags, ch) */
  f.push_back(0u);    /* duplicate_count */
  f.push_back(3u);    /* step_count */
  f.push_back(0xffu); /* fill */
  f.push_back(0xffu);
  for (int i = 0; i < 16; ++i) {
    f.push_back(0x00u);
    f.push_back(chseq[i]);
  }
  return f;
}

struct TestQueuedTx {
  std::vector<uint8_t> frame;
  uint8_t tag = 0;
};

std::vector<uint8_t> make_addba_rsp_frame(const uint8_t peer[6], uint8_t tid, uint8_t token) {
  std::vector<uint8_t> f(33, 0);
  f[0] = 0xd0u;
  std::memcpy(f.data() + 4, peer, 6);
  f[24] = 3u;
  f[25] = 1u;
  f[26] = token;
  const uint16_t params = static_cast<uint16_t>(2u | (static_cast<uint16_t>(tid) << 2) | (64u << 6));
  f[29] = static_cast<uint8_t>(params & 0xffu);
  f[30] = static_cast<uint8_t>(params >> 8);
  return f;
}

std::vector<uint8_t> make_data_frame(const uint8_t peer[6], uint16_t seq) {
  std::vector<uint8_t> f(64, 0);
  f[0] = 0x88u;
  std::memcpy(f.data() + 4, peer, 6);
  f[22] = static_cast<uint8_t>((seq << 4) & 0xf0u);
  f[23] = static_cast<uint8_t>((seq >> 4) & 0xffu);
  return f;
}

void test_multipeer_isolation_and_eviction() {
  const uint8_t iphone[6] = {0x4e, 0xa6, 0x2c, 0x07, 0x85, 0x30};
  const uint8_t neighbor[6] = {0x42, 0x8a, 0xbc, 0x79, 0xa9, 0x4d};
  const uint8_t seq_iphone[16] = {149, 149, 149, 0, 0, 0, 0, 0, 6, 0, 0, 0, 149, 149, 0, 0};
  const uint8_t seq_neighbor[16] = {149, 0, 0, 0, 0, 0, 0, 0, 6, 0, 0, 0, 0, 0, 0, 0};

  awdl_tx::AwdlPeerTable table;
  const uint64_t t0 = 10000000ULL;

  auto act_i = make_awdl_action_frame(iphone, 0, 16, seq_iphone);
  auto act_n = make_awdl_action_frame(neighbor, 0, 16, seq_neighbor);

  assert(table.note_action(iphone, act_i.data(), act_i.size(), t0, 149, -43) != nullptr);
  table.note_unicast_rx(iphone, t0 + 1000, -43);

  /* Neighbor sends AWDL Action: must NOT hijack iPhone's schedule, RX activity, seq, or backoff. */
  assert(table.note_action(neighbor, act_n.data(), act_n.size(), t0 + 5000, 149, -85) != nullptr);
  assert(table.active_count() == 2);
  assert(table.has_known_schedule(iphone, t0 + 10000));
  assert(table.has_known_schedule(neighbor, t0 + 10000));
  assert(table.any_fresh(t0 + 10000));
  assert(table.peer_recently_replied(iphone, t0 + 10000));
  assert(!table.peer_recently_replied(neighbor, t0 + 10000));

  /* Per-peer QoS sequence numbers are completely independent. */
  assert(table.peek_next_qos_seq(iphone) == 1);
  table.commit_qos_seq(iphone, 1, t0 + 10000);
  assert(table.peek_next_qos_seq(iphone) == 2);
  assert(table.peek_next_qos_seq(neighbor) == 1);

  /* Per-peer TX ADDBA exponential backoff (0 -> 2 -> 8 -> 30 s) and reset on enable. */
  assert(table.can_send_tx_addba(iphone, t0 + 20000));
  table.note_tx_addba_sent(iphone, t0 + 20000);
  assert(!table.can_send_tx_addba(iphone, t0 + 20000 + 1900000ULL));
  assert(table.can_send_tx_addba(iphone, t0 + 20000 + 2000000ULL));
  assert(table.can_send_tx_addba(neighbor, t0 + 20000 + 100000ULL)); /* independent */
  table.note_tx_addba_sent(iphone, t0 + 2020000ULL);
  assert(!table.can_send_tx_addba(iphone, t0 + 2020000ULL + 7900000ULL));
  assert(table.can_send_tx_addba(iphone, t0 + 2020000ULL + 8000000ULL));
  table.note_tx_addba_sent(iphone, t0 + 10020000ULL);
  assert(!table.can_send_tx_addba(iphone, t0 + 10020000ULL + 29000000ULL));
  assert(table.can_send_tx_addba(iphone, t0 + 10020000ULL + 30000000ULL));
  table.note_tx_ba_enabled(iphone);
  assert(table.can_send_tx_addba(iphone, t0 + 10020001ULL));

  /* Full-table eviction prefers weak inactive neighbors over active close iPhone. */
  for (uint8_t k = 0; k < 7; ++k) {
    const uint8_t weak[6] = {0x42, 0x8a, 0xbc, 0x00, 0x00, static_cast<uint8_t>(k + 1)};
    auto act_w = make_awdl_action_frame(weak, 0, 16, seq_neighbor);
    table.note_action(weak, act_w.data(), act_w.size(), t0 + 20000 + k * 1000ULL, 149,
                      static_cast<int8_t>(-80 - k));
  }
  assert(table.active_count() == awdl_tx::AwdlPeerTable::kMaxPeers);
  assert(table.find(iphone) != nullptr); /* active -43 dBm iPhone survived eviction */

  /* Local MAC change keeps peer schedule/RSSI but resets session-scoped RX/seq/ADDBA state. */
  table.on_local_mac_changed();
  assert(table.find(iphone) != nullptr);
  assert(table.has_known_schedule(iphone, t0 + 50000));
  assert(!table.peer_recently_replied(iphone, t0 + 50000));
  assert(table.current_qos_seq(iphone) == 0);
}

void test_addba_response_front_dedup_and_full_eviction() {
  const uint8_t peer_a[6] = {0x4e, 0xa6, 0x2c, 0x07, 0x85, 0x30};
  const uint8_t peer_b[6] = {0x62, 0x11, 0x22, 0x33, 0x44, 0x55};
  std::deque<TestQueuedTx> q;

  /* Fill with 3 Data frames (queue max = 4). */
  q.push_back({make_data_frame(peer_a, 1), 1});
  q.push_back({make_data_frame(peer_a, 2), 2});
  q.push_back({make_data_frame(peer_b, 3), 3});

  /* Enqueue ADDBA_RSP(peer_a, tid=0, tok=10) -> goes to front ahead of Data. */
  awdl_tx::enqueue_addba_response_dedup(q, 4, {make_addba_rsp_frame(peer_a, 0, 10), 10});
  assert(q.size() == 4);
  assert(q[0].tag == 10);

  /* Queue is now full (4/4). Enqueue ADDBA_RSP(peer_b, tid=0, tok=20) -> evicts back Data frame,
   * stays behind peer_a's ADDBA_RSP (FIFO among ADDBA_RSPs) and ahead of Data. */
  awdl_tx::enqueue_addba_response_dedup(q, 4, {make_addba_rsp_frame(peer_b, 0, 20), 20});
  assert(q.size() == 4);
  assert(q[0].tag == 10);
  assert(q[1].tag == 20);
  assert(q[2].tag == 1);
  assert(q[3].tag == 2);

  /* Newer token for same (peer_a, tid=0, tok=11) replaces stale tok=10 without disturbing peer_b. */
  awdl_tx::enqueue_addba_response_dedup(q, 4, {make_addba_rsp_frame(peer_a, 0, 11), 11});
  assert(q.size() == 4);
  assert(q[0].tag == 20);
  assert(q[1].tag == 11);
  assert(q[2].tag == 1);
  assert(q[3].tag == 2);
}

void test_rx_stall_tracker_busy_vs_quiet_and_awdl_isolation() {
  using Action = awdl_tx::RxStallTracker::Action;

  /* 1. Quiet channel with heavy AWDL-only traffic (ambient_rx == 0):
   *    must NOT classify as busy; stays on conservative 10 s + 8 s thresholds. */
  awdl_tx::RxStallTracker quiet;
  uint64_t t = 1000000ULL;
  quiet.reset_baseline(t, 0, 0);
  uint64_t live = 0;
  for (int i = 0; i < 12; ++i) {
    t += 1000000ULL;
    live += 50;
    assert(quiet.poll(t, live, 0) == Action::None);
  }
  assert(!quiet.is_busy_channel());
  assert(quiet.poll(t + 3000000ULL, live, 0) == Action::None);
  assert(quiet.poll(t + 9999999ULL, live, 0) == Action::None);
  assert(quiet.poll(t + 10000000ULL, live, 0) == Action::Stage1Check);
  assert(quiet.poll(t + 17999999ULL, live, 0) == Action::None);
  assert(quiet.poll(t + 18000000ULL, live, 0) == Action::Stage2Reset);
  quiet.note_stage2_done(t + 18000000ULL, live, 0);
  assert(quiet.recovered_latched());
  /* Single-shot latch: does NOT reset again while RX remains 0. */
  assert(quiet.poll(t + 100000000ULL, live, 0) == Action::None);

  /* 2. Busy channel (>= 25 non-AWDL ambient frames across 2 consecutive 5 s buckets):
   *    triggers Stage 1 at 3 s and Stage 2 at +2 s (even right after bucket rollover). */
  awdl_tx::RxStallTracker busy;
  t = 1000000ULL;
  busy.reset_baseline(t, 0, 0);
  uint64_t amb = 0;
  live = 0;
  /* Bucket 1 (t=1s..6s): 40 ambient frames */
  t += 1000000ULL;
  amb += 40;
  live += 60;
  assert(busy.poll(t, live, amb) == Action::None);
  /* Bucket 2 (t=7s..12s): 40 ambient frames */
  t += 5500000ULL;
  amb += 40;
  live += 60;
  assert(busy.poll(t, live, amb) == Action::None);
  assert(busy.is_busy_channel());
  /* Bucket 3 rollover with just 1 ambient frame right before hardware RX lockup! */
  t += 5100000ULL;
  amb += 1;
  live += 1;
  assert(busy.poll(t, live, amb) == Action::None);
  assert(busy.is_busy_channel()); /* preserved via _bucket_prev2 + _bucket_prev + fresh _last_ambient_us */
  /* Stall starts now: Stage 1 at 3 s, Stage 2 at +2 s. */
  assert(busy.poll(t + 2999999ULL, live, amb) == Action::None);
  assert(busy.poll(t + 3000000ULL, live, amb) == Action::Stage1Check);
  assert(busy.poll(t + 4999999ULL, live, amb) == Action::None);
  assert(busy.poll(t + 5000000ULL, live, amb) == Action::Stage2Reset);
  busy.note_stage2_done(t + 5000000ULL, live, amb);

  /* Once RX resumes, latch clears, but 60 s hard-reset cooldown still applies. */
  const uint64_t t_res = t + 6000000ULL;
  live += 5;
  amb += 5;
  assert(busy.poll(t_res, live, amb) == Action::None);
  assert(!busy.recovered_latched());
}

} // namespace

int main() {
  test_multipeer_isolation_and_eviction();
  test_addba_response_front_dedup_and_full_eviction();
  test_rx_stall_tracker_busy_vs_quiet_and_awdl_isolation();
  std::puts("mtk_awdl_test: all tests passed");
  return 0;
}
