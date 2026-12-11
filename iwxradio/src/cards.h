// SPDX-License-Identifier: GPL-2.0-only
/* Which Intel card this is and how to drive it: itlwm's iwx_devices table
 * (transport parameters by PCI device ID) and iwl_dev_info_table (firmware by
 * MAC type, step and radio type), reduced to the cards whose firmware
 * ForbiddenItlwm ships (API 68). Pure data, so the self-test can check it. */
#pragma once

#include <cstdint>
#include <string>

struct CardInfo {
  bool known = false;     /* false: `why` says what is missing */
  std::string why;
  std::string name;       /* "Intel(R) Wi-Fi 6 AX201 160MHz" */
  std::string firmware;   /* iwlwifi-*.ucode */
  std::string pnvm;       /* iwlwifi-*.pnvm, AX210 family with a GF radio; else empty */
  bool ax210 = false;     /* AX210 family: gen3 context info, PNVM, gen3 TX/RX formats */
  bool bz = false;        /* Bz family (BE200): BZ CSR bits, 4B RX completion, 8 KiB BC table, MLD API */
  bool ma = false;        /* Ma MAC (Meteor Lake CNVi): AX210 transport, MLD command API (experimental) */
  bool integrated = true; /* CNVi (MAC in the chipset) or discrete */
  uint32_t xtal_latency = 0;
  uint32_t ltr_delay = 0; /* IWX_SOC_FLAGS_LTR_APPLY_DELAY_* */
  bool low_latency_xtal = false;
  bool imr = false;       /* IWX_PRPH_SCRATCH_IMR_DEBUG_EN (Linux's *_imr_trans_cfg) */
  bool ax201_sof_hr2 = false;
  bool tested = false;    /* run on real hardware by the project */
  /* BE201 only: the firmware refuses the client's first LINK_CONFIG while the
   * AWDL listener's MAC 0 exists, so this card creates PHY 0 at start-up and
   * the rest of the listener after the station associates (docs/BE200.md §6). */
  bool late_listener = false;
};

