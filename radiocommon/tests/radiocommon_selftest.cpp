// SPDX-License-Identifier: GPL-2.0-only
#undef NDEBUG
#include <cassert>
#include <cstdio>
#include <cstdint>
#include <string>
#include <vector>

#include "dma_runs.h"
#include "radiocommon/radio_json.h"

namespace {

void test_radio_json_events() {
  using namespace radiocommon::npp;

  assert(event_ready(149, "AA:BB:CC:DD:EE:FF") ==
         "{\"npp\":1,\"event\":\"ready\",\"channel\":149,\"mac\":\"AA:BB:CC:DD:EE:FF\"}");
  assert(event_client(true, true) ==
         "{\"npp\":1,\"event\":\"client\",\"attached\":true,\"shm\":true}");
  assert(event_stats(10, 4, 2, 100, 95, 3) ==
         "{\"npp\":1,\"event\":\"stats\",\"rx\":10,\"awdl\":4,\"to_us\":2,\"tx_submitted\":100,\"tx_done\":95,\"tx_failed\":3}");

  const uint8_t seq[] = {44, 149, 6};
  assert(event_peer(149, "US", seq) ==
         "{\"npp\":1,\"event\":\"peer\",\"channel\":149,\"country\":\"US\",\"sequence\":[44,149,6]}");
  assert(event_channel(44, false) ==
         "{\"npp\":1,\"event\":\"channel\",\"channel\":44,\"state\":\"passive\"}");
  assert(event_wifi("unsupported", "tkip-group") ==
         "{\"npp\":1,\"event\":\"wifi\",\"state\":\"unsupported\",\"reason\":\"tkip-group\"}");
  assert(event_wifi_yield(true) ==
         "{\"npp\":1,\"event\":\"wifi_yield\",\"on\":true}");
  assert(event_bss("00:11:22:33:44:55", 36, -50, "wpa2", "Cafe \"WiFi\"\\5G") ==
         "{\"npp\":1,\"event\":\"bss\",\"bssid\":\"00:11:22:33:44:55\",\"channel\":36,\"dbm\":-50,\"security\":\"wpa2\",\"ssid\":\"Cafe \\\"WiFi\\\"\\\\5G\"}");
  assert(event_scan("done", 7) ==
         "{\"npp\":1,\"event\":\"scan\",\"state\":\"done\",\"count\":7}");
  assert(event_fault("off_bus", "read 0xffffffff") ==
         "{\"npp\":1,\"event\":\"fault\",\"kind\":\"off_bus\",\"detail\":\"read 0xffffffff\"}");
}

void test_radio_json_commands() {
  using namespace radiocommon::npp;

  assert(parse_command("quit").kind == CommandKind::Quit);
  assert(parse_command("  quit\r\n").kind == CommandKind::Quit);
  assert(parse_command("{\"cmd\":\"quit\"}").kind == CommandKind::Quit);
  assert(parse_command("rejoin").kind == CommandKind::Rejoin);
  assert(parse_command("{\"cmd\":\"rejoin\"}").kind == CommandKind::Rejoin);
  assert(parse_command("panel-open").kind == CommandKind::PanelOpen);
  assert(parse_command("panel-closed").kind == CommandKind::PanelClosed);
  assert(parse_command("{\"cmd\":\"panel\",\"open\":true}").kind == CommandKind::PanelOpen);
  assert(parse_command("{\"cmd\":\"panel\",\"open\":false}").kind == CommandKind::PanelClosed);

  const auto s1 = parse_command("scan 48656c6c6f");
  assert(s1.kind == CommandKind::Scan && s1.arg == "48656c6c6f");
  const auto s2 = parse_command("scan-bg");
  assert(s2.kind == CommandKind::ScanBg && s2.arg.empty());
  const auto s3 = parse_command("{\"cmd\":\"scan\",\"bg\":true,\"ssid\":\"Home5G\"}");
  assert(s3.kind == CommandKind::ScanBg && s3.arg == "Home5G");
  assert(parse_command("{\"cmd\":\"unknown\"}").kind == CommandKind::None);
}

void test_dma_runs_allocator() {
  // Frames: [10..11] (len 2), [20..27] (len 8), [40] (len 1), [50..53] (len 4)
  std::vector<uintptr_t> frames = {10, 11, 20, 21, 22, 23, 24, 25, 26, 27, 40, 50, 51, 52, 53};
  DmaRuns runs;
  runs.reset(frames);
  assert(runs.longest() == 8);
  assert(runs.count_runs(4) == 3); // 8/4 + 4/4
  assert(runs.can_reserve({8, 4, 2}));
  assert(!runs.can_reserve({8, 4, 4}));

  auto res = runs.reserve({8, 4});
  assert(res.has_value());
  // Single page allocation should pick the isolated page (40) rather than splitting the 2-page run!
  auto p1 = runs.take(1);
  assert(p1.has_value() && frames[*p1] == 40);
  auto r2 = runs.take(2);
  assert(r2.has_value() && frames[*r2] == 10);
  assert(!runs.take(1).has_value());
}

} // namespace

int main() {
  test_radio_json_events();
  test_radio_json_commands();
  test_dma_runs_allocator();
  std::printf("PASS: radiocommon_selftest (NPP-Radio v1 JSON events/commands + DmaRuns)\n");
  return 0;
}
