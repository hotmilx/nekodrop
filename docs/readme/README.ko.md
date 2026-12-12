<p align="center">
  <img src="../../app/assets/nekodrop.png" width="128" alt="nekodrop">
</p>

<h1 align="center">nekodrop</h1>

<p align="center">
  <b>노트북 내장 Wi-Fi 카드로 Windows에서 Wi-Fi 인터넷 연결을 유지한 채 네이티브 AirDrop 송수신 —<br>여기에 Android 상호 전송 연합, Xiaomi Share, Google Quick Share, Huawei Share, LocalSend 및 규칙 기반 크로스 생태계 중계까지 지원합니다.</b><br>
  USB 동글 불필요, Secure Boot 해제 불필요, Linux 가상머신 불필요, Mac 불필요.
</p>

<p align="center">
  <a href="../../README.md">简体中文</a> · <a href="README.zh-Hant.md">繁體中文</a> · <a href="README.en.md">English</a> · <a href="README.ja.md">日本語</a> · <b>한국어</b> · <a href="README.fr.md">Français</a> · <a href="README.es.md">Español</a> · <a href="README.ru.md">Русский</a> · <a href="README.uk.md">Українська</a>
</p>

<p align="center">
  <a href="../../../../releases/latest">다운로드</a> · <a href="../ARCHITECTURE.md">아키텍처</a> · <a href="../COMPATIBILITY.md">지원 카드</a> · <a href="#wi-fi-카드-직접-지원-추가">카드 직접 추가</a> · <a href="../SPONSOR.md">하드웨어 지원금</a> · <a href="../../CHANGELOG.md">변경 기록</a>
</p>

<p align="center">
  <a href="#커뮤니티"><img alt="QQ Group 1137780084" src="https://img.shields.io/badge/QQ%20Group-1137780084-12b7f5?logo=qq&logoColor=white"></a>
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078d4">
  <img alt="speed" src="../badges/speed.svg">
  <img alt="protocols" src="../badges/protocols.svg">
  <img alt="card" src="../badges/card.svg">
  <img alt="license" src="https://img.shields.io/badge/license-GPL--2.0-blue">
  <a href="#후원"><img alt="Sponsor" src="https://img.shields.io/badge/Sponsor-Buy%20Me%20a%20Coffee%20%7C%20Afdian-946ce6"></a>
</p>

<p align="center">
  <a href="https://trendshift.io/repositories/374013?utm_source=trendshift-badge&amp;utm_medium=badge&amp;utm_campaign=badge-trendshift-374013" target="_blank" rel="noopener noreferrer">
    <picture>
      <source media="(prefers-color-scheme: dark)" srcset="https://trendshift.io/api/badge/trendshift/repositories/374013/daily?language=C%23&amp;theme=dark"/>
      <img src="https://trendshift.io/api/badge/trendshift/repositories/374013/daily?language=C%23" alt="zheznanohana%2Fnekodrop | Trendshift" width="250" height="55"/>
    </picture>
  </a>
</p>

> [!CAUTION]
> **바이러스 / 악성코드 경고**: NekoDrop의 **유일한 공식 다운로드 경로**는 이 저장소의 [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases)이며 **별도의 공식 웹사이트는 없습니다**. **`neko-drop.com`은 악성코드(트로이 목마)를 유포하는 가짜 사이트입니다**(67 MB `NekoDrop.v0.1.1.zip`을 유포하며 SmartScreen 우회 및 관리자 권한 허용을 유도함). **절대 다운로드하거나 실행하지 마세요!**

<p align="center">
  <img src="../demo.gif" width="760" alt="실기기 데모: 내장 Intel AX201로 Wi-Fi 연결을 유지하며 iPhone과 Windows 11 간 네이티브 AirDrop 양방향 전송">
  <br>
  <sub>실기기 데모: 별도 앱 없는 iPhone ↔ 내장 Intel AX201 Windows 11, 전송 중 Wi-Fi 상시 연결 유지.</sub>
</p>

## 앱 하나로 6가지 공유 프로토콜 통합