namespace cards {

/* IWX_SOC_FLAGS_LTR_APPLY_DELAY_* values */
constexpr uint32_t kLtrNone = 0, kLtr200 = 1, kLtr2500 = 2, kLtr1820 = 3;

constexpr uint32_t mac_type(uint32_t hw_rev) { return (hw_rev & 0x000FFF0) >> 4; }
constexpr uint32_t mac_step(uint32_t hw_rev) { return (hw_rev & 0x000000C) >> 2; }
constexpr uint32_t rf_type(uint32_t rf_id) { return (rf_id & 0x0FFF000) >> 12; }
constexpr bool rf_cdb(uint32_t rf_id) { return (rf_id >> 28) & 1; }

constexpr bool is_ax201_sof_hr2(uint16_t device, uint32_t subsystem_id, uint32_t hw_rev, uint32_t rf_id) {
  return device == 0x7AF0 && subsystem_id == 0x00748086 && mac_type(hw_rev) == 0x43 &&
         rf_type(rf_id) == 0x10A && !rf_cdb(rf_id);
}

/* The PCI device IDs nekodrop binds to (the register proxy's INF lists the same). */
constexpr uint16_t kDeviceIds[] = {0x02F0, 0x06F0, 0x34F0, 0x3DF0, 0x4DF0, 0x43F0, 0xA0F0, 0x2723,
                                   0x2725, 0x7A70, 0x7AF0, 0x51F0, 0x51F1, 0x54F0, 0x7F70, 0x7740,
                                   0xA840, 0x7E40, 0xE440};

/* --family <name>: a representative device ID of each family, for a card
 * the user matched to a model by hand (Settings, "Wi-Fi card"). The keys are
 * the service's CardCatalog.ManualModels for Intel; 0 for an unknown name. */
inline uint16_t family_device(const std::string &name) {
  if (name == "qu") return 0x06F0;    /* iwl_qu_trans_cfg */
  if (name == "ax200") return 0x2723; /* discrete 22000 */
  if (name == "ax210") return 0x2725; /* discrete Ty */
  if (name == "so") return 0x51F0;    /* So CNVi, long-latency (the safe one) */
  if (name == "be200") return 0x272B; /* discrete Bz/Gl (experimental) */
  return 0;
}

/* `hw_rev` as iwx keeps it: CSR_HW_REV with the step moved to bits 2-3. */
inline CardInfo select(uint16_t device, uint32_t hw_rev, uint32_t rf_id, uint32_t subsystem_id = 0) {
  CardInfo c;
  /* Transport parameters (itlwm's iwl_*_trans_cfg, by PCI device ID). */
  switch (device) {
  case 0x02F0: case 0x06F0: /* iwl_qu_trans_cfg */
    c.xtal_latency = 5000; c.ltr_delay = kLtr200; break;
  case 0x34F0: case 0x3DF0: case 0x4DF0: /* iwl_qu_medium_latency_trans_cfg */
    c.xtal_latency = 1820; c.ltr_delay = kLtr1820; break;
  case 0x43F0: case 0xA0F0: /* iwl_qu_long_latency_trans_cfg */
    c.xtal_latency = 12000; c.ltr_delay = kLtr2500; c.low_latency_xtal = true; break;
  case 0x2723: /* iwl_ax200_trans_cfg: discrete */
    c.integrated = false; break;
  case 0x2725: /* iwl_ma_trans_cfg: the discrete AX210 (Linux and OpenBSD alike) */
    c.ax210 = true; c.integrated = false; break;
  case 0x7AF0: case 0x7F70: /* iwl_so_trans_cfg */
    c.ax210 = true; c.xtal_latency = 500; c.ltr_delay = kLtr200; break;
  case 0x51F0: case 0x54F0: /* iwl_so_long_latency_trans_cfg */
    c.ax210 = true; c.xtal_latency = 12000; c.ltr_delay = kLtr2500; c.low_latency_xtal = true; break;
  case 0x7A70: case 0x51F1: /* iwl_so_long_latency_imr_trans_cfg (OpenBSD: sc_imr_enabled) */
    c.ax210 = true; c.xtal_latency = 12000; c.ltr_delay = kLtr2500; c.low_latency_xtal = true;
    c.imr = true; break;
  case 0x272B: /* iwl_gl_mac_cfg: discrete BE200 (Bz family, experimental) */
    c.ax210 = true; c.bz = true; c.integrated = false;
    c.xtal_latency = 12000; c.low_latency_xtal = true; break;
  case 0x7740: case 0xA840: /* iwl_bz_mac_cfg: integrated Bz (AX203/AX211, BE201) */
    c.ax210 = true; c.bz = true;
    c.xtal_latency = 12000; c.ltr_delay = kLtr2500; c.low_latency_xtal = true; break;
  case 0xE440: /* iwl_sc_mac_cfg: integrated Sc (AX211 Panther Lake / BE211) */
    c.ax210 = true; c.bz = true;
    c.xtal_latency = 12000; c.ltr_delay = kLtr2500; c.low_latency_xtal = true; break;
  case 0x2720: c.why = "Intel QnJ (8086:2720): its firmware (QuQnj, API 48) is not shipped upstream"; return c;
  case 0x2726: c.why = "Intel SnJ (8086:2726): its firmware (SoSnj, API 63) is not shipped upstream"; return c;
  case 0x7E40: /* iwl_ma_trans_cfg: Ma CNVi on Meteor Lake (experimental; no xtal/LTR settings) */
    c.ax210 = true; c.ma = true; break;
  case 0x2729: c.why = "Intel Ma (8086:2729): not supported yet"; return c;
  default: c.why = "not an Intel Wi-Fi 6/6E card nekodrop knows"; return c;
  }

  const uint32_t mac = mac_type(hw_rev), rf = rf_type(rf_id);
  const bool jf = rf == 0x105 || rf == 0x108; /* JF2, JF1: Wireless-AC 9560 class radio */
  const bool hr = rf == 0x10A || rf == 0x10C; /* HR2, HR1: Wi-Fi 6 */
  const bool gf = rf == 0x10D;                /* GF: Wi-Fi 6E */
  const bool fm = rf == 0x112;                /* FM: Wi-Fi 7 (BE200/BE201) */
  if (device == 0x2723) {
    c.firmware = "iwlwifi-cc-a0-68.ucode";
    c.name = "Intel(R) Wi-Fi 6 AX200 160MHz";
  } else if (mac == 0x33 || mac == 0x35) { /* Qu, QuZ */
    if (c.ax210) { c.why = "a Qu MAC on an AX210-family device ID"; return c; }
    const std::string base = mac == 0x35 ? "iwlwifi-QuZ-a0-" : ((hw_rev & 0xfffc) == 0x338 ? "iwlwifi-Qu-c0-" : "iwlwifi-Qu-b0-");
    if (hr) {
      c.firmware = base + "hr-b0-68.ucode";
      c.name = "Intel(R) Wi-Fi 6 AX201 160MHz";
      c.tested = mac == 0x35; /* the project's own AX201 is QuZ */
    } else if (jf) {
      c.firmware = base + "jf-b0-68.ucode";
      c.name = "Intel(R) Wireless-AC 9560/9462/9461";
    } else {
      c.why = "unknown radio type " + std::to_string(rf) + " on a Qu MAC"; return c;
    }
  } else if (mac == 0x37 || mac == 0x43) { /* So, SoF */
    if (!c.ax210 || c.bz || c.ma) { c.why = "an So MAC on a non-So device ID"; return c; }
    if (gf && rf_cdb(rf_id)) {
      c.firmware = "iwlwifi-so-a0-gf4-a0-68.ucode"; c.pnvm = "iwlwifi-so-a0-gf4-a0.pnvm";
      c.name = "Intel(R) Wi-Fi 6E AX411 160MHz";
    } else if (gf) {
      c.firmware = "iwlwifi-so-a0-gf-a0-68.ucode"; c.pnvm = "iwlwifi-so-a0-gf-a0.pnvm";
      c.name = device == 0x2725 ? "Intel(R) Wi-Fi 6E AX210 160MHz" : "Intel(R) Wi-Fi 6E AX211 160MHz";
    } else if (hr) {
      c.firmware = "iwlwifi-so-a0-hr-b0-68.ucode";
      c.ax201_sof_hr2 = is_ax201_sof_hr2(device, subsystem_id, hw_rev, rf_id);
      c.tested = c.ax201_sof_hr2;
      c.name = c.ax201_sof_hr2 ? "Intel(R) Wi-Fi 6 AX201 (SoF/HR2)" : "Intel(R) Wi-Fi 6 AX203/AX201 (So)";
    } else if (jf) {
      c.firmware = "iwlwifi-so-a0-jf-b0-68.ucode";
      c.name = "Intel(R) Wireless-AC 9560 (So)";
    } else {
      c.why = "unknown radio type " + std::to_string(rf) + " on an So MAC"; return c;
    }
  } else if (c.ma) { /* Ma MAC (0x44): firmware with the MLD command API */
    if (mac != 0x44) { c.why = "a non-Ma MAC (" + std::to_string(mac) + ") on a Ma device ID"; return c; }
    if (gf && !rf_cdb(rf_id)) {
      c.firmware = "iwlwifi-ma-b0-gf-a0-89.ucode"; c.pnvm = "iwlwifi-ma-b0-gf-a0.pnvm";
      c.name = "Intel(R) Wi-Fi 6E AX211 160MHz (Ma)";
    } else if (hr && !rf_cdb(rf_id)) {
      /* AX201 on Meteor Lake (8086:7E40, HR2 radio type 0x10a / 266, #331):
       * API 89 MLD firmware from linux-firmware; HR2 needs no external PNVM. */
      c.firmware = "iwlwifi-ma-b0-hr-b0-89.ucode";
      c.name = "Intel(R) Wi-Fi 6 AX201 160MHz (Ma)";
    } else {
      c.why = "unsupported radio type " + std::to_string(rf) + " on a Ma MAC"; return c;
    }
  } else if (mac == 0x42 && device == 0x2725) { /* Ty: the discrete AX210 */
    c.firmware = "iwlwifi-ty-a0-gf-a0-68.ucode"; c.pnvm = "iwlwifi-ty-a0-gf-a0.pnvm";
    c.name = "Intel(R) Wi-Fi 6E AX210 160MHz";
  } else if (mac == 0x47 && device == 0x272B) { /* Gl: the discrete BE200 (Bz family, experimental) */
    if (fm) {
      c.firmware = "iwlwifi-gl-c0-fm-c0-100.ucode";
      c.name = "Intel(R) Wi-Fi 7 BE200 320MHz";
      /* Same FM radio + MLD API 100 firmware lineage as BE201: defer the AWDL
       * listener until after the Wi-Fi station associates so LINK_CONFIG does
       * not hit LMAC ADVANCED_SYSASSERT in Concurrent mode. */
      c.late_listener = true;
    } else {
      c.why = "unknown radio type " + std::to_string(rf) + " on a Gl MAC"; return c;
    }
  } else if (c.bz) {
    if (device == 0xE440) { /* Sc MAC: 8086:E440 (Panther Lake). The GF radio (rf_id 0x2010d000)
                       * runs the core-100 sc-a0-gf firmware; the WH radio is not ported yet. */
      if (mac != 0x48 || !gf) {
        c.why = "Intel Wi-Fi 7 (8086:E440) with RF type " + std::to_string(rf) +
                ": the WH radio is not ported yet, only the GF (AX211) variant runs";
        return c;
      }
      c.firmware = "iwlwifi-sc-a0-gf-a0-100.ucode";
      c.name = "Intel(R) Wi-Fi 6E AX211 (Panther Lake)";
      c.tested = true; /* verified on an ASUS Zenbook 14 UX3480AA (E440, GF): AirDrop both ways */
      c.known = true;
      return c;
    }
    /* 8086:A840 carries BE201 (FM) or, on subsystems 0090-009C, AX211 (GF,
     * #383). The GF radio takes the same path as on 8086:7740 below. */
    if (device == 0xA840 && !(gf && mac == 0x46)) { /* BE201: Bz (0x46) or Bz_W (0x4B) with FM */
      if (mac != 0x46 && mac != 0x4B) {
        c.why = "a non-Bz MAC (" + std::to_string(mac) + ") on a Bz device ID";
        return c;
      }
      if (!fm) {
        c.why = "8086:A840 with RF type " + std::to_string(rf) + ", only the FM (BE201) and GF (AX211) radios are ported";
        return c;
      }
      /* The firmware contains its PNVM. */
      c.firmware = "iwlwifi-bz-b0-fm-c0-100.ucode";
      c.name = "Intel(R) Wi-Fi 7 BE201 320MHz";
      c.tested = false;
      c.late_listener = true;
      c.known = true;
      return c;
    }
    if (mac != 0x46) {
      c.why = "a non-Bz MAC (" + std::to_string(mac) + ") on a Bz device ID";
      return c;
    }
    if (gf) {
      /* AX211 on Arrow Lake (#30) and Lunar Lake (#383): the same Bz MAC with
       * the GF (Wi-Fi 6E) radio. Linux picks iwlwifi-bz-b0-gf-a0 for it; same core (97) and
       * loader as the HR build below, with its own PNVM. Experimental: not
       * yet run on hardware. */
      c.firmware = "iwlwifi-bz-b0-gf-a0-100.ucode";
      c.pnvm = "iwlwifi-bz-b0-gf-a0.pnvm";
      c.name = "Intel(R) Wi-Fi 6E AX211 (Bz)";
      c.tested = false;
      c.known = true;
      return c;
    }
    if (!hr) {
      c.why = "Bz with RF type " + std::to_string(rf) + ", only the HR (AX203) and GF (AX211) radios are ported";
      return c;
    }
    /* Intel's Bz firmware for the HR radio. The file's "100" is the packaging
     * version; its core is 97, the newest published for this RF. It brings its
     * own image loader (IML). A PNVM ships as iwlwifi-bz-b0-hr-b0.pnvm and is
     * loaded after ALIVE (Linux iwl_mld_run_fw_init_sequence). */
    c.firmware = "iwlwifi-bz-b0-hr-b0-100.ucode";
    c.pnvm = "iwlwifi-bz-b0-hr-b0.pnvm";
    c.name = "Intel(R) Wi-Fi 6 AX203";
    c.tested = true; /* verified bidirectionally on Arrow Lake AX203 (v2.2.15, PR #90 / #84) */
  } else {
    c.why = "MAC type " + std::to_string(mac) + " on device " + std::to_string(device) +
            " has no firmware upstream";
    return c;
  }
  c.known = true;
  return c;
}

} // namespace cards
