# 支持的网卡

简体中文 · [English](Supported-Cards-en)

nekodrop 不是普通的 App，它要直接驱动网卡芯片，所以**只有专门适配过的网卡才能用**。不是“加个设备 ID 就行”，每个芯片家族都要单独移植一套驱动。

## 怎么看自己是什么网卡

- 打开 **设备管理器 → 网络适配器**，找名字里带 Wi-Fi / Wireless 的那一项。
- 安装程序会自动检查：如果没有受支持的无线网卡，它会拒绝安装，并列出它找到的网卡和原因。
- 不想先装 nekodrop，也可以下载 [`installer/report.ps1`](https://github.com/zheznanohana/nekodrop/blob/main/installer/report.ps1)，运行 `powershell -ExecutionPolicy Bypass -File report.ps1`，它会列出每块无线网卡的 PCI ID 以及 nekodrop 能不能在上面运行。

## 支持列表

“同时”和“按需”是什么意思，见 [两种模式](Modes-Concurrent-vs-On-Demand)。简单说：

- **同时**：一张网卡同时上网 + AirDrop，Windows 的 Wi-Fi 图标会消失，上网改走 nekodrop。
- **按需**：平时 Windows 照常上网，只在收发 AirDrop 时临时借用网卡，借用期间会断网。

### Intel（驱动程序：`iwxradio`）

| 网卡 | 可用模式 | 同时模式能连 2.4 GHz 吗 | 状态 |
|---|---|---|---|
| AX201，以及同平台的 9560 / 9462 / 9461（Qu/QuZ） | 同时 / 按需 | ✅ 能 | ✅ AX201 作者实测；9560 用户实测（[#45](https://github.com/zheznanohana/nekodrop/issues/45)） |
| AX200 | 同时 / 按需 | ✅ 能 | ✅ 用户实测（[#1](https://github.com/zheznanohana/nekodrop/issues/1)、[#4](https://github.com/zheznanohana/nekodrop/issues/4)） |
| AX210 | 同时 / 按需 | ✅ 能 | ✅ 用户实测（[#14](https://github.com/zheznanohana/nekodrop/issues/14)、[#18](https://github.com/zheznanohana/nekodrop/issues/18)） |
| AX211 | 同时 / 按需 | ✅ 能 | ✅ 用户实测（[#29](https://github.com/zheznanohana/nekodrop/issues/29)）；电脑 → iPhone 约 20–58 MB/s |
| AX411 / Killer AX1690 | 同时 / 按需 | ✅ 能 | ✅ 用户实测（[#37](https://github.com/zheznanohana/nekodrop/issues/37)） |
| AX203（Arrow Lake，`8086:7740`）；同一 ID 上的 AX211 | 同时 / 按需 | ✅ 能 | 🧪 实验性；AX203 已真机测过，Arrow Lake 上的 AX211 从 v2.4.5 起支持（[#30](https://github.com/zheznanohana/nekodrop/issues/30)） |
| AX201（SoF / HR2，`8086:7AF0`，子系统 `00748086`） | 同时 / 按需 | ✅ 能 | 🧪 实验性。v2.6.6 起在信道 149 上自动改用 20 MHz，不用手动设置，见 [AX201 SoF 说明](https://github.com/zheznanohana/nekodrop/blob/main/docs/AX201-SOF.md) |
| AX201（Meteor Lake，`8086:7E40`，HR2） | 同时 / 按需 | ✅ 能 | 🧪 实验性，v2.7.10 起支持（[#331](https://github.com/zheznanohana/nekodrop/issues/331)） |
| AX211（Meteor Lake，`8086:7E40`） | 同时 / 按需 | ✅ 能 | 🧪 实验性，v2.5.10 起支持（[#246](https://github.com/zheznanohana/nekodrop/pull/246)）；一台真机上同时模式与 iPhone 双向可用，按需模式未测。iPhone 连着非 149 信道的 Wi-Fi 时电脑 → iPhone 约 0.3 MB/s（[#245](https://github.com/zheznanohana/nekodrop/issues/245)） |
| BE200（Wi-Fi 7，`8086:272B`） | **只有按需** | — | 🧪 实验性。同时模式会让固件崩溃，修好之前选“同时”也按需工作（[#153](https://github.com/zheznanohana/nekodrop/issues/153)） |
| AX211（Lunar Lake，`8086:A840`，子系统 `009x`） | 同时 / 按需 | ✅ 能 | 🧪 实验性，v2.8.7 起支持（[#383](https://github.com/zheznanohana/nekodrop/issues/383)） |
| BE201（Wi-Fi 7，CNVi，`8086:A840`） | 同时（实验性）/ 按需 | ✅ 能 | 🧪 实验性，速度较慢：发送约 2–4 MB/s，接收最高约 8 MB/s。同时模式下 iPhone 发来的大文件可能停住，收大文件请用按需；重新连接 Wi-Fi 会重启固件，约 13–25 秒。同一 ID 的 BE211 不支持 |

### MediaTek / AMD

| 网卡 | 驱动程序 | 可用模式 | 同时模式能连 2.4 GHz 吗 | 状态 |
|---|---|---|---|---|
| MT7902 | `mtradio` | 同时 / 按需 | ❌ **只能连 5 GHz** | ✅ 作者实测双向 AirDrop 与同时上网 |
| MT7925 / AMD RZ717 | `mtradio` | 同时 / 按需 | ❌ **只能连 5 GHz** | ✅ 真机实测双向 AirDrop 与 5 GHz 同时上网 |
| MT7927 / AMD RZ738（Wi-Fi 7） | `mtradio` | **只有按需** | — | 🧪 实验性，v2.7.7 起支持；单卡实测双向 AirDrop，接收约 9 MB/s |
| MT7922 / AMD RZ616 | \`mtkradio\` | 同时 / 按需 | ❌ **只能连 5 GHz** | **Diamond（钻石）**：5 GHz 并发已验证，双向 AirDrop 实测均超过 20 MB/s（[#387](https://github.com/zheznanohana/nekodrop/pull/387)） |
| MT7921 / AMD RZ608 | `mtkradio` | **只有按需** | — | 🧪 实验性；有用户用 RZ608 成功发文件到 iPhone（[#338](https://github.com/zheznanohana/nekodrop/issues/338)）。同时模式曾导致重启后蓝屏，所以只允许按需（[#72](https://github.com/zheznanohana/nekodrop/issues/72)） |

### Realtek

| 网卡 | 驱动程序 | 可用模式 | 状态 |
|---|---|---|---|
| RTL8852CE | `nekodrop-radio-rtl`（基于 winawdl / devourer） | **只有按需** | ✅ 用户实测双向可用，峰值约 24.5 MB/s（[#61](https://github.com/zheznanohana/nekodrop/issues/61)） |
| RTL8852BE | `nekodrop-radio-rtl`（基于 winawdl / devourer） | **只有按需** | 🧪 实验性，v2.8.1 起双向可用；一台 `10EC:B852` 电脑与 iPhone 实测：接收约 32 MB/s，发送 36–40 MB/s（[#350](https://github.com/zheznanohana/nekodrop/pull/350)）。传输进行时，这张卡自带的蓝牙会暂停 |
| RTL8922AE（`10EC:8922`） | `nekodrop-radio-rtw89`（移植自 Linux `rtw89`） | **只有按需** | 🧪 实验性，已与 iPhone 真机双向验证：发送约 22–27 MB/s，接收约 33 MB/s。见 [RTL8922AE 测试记录](https://github.com/zheznanohana/nekodrop/blob/main/docs/RTL8922AE.md)。 |

## 表格里的几个关键词

**“只有按需”是什么意思？** 这张卡的驱动程序只会 AirDrop，不会同时连路由器。你在设置里选“同时上网和 AirDrop”，nekodrop 也会自动按“传文件时临时接管网卡”的方式运行。这不是故障。

**“只能连 5 GHz”是什么意思？** MediaTek 这几张卡在 nekodrop 的驱动下，2.4 GHz 上需要对方确认的帧发不出去，而连路由器的每一帧都需要确认，所以同时模式只能连路由器的 5 GHz。

- 如果你的路由器是双频同名（2.4G 和 5G 用同一个名字），nekodrop 会自动连 5 GHz 那个。
- 如果你家 Wi-Fi **只有 2.4 GHz**，同时模式就连不上。nekodrop 会提示「已改用按需：当前 Wi-Fi 只有 2.4 GHz，这张网卡同时连 Wi-Fi 时只能连 5 GHz」，并把网卡还给 Windows，改按需运行（[#162](https://github.com/zheznanohana/nekodrop/issues/162)）。解决办法：打开路由器的 5 GHz，或者直接用按需模式。
- 按需模式不受影响：平时上网用的是 Windows 原厂驱动，2.4 GHz 照常可用。

## 不支持的网卡

下面这些目前不能用：

- **高通 Qualcomm**（如 WCN6855 / QCNFA765 / WCN7850）：用户态驱动目前做不到。
- **博通 Broadcom**（包括苹果电脑里的博通卡）：AWDL 在闭源固件里，没有开源实现。
- **部分 Intel**：BE211、Panther Lake 平台（`8086:E440`，Windows 里可能显示成“AX211”）、老款 Intel 9260 和 8–9 代平台上的 9560（`9DF0` / `A370`）。
- **其他 Realtek**（如 RTL8851BE、RTL8852AE 等）和**其他 MediaTek**（如 MT7663）。
- **USB 无线网卡、有线网卡**：nekodrop 用的是电脑内置的 PCIe / CNVi 无线网卡，有线网卡跑不了 AirDrop（[#144](https://github.com/zheznanohana/nekodrop/issues/144)）。

## 想让 nekodrop 支持新网卡

每种芯片都要在真机上反复调试，开发者只能适配手上有的卡，所以新网卡主要靠有卡的人一起完成：

1. 用 [新网卡模板](https://github.com/zheznanohana/nekodrop/issues/new?template=new_card.yml) 提交网卡信息，开发者会说明可行的移植路线。没有人接手时 issue 会先关闭，以后有人做随时可以重开。
2. 愿意动手的话，照着 [适配新网卡指南](https://github.com/zheznanohana/nekodrop/blob/main/docs/ADDING-A-CARD.md) 做，完成后提交 PR（附真机双向 AirDrop 的诊断报告）。仓库里带有给 AI 编程助手用的 `add-wifi-card` 技能，不熟悉驱动也可以试。
3. 想用赞助的方式支持适配，见 [赞助说明](https://github.com/zheznanohana/nekodrop/blob/main/docs/SPONSOR.zh-CN.md)。

## 识别不出来怎么办

网卡按 PCI ID 自动识别。如果你的卡属于上面的家族、但没被识别，可以在 **设置 → 网卡与高级 → 无线网卡** 里手动选择网卡和型号，点「使用这个型号」。选错型号可能让 AirDrop 起不来，点「自动识别」就能恢复。

更完整的 PCI ID 和固件清单见仓库里的 [网卡兼容性](https://github.com/zheznanohana/nekodrop/blob/main/docs/COMPATIBILITY.zh-CN.md) 和 [网卡状态](https://github.com/zheznanohana/nekodrop/blob/main/docs/CARDS.zh-CN.md)。
