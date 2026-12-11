# Supported cards

[简体中文](Supported-Cards) · English

nekodrop isn't an ordinary app: it drives the Wi-Fi chip directly, so **only cards that have been specifically ported work**. It is never "just add a device ID"; each chip family needs its own driver port.

## Finding out which card you have

- Open **Device Manager → Network adapters** and look for the entry with Wi-Fi or Wireless in its name.
- The installer checks for you: if there is no supported Wi-Fi card, it refuses to install and lists the cards it found and why.
- Without installing nekodrop, you can download [`installer/report.ps1`](https://github.com/zheznanohana/nekodrop/blob/main/installer/report.ps1) and run `powershell -ExecutionPolicy Bypass -File report.ps1`. It lists every Wi-Fi card's PCI ID and whether nekodrop can run on it.

## Support list

For what "Concurrent" and "On demand" mean, see [Modes](Modes-Concurrent-vs-On-Demand-en). In short:

- **Concurrent**: one card does Wi-Fi internet and AirDrop at once. Windows' Wi-Fi icon disappears and your internet goes through nekodrop.
- **On demand**: Windows keeps Wi-Fi as usual; nekodrop borrows the card only while AirDrop is in use, and Wi-Fi drops while it does.

### Intel (radio driver: `iwxradio`)

| Card | Modes | 2.4 GHz in Concurrent? | Status |
|---|---|---|---|
| AX201, and 9560 / 9462 / 9461 on the same platform (Qu/QuZ) | Concurrent / On demand | ✅ Yes | ✅ AX201 tested by the author; 9560 tested by a user ([#45](https://github.com/zheznanohana/nekodrop/issues/45)) |
| AX200 | Concurrent / On demand | ✅ Yes | ✅ User-tested ([#1](https://github.com/zheznanohana/nekodrop/issues/1), [#4](https://github.com/zheznanohana/nekodrop/issues/4)) |
| AX210 | Concurrent / On demand | ✅ Yes | ✅ User-tested ([#14](https://github.com/zheznanohana/nekodrop/issues/14), [#18](https://github.com/zheznanohana/nekodrop/issues/18)) |
| AX211 | Concurrent / On demand | ✅ Yes | ✅ User-tested ([#29](https://github.com/zheznanohana/nekodrop/issues/29)); PC → iPhone about 20–58 MB/s |
| AX411 / Killer AX1690 | Concurrent / On demand | ✅ Yes | ✅ User-tested ([#37](https://github.com/zheznanohana/nekodrop/issues/37)) |
| AX203 (Arrow Lake, `8086:7740`); AX211 on the same ID | Concurrent / On demand | ✅ Yes | 🧪 Experimental; AX203 run on real hardware, AX211 on Arrow Lake added in v2.4.5 ([#30](https://github.com/zheznanohana/nekodrop/issues/30)) |
| AX201 (SoF / HR2, `8086:7AF0`, subsystem `00748086`) | Concurrent / On demand | ✅ Yes | 🧪 Experimental. Since v2.6.6 it switches to 20 MHz on channel 149 by itself, with nothing to set; see the [AX201 SoF notes](https://github.com/zheznanohana/nekodrop/blob/main/docs/AX201-SOF.md) |
| AX201 (Meteor Lake, `8086:7E40`, HR2) | Concurrent / On demand | ✅ Yes | 🧪 Experimental, added in v2.7.10 ([#331](https://github.com/zheznanohana/nekodrop/issues/331)) |
| AX211 (Meteor Lake, `8086:7E40`) | Concurrent / On demand | ✅ Yes | 🧪 Experimental, added in v2.5.10 ([#246](https://github.com/zheznanohana/nekodrop/pull/246)); two-way AirDrop with an iPhone in Concurrent on one tested PC, On demand untested. PC → iPhone is about 0.3 MB/s while the iPhone is on Wi-Fi off channel 149 ([#245](https://github.com/zheznanohana/nekodrop/issues/245)) |
| BE200 (Wi-Fi 7, `8086:272B`) | **On demand only** | — | 🧪 Experimental. Concurrent crashes its firmware, so until that's fixed, choosing Concurrent runs on demand ([#153](https://github.com/zheznanohana/nekodrop/issues/153)) |
| AX211 (Lunar Lake, `8086:A840`, subsystem `009x`) | Concurrent / On demand | ✅ Yes | 🧪 Experimental, since v2.8.7 ([#383](https://github.com/zheznanohana/nekodrop/issues/383)) |
| BE201 (Wi-Fi 7, CNVi, `8086:A840`) | Concurrent (experimental) / On demand | ✅ Yes | 🧪 Experimental and slow: sending about 2–4 MB/s, receiving up to about 8 MB/s. In Concurrent, large files from an iPhone can stall, so use On demand for those; reconnecting to Wi-Fi restarts the firmware, which takes about 13–25 seconds. BE211 on the same ID is not supported |

### MediaTek / AMD

| Card | Radio driver | Modes | 2.4 GHz in Concurrent? | Status |
|---|---|---|---|---|
| MT7902 | `mtradio` | Concurrent / On demand | ❌ **5 GHz only** | ✅ Two-way AirDrop and Concurrent Wi-Fi tested by the author |
| MT7925 / AMD RZ717 | `mtradio` | Concurrent / On demand | ❌ **5 GHz only** | ✅ Two-way AirDrop and 5 GHz Concurrent Wi-Fi tested on hardware |
| MT7927 / AMD RZ738 (Wi-Fi 7) | `mtradio` | **On demand only** | — | 🧪 Experimental, added in v2.7.7; two-way AirDrop tested on one card, receiving about 9 MB/s |
| MT7922 / AMD RZ616 | \`mtkradio\` | Concurrent / On demand | ❌ **5 GHz only** | **Diamond**: 5 GHz Concurrent verified; two-way AirDrop benchmark exceeded 20 MB/s in both directions ([#387](https://github.com/zheznanohana/nekodrop/pull/387)) |
| MT7921 / AMD RZ608 | `mtkradio` | **On demand only** | — | 🧪 Experimental; a user has sent a file to an iPhone with an RZ608 ([#338](https://github.com/zheznanohana/nekodrop/issues/338)). Concurrent once caused a blue screen on every boot, so only On demand is allowed ([#72](https://github.com/zheznanohana/nekodrop/issues/72)) |

### Realtek

| Card | Radio driver | Modes | Status |
|---|---|---|---|
| RTL8852CE | `nekodrop-radio-rtl` (based on winawdl / devourer) | **On demand only** | ✅ Two-way AirDrop user-tested, peak about 24.5 MB/s ([#61](https://github.com/zheznanohana/nekodrop/issues/61)) |
| RTL8852BE | `nekodrop-radio-rtl` (based on winawdl / devourer) | **On demand only** | 🧪 Experimental, both ways since v2.8.1; on one `10EC:B852` PC with an iPhone: about 32 MB/s receiving, 36–40 MB/s sending ([#350](https://github.com/zheznanohana/nekodrop/pull/350)). The card's own Bluetooth pauses while a transfer runs |
| RTL8922AE (`10EC:8922`) | `nekodrop-radio-rtw89` (Linux `rtw89` port) | **On demand only** | 🧪 Experimental, two-way AirDrop tested with an iPhone: sending about 22–27 MB/s, receiving about 33 MB/s. See the [RTL8922AE guide](https://github.com/zheznanohana/nekodrop/blob/main/docs/RTL8922AE.md). |

## What the table terms mean

**"On demand only"** — this card's radio driver can do AirDrop but can't also stay connected to your router. If you pick "Wi-Fi and AirDrop together" in Settings, nekodrop still runs it as "Take the card when sharing". That's not a fault.

**"5 GHz only"** — under nekodrop's driver, these MediaTek cards can't get frames that need an acknowledgement out on 2.4 GHz, and every frame to a router needs one. So in Concurrent mode they can only join a router's 5 GHz band.

- If your router uses the same name for 2.4 GHz and 5 GHz, nekodrop joins the 5 GHz one automatically.
- If your Wi-Fi is **2.4 GHz only**, Concurrent mode can't connect. nekodrop then says "Running on demand: This Wi-Fi is 2.4 GHz only, and this card joins only 5 GHz beside AirDrop", gives the card back to Windows and runs on demand ([#162](https://github.com/zheznanohana/nekodrop/issues/162)). Fix: turn on your router's 5 GHz band, or just use On demand.
- On demand is not affected: everyday internet uses the vendor's Windows driver, and 2.4 GHz works normally.

## Cards that don't work

These don't work today:

- **Qualcomm** (WCN6855 / QCNFA765 / WCN7850 and others): not feasible as a user-mode driver today.
- **Broadcom** (including Broadcom cards in Apple computers): AWDL lives in closed firmware with no open implementation.
- **Some Intel cards**: BE211, the Panther Lake platform (`8086:E440`, which Windows may show as "AX211"), the old Intel 9260, and 9560 on 8th/9th-gen platforms (`9DF0` / `A370`).
- **Other Realtek** (RTL8851BE, RTL8852AE, …) and **other MediaTek** (such as MT7663).
- **USB Wi-Fi adapters and wired Ethernet**: nekodrop uses the PC's built-in PCIe / CNVi Wi-Fi card; a wired adapter can't run AirDrop ([#144](https://github.com/zheznanohana/nekodrop/issues/144)).

## Getting a new card supported

Each chip has to be debugged on real hardware, and the developers can only port cards they have. New cards mostly come from people who own one:

1. Submit the card's details with the [new card template](https://github.com/zheznanohana/nekodrop/issues/new?template=new_card.yml). The developers explain which port could work. If nobody takes it on, the issue is closed for now and can be reopened whenever someone does.
2. To do it yourself, follow the [guide to adding a card](https://github.com/zheznanohana/nekodrop/blob/main/docs/ADDING-A-CARD.md) and open a PR with a diagnostic report showing two-way AirDrop on real hardware. The repository includes an `add-wifi-card` skill for AI coding assistants, so you can try even if drivers are new to you.
3. To support a port by sponsoring, see [Sponsoring](https://github.com/zheznanohana/nekodrop/blob/main/docs/SPONSOR.md).

## If your card isn't detected

Cards are recognized by PCI ID. If yours belongs to a family above but isn't detected, go to **Settings → Card & advanced → Wi-Fi card**, choose the card and its model, and click **Use this model**. A wrong model may keep AirDrop from starting; choose **Automatic** to undo.

Full PCI ID and firmware lists: [Card compatibility](https://github.com/zheznanohana/nekodrop/blob/main/docs/COMPATIBILITY.md) and [Card status](https://github.com/zheznanohana/nekodrop/blob/main/docs/CARDS.md) in the repository.