| 생태계 / 프로토콜 | 상대 기기 | 상대 앱 불필요? | 설명 |
|---|---|---|---|
| **Apple AirDrop** (네이티브 AWDL) | iPhone · iPad · Mac | ✅ 네이티브 | Apple AirDrop 목록에 바로 표시, 실측 최대 **74.6 MB/s**; **연락처만** 모드(Apple ID 로그인 또는 Mac 인증서 가져오기) 및 iOS / iPadOS 26.x 지원 |
| **Android 상호 전송 연합** (MTA v2, 실험적) | 검증 완료: OPPO · OnePlus · realme; vivo · Honor 미검증 | ✅ 네이티브 | 동일 Wi-Fi LAN에서 BLE 레이더 자동 탐색 및 고속 양방향 전송, 개인정보 마스킹 BLE 진단 스캐너 내장(기본 꺼짐) |
| **Xiaomi Share** (HyperOS / MIUI, 실험적) | Xiaomi, Redmi, HyperOS / MIUI | ✅ 기본 내장 | NekoDrop에서 QR로 Xiaomi 계정에 최초 1회 로그인하면, 이후 동일 LAN의 네이티브 Lyra / mDNS로 PC ↔ 스마트폰 양방향 전송이 가능합니다(매번 QR, ADB, Xiaomi PC Manager 불필요). 실기기 검증: PC → 스마트폰은 Xiaomi 12S Ultra 및 17 Pro Max, 스마트폰 → PC는 Xiaomi 12S Ultra 및 17 Pro Max. 구형 기기용 QR 수신도 계속 지원합니다 |
| **Google Quick Share** (실험적) | Pixel · Samsung · 기타 Quick Share 내장 Android | ✅ 네이티브 | 동일 LAN 양방향 전송(수신 전 양쪽 인증 코드 확인). 스마트폰 공개 범위를 '모든 사용자'로 설정 필요. Wi-Fi Direct 및 연락처 모드는 미지원(기본 꺼짐, [#128](../../../../issues/128)에서 기기 제보 환영) |
| **Huawei Share** (실험적) | Huawei · HarmonyOS 스마트폰/태블릿 | ✅ 네이티브 | 동일 LAN 양방향 전송(첫 전송 시 '모두에게 공개' 필요). [anDrop](https://github.com/TakeruF/androp)의 Huawei Share 구현(GPL-3.0) 기반이며 Windows 실기기 검증 미완료(기본 꺼짐) |
| **LocalSend** (v2, 실험적) | Android · iOS · macOS · Windows · Linux | 상대에 LocalSend 필요 | 상호 TLS 클라이언트 인증서를 지원하는 범용 LAN 폴백, AirDrop과 동일한 레이더 및 전송 UI 공유(기본 꺼짐) |
| **규칙 기반 크로스 생태계 중계** (흐름도 지원) | AirDrop ⇄ Android MTA ⇄ LocalSend 모든 조합 | — | Windows PC를 설정 없는 로컬 브리지로 활용: 기기별 단방향/양방향 전달 규칙을 설정하면 일치하는 출처만 자동 수신 및 중계(Quick Share와 Huawei Share는 현재 미지원) |

## 주요 특징

- **최대 74.6 MB/s 초고속 직결:** v3 네이티브 Rust AirDrop 엔진으로 같은 846 MB 파일 실측 74.6 MB/s(이전 엔진보다 약 30% 빠름). Intel AX201 양방향 53 MB/s, 846 MB 약 16초 전송·드롭 0, 연속 전송 안정적이며 잠금 해제된 iPhone의 Wi-Fi를 끊는 유휴 BLE 간섭 없음([벤치마크](#속도)).
- **AirDrop 중에도 Wi-Fi 인터넷 유지:** Intel 및 MediaTek(MT7902 / MT7925 / MT7922)에서 **동시 연결(Concurrent) 모드** 지원. 기본으로 원래 Windows Wi-Fi MAC 주소 유지(DHCP 고정 IP, MAC 필터 정상 작동), 미지원 공유기 암호화(WPA/TKIP 혼합 등) 감지 시 안내 후 안전하게 Windows Wi-Fi로 복귀.
- **순수 사용자 모드, 커널 드라이버 불필요:** UMDF 레지스터 프록시 드라이버와 5개의 사용자 모드 무선 백엔드(Intel / MediaTek / Realtek) 기반. **Secure Boot 해제·테스트 서명 모드 불필요**, 문제 시 원클릭으로 기본 Windows Wi-Fi 복구.
- **네이티브 Windows 사용감:** AirDrop 스타일 레이더 뷰, Windows 11 1차 탐색기 우클릭(**nekodrop으로 보내기**), 화면 가장자리 드롭 창(파일·링크·웹 이미지를 한 대 또는 여러 기기로 전송), Ctrl+V 붙여넣기 전송(파일/스크린샷/텍스트), 기본 전송 기기, Windows 공유 시트 연동, 토스트 미리보기 및 원클릭 클립보드 복사, 미지원 파일/폴더 안내 카드([지원 파일 형식](../FILE-TYPES.md)), 대기 목록 일괄 비우기.
- **실험적 고성능 스위치(기본 꺼짐):** Intel 동시 연결 모드에서 **Wi-Fi 6 (HE)** 연결 및 **데이터 플레인 가속**(64슬롯 STA RX Block Ack 재정렬 + 듀얼 비동기 TAP 라이터, 멀티 커넥션 다운로드 실측 156–200 Mbps) 선택 가능.
- **설치 후 신경 쓸 필요 없음:** 단일 설치 파일, 내장 자동 업데이터(Stable / Preview 채널, GitHub 미러 및 SHA-256 검증 지원), 서비스 자동 복구, 고위험 실험 기능은 모두 기본 비활성화.

> 클라이언트, 모듈 및 플러그인 스토어, 6개 프로토콜 엔진, 규칙 중계, 가상 인터페이스, 5개 사용자 모드 라디오 프로그램의 협업 구조는 **[아키텍처 개요](../ARCHITECTURE.md)** 와 [동작 원리](../HOW-IT-WORKS.md)를 참고하세요.

## 속도

**v3 네이티브 AirDrop 엔진**(`v3.0.0+`): 같은 846 MB 파일, 같은 iPhone 기준 이전 엔진 57.3 MB/s → v3 **74.6 MB/s**, 약 30% 빠름(다른 측정 68.8 MB/s).

Intel AX201, Windows 11, `v2.2.9+`, 고성능 모드(HE80 + MTU 1500) 실측:

| 방향 | 속도 | 테스트 |
|---|---|---|
| PC → iPhone | **53.00 MB/s** (50.55 MiB/s) | 846 MB 15.97초, Block Ack 99.85%, 드롭 0 |
| iPhone → PC | 순전송 **53.28 MB/s** (50.81 MiB/s) · 종단간 49.66 MB/s | 846 MB 순수신 15.84초 / 총 17.00초, 드롭 0 |

Intel AX211(`v2.4.1+`, AX210 계열 A-MPDU 수정 이후): PC → iPhone 커뮤니티 실측 **약 20–58 MB/s**(이전 0.3–4 MB/s, [#133](../../../../pull/133) 참고).

기타 검증 수치: Realtek RTL8852CE 약 **24.5 MB/s**(온디맨드); MediaTek MT7902 양방향 A-MPDU 수신 약 **15 MB/s**; Intel 동시 연결 모드(데이터 플레인 가속 활성화) 멀티 Wi-Fi 다운로드 실측 **156–200 Mbps**. 측정 방법은 [docs/TESTING.md](../TESTING.md).

## 지원 Wi-Fi 카드

외장 USB 어댑터 없이 노트북·메인보드 내장 PCIe / CNVi Wi-Fi 카드를 그대로 사용합니다. 실기기 검증과 실측 속도에 따라 5단계 티어로 구분합니다:

| 티어 | 기준 |
|---|---|
| <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> | Wi-Fi 동시 연결 + 안정적 양방향 AirDrop, 실측 **송수신 모두 20 MB/s 이상**(측정 기록 포함) |
| <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> | Wi-Fi 동시 연결 + 안정적 양방향 AirDrop 및 정상적인 Windows Wi-Fi 반환 |
| <img src="../badges/tier-gold.png" alt="Gold" height="24"> | 온디맨드 모드에서 안정적 양방향 AirDrop 및 정상적인 Windows Wi-Fi 반환 |
| <img src="../badges/tier-silver.png" alt="Silver" height="24"> | 실기기 양방향 AirDrop 확인 완료, 단 알려진 제한 사항 존재 또는 단일 기기 초기 검증 |
| <img src="../badges/tier-bronze.png" alt="Bronze" height="24"> | 내장 드라이버 빌드 완료 또는 펌웨어 / DMA 구동 확인(Apple 기기 종단간 미검증) |
| <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> | 업스트림 펌웨어 또는 오픈 사용자 모드 드라이버 경로 없음 |

| 제조사 | 백엔드 | 모델 | 연결 모드 | 티어 |
|---|---|---|---|---|
| **Intel** | `iwxradio` | AX201(일반 Qu/QuZ CNVi, 예: `43F0`) · AX211(표준) | 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **Intel** | `iwxradio` | AX200 · AX210 · AX203(Arrow Lake) · AX411 / Killer AX1690 · 9560 · 9462 | 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **Intel** | `iwxradio` | 희귀 AX201 SoF/HR2 변종([참고](../AX201-SOF.md), `7AF0` + `SUBSYS_00748086`) | 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>ch 149에서 자동으로 20 MHz 사용</sub> |
| **Intel** | `iwxradio` | AX211(Meteor Lake CNVi, `8086:7E40`, Ma) | 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>단일 카드 테스트, ch 149 외 저속</sub> |
| **Intel** | `iwxradio` | BE201(Wi-Fi 7, CNVi, `8086:A840`) | 동시(실험적) / 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>동시 수신 정지, 재연결 시 FW 재시작</sub> |
| **Intel** | `iwxradio` | BE200(Wi-Fi 7, MLD, `8086:272B`) | 동시 연결(실험적) / 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>교차 채널 동시 연결 수신 최대 25.8 MB/s·Wi-Fi 유지, 송신 약 2.5 MB/s</sub> |
| **Intel** | `iwxradio` | AX211 / BE211(Panther Lake, Sc CNVi, `8086:E440`, GF 라디오) | 동시 연결 / 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>단일 기기 양방향 확인, 속도 기록 없음</sub> |
| **MediaTek / AMD** | `mtradio` | MT7925 / AMD RZ717 | 5 GHz 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7902 | 5 GHz 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7927 / AMD RZ738(`14C3:7927` / `6639` / `0738`, Wi-Fi 7) | 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>실험적, 카드 1개로 검증</sub> |
| **MediaTek / AMD** | `mtkradio` | MT7922 / AMD RZ616 | 5 GHz 동시 Wi-Fi / 온디맨드 | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtkradio` | MT7921 / AMD RZ608 | 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>양방향 동작, 전송 약 0.5 MB/s</sub> |
| **Realtek** | `devourer` | RTL8852CE | 온디맨드 | <img src="../badges/tier-gold.png" alt="Gold" height="24"> |
| **Realtek** | `rtw89radio` | [RTL8922AE(`10EC:8922`, Wi-Fi 7)](../RTL8922AE.md) | 온디맨드 전용 | <img src="../badges/tier-gold.png" alt="Gold" height="24"><br><sub>실측 22–33 MB/s</sub> |
| **Realtek** | `devourer` | RTL8852BE(`10EC:B852` / `B85B`) | 온디맨드 | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>PC 1대 실측, 양방향 32–40 MB/s</sub> |
| 기타 | — | Qualcomm, Broadcom, Intel BE211(WH 라디오), 구형 Intel 9260 / 9560(8–9세대), USB 어댑터 | — | <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> |

> **승급 및 강등:** 실기기 진단 보고서와 기준 속도 측정 기록을 제출하면 티어가 승급되며(Bronze → Silver → Gold → Platinum → Diamond), 심각한 회귀가 장기간 방치되면 강등될 수 있습니다.
> 목록에 없는 카드는 AWDL을 지원하지 않습니다. 전체 PCI ID, 펌웨어 및 포팅 가이드: **[카드 호환성](../COMPATIBILITY.md)** · **[카드 현황 및 포팅](../CARDS.md)**.

## Wi-Fi 카드 직접 지원 추가

사용 중인 카드가 호환 목록에 없다면 저장소에 포함된 [**`add-wifi-card` 스킬**](../../.agents/skills/add-wifi-card/SKILL.md) 또는 오픈소스 [**`wifi-card-adapter` 에이전트**](../../.claude/agents/wifi-card-adapter.md)를 사용할 수 있습니다.

- **스킬**은 포팅 절차서입니다: 칩셋과 리비전을 식별하고 기존 백엔드 재사용 여부를 판단해 빌드·양방향 AirDrop·Windows Wi-Fi 복구까지 단계별로 안내합니다(구동 → [속도 최적화](../../.agents/skills/add-wifi-card/references/throughput.md) → 동시 모드 → 절전/스캔/반환 안정성, [원격 실기기 테스트 절차](../../.agents/skills/add-wifi-card/references/field-testing.md) 포함).
- **에이전트**는 이 스킬을 처음부터 끝까지 수행합니다: 하드웨어 ID나 issue를 읽고 수정 전 평가, 오프라인 검증을 거쳐 변경 요약과 테스트 절차를 제공합니다. 테스트 PC임을 명시적으로 확인하지 않으면 드라이버 설치나 라디오 실행을 하지 않습니다.

1. 저장소를 클론하고 코딩 어시스턴트에서 `nekodrop` 루트를 엽니다(스킬 기본 포함).

   ```powershell
   git clone https://github.com/zheznanohana/nekodrop.git
   cd nekodrop
   ```

2. **장치 관리자 → 네트워크 어댑터 → 속성 → 자세히 → 하드웨어 ID**에서 첫 번째 전체 ID를 복사하고 Windows 버전을 기록합니다([진단 보고서](../SUPPORT.md#reporting-a-problem-the-diagnostic-report)로도 수집 가능).
3. Claude Code에서 "use wifi-card-adapter to adapt my card" 또는 `/add-wifi-card`를 실행하고, Codex에서는 `$add-wifi-card`를 실행합니다. 기타 어시스턴트는 [`.agents/skills/add-wifi-card/SKILL.md`](../../.agents/skills/add-wifi-card/SKILL.md)를 참조하세요.
4. 직접 작업하기 어렵다면 [**New Wi-Fi card** 이슈 템플릿](../../../../issues/new?template=new_card.yml)으로 하드웨어 ID와 진단 보고서를 제출하세요.

> Use `add-wifi-card` to assess and adapt my Wi-Fi card. Its hardware ID is `<full hardware ID>` and my Windows version and build are `<version and build>`. First check whether an existing backend applies, with two-way AirDrop in On-Demand mode as the initial goal.

실제 지원 여부는 Windows 실기기 검증 결과에 따릅니다. 커뮤니티 포팅을 위해 카드를 직접 구매하는 경우 **[하드웨어 지원금 프로그램 및 수지 기록](../SPONSOR.md)** 에서 보조금을 신청할 수 있습니다.

## 설치 및 복구

> [!WARNING]
> **면책 조항:** nekodrop을 설치 및 사용하면 Wi-Fi 카드 드라이버와 시스템 네트워크 구성 요소를 교체하거나 제어하게 되므로 Wi-Fi 오류, 드라이버 충돌 또는 기타 시스템 문제가 발생할 수 있습니다. **설치 또는 업그레이드 전에 Windows 시스템 복원 지점을 만드는 것을 강력히 권장합니다**(시작 메뉴에서 "복원 지점 만들기" 검색 → 시스템 드라이브 보호 활성화 → "만들기" 클릭). 중요한 데이터도 미리 백업하세요. 본 소프트웨어는 어떠한 보증도 없이 "있는 그대로" 제공되며, 사용에 따른 위험과 손실은 사용자 본인이 부담합니다.

1. 요구 사항: **Windows 10 2004+ / Windows 11 x64**, 지원 Wi-Fi 카드, Bluetooth 활성화.
2. **[Releases](../../../../releases/latest)**에서 `nekodrop-<version>-setup.exe`를 다운로드해 실행합니다. *(현재 코드 서명이 없으므로 Windows SmartScreen이 표시되면 **추가 정보 → 실행**을 클릭하세요. 자세한 내용은 [개인정보 안내](../PRIVACY.md) 참고)*
3. 시스템 트레이의 보라색 고양이 아이콘을 클릭해 **수신 허용**을 켜고, iPhone AirDrop을 **모든 사람(10분 동안)**으로 설정합니다(또는 Apple ID 로그인으로 **연락처만** 사용).
4. **Android Share (MTA)**, **Xiaomi Share**, **Quick Share**, **Huawei Share**, **LocalSend**, **중계 규칙**을 쓰려면 **설정 → 공유 및 중계**에서 켜세요. (프리뷰 2.7.4부터 신규 설치는 AirDrop만 포함되므로 먼저 **설정 → 플러그인**에서 해당 모듈을 켜야 합니다. 업데이트 사용자는 기존 설정 유지)

**문제가 생겼을 때 원클릭 복구:** 시작 메뉴 → **nekodrop - restore Windows Wi-Fi**를 실행하면 즉시 기본 Windows 드라이버로 복구됩니다. 자세한 내용은 [문제 해결](../SUPPORT.md).

## 스크린샷

<table>
  <tr>
    <td align="center"><img src="../screenshots/main-radar.png" width="260" alt="메인 창: 레이더"><br><sub>레이더 위 주변 기기</sub></td>
    <td align="center"><img src="../screenshots/send.png" width="230" alt="전송 창"><br><sub>우클릭 → nekodrop으로 보내기</sub></td>
    <td align="center"><img src="../screenshots/wifi.png" width="240" alt="Wi-Fi 창"><br><sub>nekodrop 자체 Wi-Fi</sub></td>
  </tr>
</table>

더 많은 스크린샷과 전체 기능 안내: [사용 가이드](../USAGE.md).

## 문서

| 문서 | 내용 |
|---|---|
| [사용 가이드](../USAGE.md) | 전체 기능, 설치 세부 사항, 동작 모드, Wi-Fi 보안, 연락처만, Android / LocalSend / 중계, 업데이트 및 제거 |
| [문제 해결](../SUPPORT.md) | 자주 발생하는 문제, 원클릭 복구, 마스킹된 진단 보고서 생성 |
| [카드 호환성](../COMPATIBILITY.md) · [카드 현황](../CARDS.md) | 전체 PCI ID, 펌웨어, 카드별 참고 사항, 새 카드 포팅 가이드 |
| [지원 파일 형식](../FILE-TYPES.md) | 파일/폴더 전송 규칙 및 제한 사항 |
| [아키텍처 개요](../ARCHITECTURE.md) · [동작 원리](../HOW-IT-WORKS.md) | 4계층 아키텍처 다이어그램, 내부 구조, 진행 상황, 소스 빌드 |
| [크레딧](../CREDITS.md) | 기여자, 업스트림 코드 출처, 라이선스 |
| [하드웨어 지원금 프로그램 및 수지 기록](../SPONSOR.md) | Wi-Fi 카드 보조금 규칙, 신청 절차, 공개 수입/지출 로그 |
| [모듈 제작 가이드](../MODULE-GUIDE.md) · [모듈 명세](../PLUGINS.md) | 모듈 작성, 권한 및 설정, 플러그인 스토어 등록 |
| [개인정보 안내](../PRIVACY.md) | nekodrop의 네트워크 연결 대상 및 전송 데이터 |
| [변경 기록](../../CHANGELOG.md) | Stable 및 Preview 전체 릴리스 이력 |

## 커뮤니티

실기기 테스트 결과 공유 및 소통을 위한 nekodrop 사용자 QQ 그룹: **1137780084**

<p>
  <img src="../community/qq-group.jpg" width="240" alt="nekodrop QQ 그룹 QR 코드, 번호 1137780084">
</p>

커뮤니티 링크: [LINUX DO](https://linux.do/).

## 기여자

[@ZyphrZero](https://github.com/ZyphrZero) 님이 [AX201 SoF/HR2 변종](../AX201-SOF.md)에서 양방향 AirDrop, 채널 폭 및 Wi-Fi 모드를 실기기 검증했습니다.

[@BaiBaiAi](https://github.com/BaiBaiAi), [@XXD051030](https://github.com/XXD051030), [@GGBond-cer](https://github.com/GGBond-cer), [@DaiJiequn](https://github.com/DaiJiequn), [@sh17632](https://github.com/sh17632), [@YiHoooong](https://github.com/YiHoooong), [@Yanlyn](https://github.com/Yanlyn), [@lincoo2019](https://github.com/lincoo2019), [@CarzyBilly](https://github.com/CarzyBilly), [@Aobing-code](https://github.com/Aobing-code), [@Futaoj](https://github.com/Futaoj), [@Benson5650](https://github.com/Benson5650), [@FaithAluten](https://github.com/FaithAluten), [@CaoLiang114](https://github.com/CaoLiang114), [@LiGonghao3](https://github.com/LiGonghao3), [@Zhanyuanium](https://github.com/Zhanyuanium), [@fysdm](https://github.com/fysdm), [@xiaohei2333](https://github.com/xiaohei2333), [@dddd-zdf](https://github.com/dddd-zdf), [@xiaoyueRX](https://github.com/xiaoyueRX), [@GUOLTAI](https://github.com/GUOLTAI), [@leod86](https://github.com/leod86), [@jebhi](https://github.com/jebhi) 님과 로그·실기기 피드백을 보내주신 모든 분들께 감사드립니다. 자세한 내용은 [크레딧](../CREDITS.md#contributors).

UI 번역(중국어 번체, 일본어, 한국어, 프랑스어, 스페인어, 러시아어, 우크라이나어)은 [Crowdin](https://crowdin.com/project/nekodrop)에서 협업합니다. 새 문구는 AI가 먼저 채워 미승인 상태로 두므로 원어민의 검토와 개선을 환영합니다.

버그 제보는 [진단 보고서](../SUPPORT.md#reporting-a-problem-the-diagnostic-report)와 함께 [Issues](../../../../issues)에 올려주세요.

## 후원

후원금은 커뮤니티 기여자가 새 어댑터 포팅 및 실기기 검증을 위해 Wi-Fi 카드를 구매하는 비용을 보조하는 데 우선 사용됩니다. 규칙과 모든 수입/지출 내역은 **[하드웨어 지원금 프로그램 및 수지 기록](../SPONSOR.md)**에 공개됩니다.

<a href="https://buymeacoffee.com/nanohana"><img alt="Buy Me a Coffee" src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nanohana-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black"></a>
<a href="https://afdian.com/a/nanohana"><img alt="Afdian" src="https://img.shields.io/badge/Afdian-nanohana-946ce6?style=for-the-badge"></a>

## 라이선스

**GPL-2.0** ([LICENSE](../../LICENSE)); 번들된 서드파티 구성 요소는 각 라이선스를 따릅니다([세부 정보](../CREDITS.md#license)).

### 면책 조항

- **독립 프로젝트 및 상표 고지**: nekodrop은 독립 오픈소스 프로젝트이며 Apple, Microsoft, Google, Huawei, Xiaomi, OPPO, vivo, Honor, Intel, MediaTek, Realtek 또는 기타 기기·칩셋 제조사와 제휴·후원·공식 승인 관계가 없습니다. AirDrop, iPhone, iPad, Mac은 Apple Inc.의 상표이며, Windows는 Microsoft Corporation, Intel은 Intel Corporation의 상표입니다. Quick Share, Huawei Share, Xiaomi Share, LocalSend 등 기타 명칭은 각 권리자에게 귀속되며 호환성 설명 목적으로만 표기됩니다.
- **상호운용성 및 법규 준수**: 본 프로젝트는 공개된 오픈소스 드라이버, 공개 프로토콜 자료 및 상호운용성 연구만을 기반으로 제작되었으며 비밀유지계약(NDA) 대상 비공개 코드나 내부 문서를 포함하지 않습니다. 사용자는 거주 지역의 전파법·네트워크 보안 관련 법령을 준수할 책임이 있습니다.
- **선택적 계정, 플러그인 및 배포 경로**: '연락처만' 등 선택적 로그인 기능은 사용자가 직접 활성화하여 로컬 기기에서 공식 서비스로 직접 연결하며, 본 프로젝트는 계정 자격 증명이나 전송 파일을 수집·저장·중계하지 않습니다. 서드파티 플러그인·테마 및 본 저장소의 공식 [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases) 외부에서 배포된 모든 파일은 각 배포자의 책임이며 본 프로젝트와 무관합니다.
- **무보증**: nekodrop은 실행 중 사용자 모드 프록시를 통해 Wi-Fi 어댑터를 일시적으로 제어하는 실험적 소프트웨어이며, GPL-2.0에 따라 어떠한 보증도 없이 '있는 그대로(AS IS)' 제공됩니다. 사용으로 인한 네트워크 끊김, 시스템 오류, 데이터 손실 또는 호환성 문제의 책임은 사용자 본인에게 있습니다.

## Star 추이

<a href="https://star-history.com/#zheznanohana/nekodrop&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
  </picture>
</a>
