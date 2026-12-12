<p align="center">
  <img src="../../app/assets/nekodrop.png" width="128" alt="nekodrop">
</p>

<h1 align="center">nekodrop</h1>

<p align="center">
  <b>AirDrop nativo en Windows usando la tarjeta Wi-Fi integrada de tu portátil sin perder Internet —<br>además de Android Mutual Transmission Alliance, Xiaomi Share, Google Quick Share, Huawei Share, LocalSend y retransmisión inter-ecosistema por reglas.</b><br>
  Sin adaptador USB, sin desactivar Secure Boot, sin máquina virtual Linux y sin Mac.
</p>

<p align="center">
  <a href="../../README.md">简体中文</a> · <a href="README.zh-Hant.md">繁體中文</a> · <a href="README.en.md">English</a> · <a href="README.ja.md">日本語</a> · <a href="README.ko.md">한국어</a> · <a href="README.fr.md">Français</a> · <b>Español</b> · <a href="README.ru.md">Русский</a> · <a href="README.uk.md">Українська</a>
</p>

<p align="center">
  <a href="../../../../releases/latest">Descargar</a> · <a href="../ARCHITECTURE.md">Arquitectura</a> · <a href="../COMPATIBILITY.md">Tarjetas compatibles</a> · <a href="#adaptar-tu-tarjeta-wi-fi">Adaptar tu tarjeta Wi-Fi</a> · <a href="../SPONSOR.md">Ayuda de hardware</a> · <a href="../../CHANGELOG.md">Cambios</a>
</p>

<p align="center">
  <a href="#comunidad"><img alt="QQ Group 1137780084" src="https://img.shields.io/badge/QQ%20Group-1137780084-12b7f5?logo=qq&logoColor=white"></a>
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078d4">
  <img alt="speed" src="../badges/speed.svg">
  <img alt="protocols" src="../badges/protocols.svg">
  <img alt="card" src="../badges/card.svg">
  <img alt="license" src="https://img.shields.io/badge/license-GPL--2.0-blue">
  <a href="#patrocinar"><img alt="Sponsor" src="https://img.shields.io/badge/Sponsor-Buy%20Me%20a%20Coffee%20%7C%20Afdian-946ce6"></a>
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
> **Alerta de Virus / Malware**: La **ÚNICA** fuente oficial de descarga de NekoDrop es [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases); NekoDrop **NO tiene ningún sitio web oficial independiente**. **`neko-drop.com` es un sitio falso malicioso que distribuye virus/troyanos** (su archivo `NekoDrop.v0.1.1.zip` de 67 MB engaña a los usuarios para omitir SmartScreen y otorgar permisos de administrador) — **¡NO descargues ni ejecutes NADA de ese sitio!**

<p align="center">
  <img src="../demo.gif" width="760" alt="Demostración en hardware real: iPhone y Windows 11 intercambiando AirDrop nativo con Intel AX201 integrada manteniendo el Wi-Fi conectado">
  <br>
  <sub>Hardware real: iPhone de serie (sin app) ↔ Windows 11 con Intel AX201 integrada, Wi-Fi en línea en todo momento.</sub>
</p>

## Una aplicación, seis protocolos de envío

| Ecosistema / Protocolo | Dispositivos compatibles | ¿Sin app en el móvil? | Notas |
|---|---|---|---|
| **Apple AirDrop** (AWDL nativo) | iPhone · iPad · Mac | ✅ Nativo | Aparece directamente en la hoja AirDrop de Apple; hasta **74,6 MB/s**; admite **Solo contactos** (inicio con Apple ID o importación de certificado Mac) e iOS / iPadOS 26.x |
| **Android Mutual Transmission Alliance** (MTA v2, experimental) | Probado: OPPO · OnePlus · realme; vivo · Honor sin probar | ✅ Nativo | Descubrimiento por radar BLE y transferencias rápidas bidireccionales en la misma LAN Wi-Fi, con escáner BLE de diagnóstico anonimizado (opcional) |
| **Xiaomi Share** (HyperOS / MIUI, experimental) | Xiaomi, Redmi, HyperOS / MIUI | ✅ Integrado | Inicia sesión una sola vez en tu cuenta Xiaomi mediante QR en NekoDrop. Después, Lyra / mDNS nativo permite enviar y recibir entre PC y móvil en la misma LAN sin QR por transferencia, ADB ni Xiaomi PC Manager. Probado en hardware: PC → móvil con Xiaomi 12S Ultra y 17 Pro Max; móvil → PC con Xiaomi 12S Ultra y 17 Pro Max. La recepción por QR se mantiene como alternativa para dispositivos antiguos |
| **Google Quick Share** (experimental) | Pixel · Samsung · otros Android con Quick Share integrado | ✅ Nativo | Bidireccional en la misma LAN; verifica el código en ambos dispositivos antes de aceptar. Configura el móvil en Todos; aún sin Wi-Fi Direct ni modo contactos (opcional; reporta tu modelo en [#128](../../../../issues/128)) |
| **Huawei Share** (experimental) | Teléfonos y tablets Huawei · HarmonyOS | ✅ Nativo | Bidireccional en la misma LAN; configura el teléfono en Todos para el primer envío. Basado en la implementación Huawei Share de [anDrop](https://github.com/TakeruF/androp) (GPL-3.0); aún sin probar en Windows con dispositivo Huawei (opcional) |
| **LocalSend** (v2, experimental) | Android · iOS · macOS · Windows · Linux | Requiere LocalSend | Alternativa universal en LAN con certificados TLS mutuos, compartiendo el mismo radar e interfaz que AirDrop (opcional) |
| **Retransmisión por reglas** (con diagrama de flujo) | Cualquier par AirDrop ⇄ Android MTA ⇄ LocalSend | — | Convierte tu PC Windows en un puente local sin configuración: define reglas unidireccionales o bidireccionales por dispositivo; solo las fuentes autorizadas se aceptan y reenvían automáticamente (Quick Share y Huawei Share aún no incluidos) |

## Características principales

- **Hasta 74,6 MB/s:** el motor AirDrop nativo en Rust de la v3 movió el mismo archivo de 846 MB a 74,6 MB/s, un 30 % más rápido que el motor anterior; en Intel AX201, 53 MB/s en ambos sentidos y 846 MB transferidos en ~16 s con 0 pérdidas en Intel AX201, envíos consecutivos estables y sin interferencia BLE que desconecte el Wi-Fi de un iPhone desbloqueado ([pruebas](#velocidad)).
- **Mantén el Wi-Fi conectado durante AirDrop:** Intel y MediaTek (MT7902 / MT7925 / MT7922) admiten **modo simultáneo** (Wi-Fi + AirDrop en una sola tarjeta); conserva tu MAC original de Windows (reservas DHCP y filtros MAC intactos) y devuelve limpiamente la tarjeta a Windows ante cifrados no compatibles (como WPA/TKIP mixto).
- **100 % modo usuario, cero controladores de kernel:** Impulsado por un proxy de registros UMDF y 5 backends de radio en espacio de usuario (Intel / MediaTek / Realtek). **Sin desactivar Secure Boot ni modo de firma de pruebas**, con restauración en un clic al Wi-Fi original de Windows.
- **Experiencia nativa en Windows:** Vista radar estilo AirDrop, menú contextual de primer nivel en Windows 11 (**Enviar con nekodrop**), ventana flotante en el borde de la pantalla (arrastra archivos, enlaces o imágenes web a uno o varios dispositivos), Ctrl+V para pegar archivos / capturas / texto, dispositivos predeterminados, panel Compartir de Windows, vista previa en notificaciones con copia en un clic, avisos claros para archivos no compatibles ([tipos compatibles](../FILE-TYPES.md)) y limpieza en un clic.
- **Interruptores experimentales de alto rendimiento (desactivados por defecto):** El modo simultáneo Intel ofrece **Wi-Fi 6 (HE)** y **aceleración de plano de datos** (reordenación STA RX Block Ack de 64 ranuras + doble escritura TAP asíncrona, 156–200 Mbps en descargas multiconexión).
- **Instalar y olvidar:** Instalador único, actualizador automático integrado (canales Stable / Preview, espejos de GitHub opcionales y verificación SHA-256), recuperación automática del servicio y funciones experimentales desactivadas por defecto.

> Consulta la **[Arquitectura](../ARCHITECTURE.md)** y **[Cómo funciona](../HOW-IT-WORKS.md)** para ver cómo colaboran el cliente, los módulos y la tienda de plugins, los seis motores de protocolo, el puente por reglas, las interfaces virtuales y los cinco programas de radio en modo usuario.

## Velocidad

**Motor AirDrop nativo de la v3** (`v3.0.0+`): el mismo archivo de 846 MB al mismo iPhone pasó de 57,3 MB/s con el motor anterior a **74,6 MB/s**, un 30 % más rápido (otra prueba: 68,8 MB/s).

Medido en Intel AX201, Windows 11, `v2.2.9+` en modo de alto rendimiento (HE80 + MTU 1500):

| Dirección | Velocidad | Prueba |
|---|---|---|
| PC → iPhone | **53.00 MB/s** (50.55 MiB/s) | 846 MB en 15.97 s, 99.85 % Block Ack, 0 pérdidas |
| iPhone → PC | **53.28 MB/s** neto (50.81 MiB/s) · 49.66 MB/s extremo a extremo | 846 MB en 15.84 s neto / 17.00 s total, 0 pérdidas |

Intel AX211 (`v2.4.1+`, tras corregir A-MPDU en la familia AX210): PC → iPhone **~20–58 MB/s** en pruebas comunitarias (antes 0.3–4 MB/s; ver [#133](../../../../pull/133)).

Otros datos verificados: Realtek RTL8852CE ~**24.5 MB/s** (bajo demanda); MediaTek MT7902 ~**15 MB/s** RX con A-MPDU bidireccional; Wi-Fi simultáneo Intel multiconexión **156–200 Mbps** con aceleración activada. Metodología: [docs/TESTING.md](../TESTING.md).

## Tarjetas Wi-Fi compatibles

Usa la tarjeta PCIe / CNVi integrada en tu portátil o PC — sin adaptador USB externo. Las tarjetas se clasifican en cinco niveles según pruebas reales:

| Nivel | Criterios |
|---|---|
| <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> | Wi-Fi simultáneo + AirDrop bidireccional estable con **≥ 20 MB/s en ambos sentidos** (con registros) |
| <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> | Wi-Fi simultáneo + AirDrop bidireccional estable y devolución limpia del Wi-Fi a Windows |
| <img src="../badges/tier-gold.png" alt="Gold" height="24"> | AirDrop bidireccional estable en modo Bajo demanda y devolución limpia del Wi-Fi a Windows |
| <img src="../badges/tier-silver.png" alt="Silver" height="24"> | AirDrop bidireccional verificado en hardware real, con limitaciones conocidas o prueba inicial en un solo equipo |
| <img src="../badges/tier-bronze.png" alt="Bronze" height="24"> | Controlador compilado o firmware / DMA verificado, aún sin prueba completa con dispositivos Apple |
| <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> | Sin firmware upstream ni ruta abierta en modo usuario |

| Fabricante | Backend | Tarjetas | Modos | Nivel |
|---|---|---|---|---|
| **Intel** | `iwxradio` | AX201 (Qu/QuZ CNVi estándar, ej. `43F0`) · AX211 (estándar) | Wi-Fi simultáneo / Bajo demanda | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **Intel** | `iwxradio` | AX200 · AX210 · AX203 (Arrow Lake) · AX411 / Killer AX1690 · 9560 · 9462 | Wi-Fi simultáneo / Bajo demanda | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **Intel** | `iwxradio` | Variante poco común AX201 SoF/HR2 ([notas](../AX201-SOF.md), `7AF0` + `SUBSYS_00748086`) | Wi-Fi simultáneo / Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>20 MHz automático en el canal 149</sub> |
| **Intel** | `iwxradio` | AX211 (Meteor Lake CNVi, `8086:7E40`, Ma) | Wi-Fi simultáneo / Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Prueba en una unidad, lento fuera de ch 149</sub> |
| **Intel** | `iwxradio` | BE201 (Wi-Fi 7, CNVi, `8086:A840`) | Simultáneo (exp.) / Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>RX simultáneo se bloquea, reinicio de FW</sub> |
| **Intel** | `iwxradio` | BE200 (Wi-Fi 7, MLD, `8086:272B`) | Simultáneo (experimental) / Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Recepción simultánea entre canales de hasta 25,8 MB/s sin cortar el Wi-Fi; envío ~2,5 MB/s</sub> |
| **Intel** | `iwxradio` | AX211 / BE211 (Panther Lake, Sc CNVi, `8086:E440`, radio GF) | Simultáneo / Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Ambos sentidos en un equipo; sin medición de velocidad aún</sub> |
| **MediaTek / AMD** | `mtradio` | MT7925 / AMD RZ717 | Wi-Fi simultáneo 5 GHz / Bajo demanda | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7902 | Wi-Fi simultáneo 5 GHz / Bajo demanda | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7927 / AMD RZ738 (`14C3:7927` / `6639` / `0738`, Wi-Fi 7) | Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Experimental, probado en una tarjeta</sub> |
| **MediaTek / AMD** | `mtkradio` | MT7922 / AMD RZ616 | Wi-Fi simultáneo 5 GHz / Bajo demanda | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtkradio` | MT7921 / AMD RZ608 | Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Bidireccional; envía a ~0,5 MB/s</sub> |
| **Realtek** | `devourer` | RTL8852CE | Bajo demanda | <img src="../badges/tier-gold.png" alt="Gold" height="24"> |
| **Realtek** | `rtw89radio` | [RTL8922AE (`10EC:8922`, Wi-Fi 7)](../RTL8922AE.md) | Solo bajo demanda | <img src="../badges/tier-gold.png" alt="Gold" height="24"><br><sub>Medido 22–33 MB/s</sub> |
| **Realtek** | `devourer` | RTL8852BE (`10EC:B852` / `B85B`) | Bajo demanda | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Probado en un PC, 32–40 MB/s en ambos sentidos</sub> |
| Otras | — | Qualcomm, Broadcom, Intel BE211 (radio WH), Intel 9260 / 9560 antiguos (8.ª–9.ª gen.), USB | — | <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> |

> **Ascenso y descenso:** Cualquier tarjeta sube de nivel (Bronze → Silver → Gold → Platinum → Diamond) al verificarse con informes de diagnóstico y pruebas de velocidad reales; las regresiones graves sin mantenimiento pueden bajarla de nivel.
> Las tarjetas no listadas no admiten AWDL. Lista completa de PCI IDs y guía de portado: **[Compatibilidad](../COMPATIBILITY.md)** · **[Estado y portado](../CARDS.md)**.

## Adaptar tu tarjeta Wi-Fi

Si tu adaptador no aparece en la lista, utiliza la [**skill `add-wifi-card`**](../../.agents/skills/add-wifi-card/SKILL.md) incluida en el repositorio o delega el trabajo al [**agente open-source `wifi-card-adapter`**](../../.claude/agents/wifi-card-adapter.md).

- La **skill** define el método paso a paso: identificar chip y revisión, evaluar si aplica un backend existente, compilar y validar AirDrop bidireccional y la restauración de Windows Wi-Fi (arranque → [rendimiento Block Ack / A-MPDU](../../.agents/skills/add-wifi-card/references/throughput.md) → modo simultáneo → estabilidad en suspensión/escaneo/devolución, más [flujo de pruebas remotas](../../.agents/skills/add-wifi-card/references/field-testing.md)).
- El **agente** ejecuta la skill de principio a fin: lee el ID de hardware o el issue, evalúa antes de editar, pasa las pruebas offline y entrega un resumen con instrucciones de prueba. Nunca instala controladores ni inicia la radio sin tu confirmación explícita.

1. Clona el repositorio y abre su raíz en tu asistente de programación (la skill ya viene incluida).

   ```powershell
   git clone https://github.com/zheznanohana/nekodrop.git
   cd nekodrop
   ```

2. Copia el primer ID de hardware completo en **Administrador de dispositivos → Adaptadores de red → Propiedades → Detalles → Id. de hardware** y anota tu versión de Windows (o usa el [informe de diagnóstico](../SUPPORT.md#reporting-a-problem-the-diagnostic-report)).
3. En Claude Code escribe «use wifi-card-adapter to adapt my card» o ejecuta `/add-wifi-card`; en Codex ejecuta `$add-wifi-card`. En otros asistentes señala [`.agents/skills/add-wifi-card/SKILL.md`](../../.agents/skills/add-wifi-card/SKILL.md).
4. ¿Prefieres no hacerlo tú mismo? Abre un issue con la plantilla [**New Wi-Fi card**](../../../../issues/new?template=new_card.yml) adjuntando el ID de hardware y un informe de diagnóstico.

> Use `add-wifi-card` to assess and adapt my Wi-Fi card. Its hardware ID is `<full hardware ID>` and my Windows version and build are `<version and build>`. First check whether an existing backend applies, with two-way AirDrop in On-Demand mode as the initial goal.

La compatibilidad real depende de las pruebas en Windows. Si planeas comprar una tarjeta para adaptarla para la comunidad, revisa el **[Programa de ayuda de hardware y registro público](../SPONSOR.md)**.

## Instalación y restauración

> [!WARNING]
> **Aviso legal:** Instalar o usar nekodrop reemplaza o toma el control del controlador de tu tarjeta Wi-Fi y de componentes de red del sistema, lo que conlleva riesgo de fallos de Wi-Fi, conflictos de controladores u otros problemas del sistema. **Se recomienda encarecidamente crear un punto de restauración de Windows antes de instalar o actualizar** (menú Inicio → «Crear un punto de restauración» → activar la protección en la unidad del sistema → «Crear») y respaldar tus datos importantes. Este software se proporciona «tal cual», sin garantía de ningún tipo; lo usas bajo tu propia responsabilidad.

1. Requisitos: **Windows 10 2004+ / Windows 11 x64**, tarjeta Wi-Fi compatible y Bluetooth activado.
2. Descarga `nekodrop-<version>-setup.exe` desde **[Releases](../../../../releases/latest)** y ejecútalo. *(Los instaladores aún no tienen firma digital comercial; si aparece Windows SmartScreen, pulsa **Más información → Ejecutar de todas formas**. Consulta el [aviso de privacidad](../PRIVACY.md).)*
3. Haz clic en el gato morado de la bandeja del sistema y activa **Permitir recepción**. En tu iPhone pon AirDrop en **Todos durante 10 minutos** (o inicia sesión con Apple ID para **Solo contactos**).
4. Para activar **Android Share (MTA)**, **Xiaomi Share**, **Quick Share**, **Huawei Share**, **LocalSend** o **Reglas de retransmisión**, abre **Ajustes → Compartir y retransmisión**. (Desde la preview 2.7.4 una instalación limpia solo trae AirDrop: activa antes el módulo en **Ajustes → Plugins**; las actualizaciones conservan lo que ya tenías.)

**¿Algo falló?** Menú Inicio → **nekodrop - restore Windows Wi-Fi** devuelve la tarjeta Wi-Fi a Windows de inmediato. Más ayuda: [Solución de problemas](../SUPPORT.md).

## Capturas de pantalla

<table>
  <tr>
    <td align="center"><img src="../screenshots/main-radar.png" width="260" alt="Ventana principal: radar"><br><sub>Dispositivos cercanos en el radar</sub></td>
    <td align="center"><img src="../screenshots/send.png" width="230" alt="Ventana de envío"><br><sub>Clic derecho → Enviar con nekodrop</sub></td>
    <td align="center"><img src="../screenshots/wifi.png" width="240" alt="Ventana Wi-Fi"><br><sub>Wi-Fi propio de nekodrop</sub></td>
  </tr>
</table>

Más capturas y guía completa: [Cómo usar nekodrop](../USAGE.md).

## Documentación

| Documento | Contenido |
|---|---|
| [Cómo usar nekodrop](../USAGE.md) | Funciones, instalación, modos, seguridad Wi-Fi, Solo contactos, Android / LocalSend / Retransmisión, actualizaciones y desinstalación |
| [Solución de problemas](../SUPPORT.md) | Errores frecuentes, restauración en un clic y generación de informe de diagnóstico anonimizado |
| [Compatibilidad de tarjetas](../COMPATIBILITY.md) · [Estado](../CARDS.md) | PCI IDs completos, firmwares, notas por tarjeta y guía de portado |
| [Tipos de archivo admitidos](../FILE-TYPES.md) | Reglas y límites al enviar archivos y carpetas |
| [Arquitectura](../ARCHITECTURE.md) · [Cómo funciona](../HOW-IT-WORKS.md) | Diagrama en 4 capas, detalles internos, estado y compilación desde fuente |
| [Créditos](../CREDITS.md) | Colaboradores, código fuente de terceros y licencias |
| [Programa de ayuda de hardware y registro](../SPONSOR.md) | Reglas de subvención de tarjetas Wi-Fi, flujo de solicitud y registro público |
| [Guía de módulos](../MODULE-GUIDE.md) · [Referencia de módulos](../PLUGINS.md) | Cómo crear un módulo, permisos y ajustes, publicación en la tienda |
| [Privacidad](../PRIVACY.md) | A dónde se conecta nekodrop y qué datos envía |
| [Registro de cambios](../../CHANGELOG.md) | Historial completo de versiones Stable y Preview |

## Comunidad

Únete al grupo QQ de usuarios de nekodrop para conversar y compartir registros de pruebas reales: **1137780084**

<p>
  <img src="../community/qq-group.jpg" width="240" alt="Código QR del grupo QQ de nekodrop, número 1137780084">
</p>

Enlace comunitario: [LINUX DO](https://linux.do/).

## Colaboradores

[@ZyphrZero](https://github.com/ZyphrZero) probó AirDrop bidireccional, anchos de canal y modos Wi-Fi en la [variante AX201 SoF/HR2](../AX201-SOF.md).

Gracias a [@BaiBaiAi](https://github.com/BaiBaiAi), [@XXD051030](https://github.com/XXD051030), [@GGBond-cer](https://github.com/GGBond-cer), [@DaiJiequn](https://github.com/DaiJiequn), [@sh17632](https://github.com/sh17632), [@YiHoooong](https://github.com/YiHoooong), [@Yanlyn](https://github.com/Yanlyn), [@lincoo2019](https://github.com/lincoo2019), [@CarzyBilly](https://github.com/CarzyBilly), [@Aobing-code](https://github.com/Aobing-code), [@Futaoj](https://github.com/Futaoj), [@Benson5650](https://github.com/Benson5650), [@FaithAluten](https://github.com/FaithAluten), [@CaoLiang114](https://github.com/CaoLiang114), [@LiGonghao3](https://github.com/LiGonghao3), [@Zhanyuanium](https://github.com/Zhanyuanium), [@fysdm](https://github.com/fysdm), [@xiaohei2333](https://github.com/xiaohei2333), [@dddd-zdf](https://github.com/dddd-zdf), [@xiaoyueRX](https://github.com/xiaoyueRX), [@GUOLTAI](https://github.com/GUOLTAI), [@leod86](https://github.com/leod86), [@jebhi](https://github.com/jebhi) y a todos los que enviaron registros y pruebas. Ver [Créditos](../CREDITS.md#contributors).

Las traducciones de la interfaz (chino tradicional, japonés, coreano, francés, español, ruso y ucraniano) se gestionan en [Crowdin](https://crowdin.com/project/nekodrop). Las cadenas nuevas se completan primero con IA sin aprobar; agradecemos a los hablantes nativos que las revisen y mejoren desde el navegador.

Se agradecen los reportes de errores con un [informe de diagnóstico](../SUPPORT.md#reporting-a-problem-the-diagnostic-report) en [Issues](../../../../issues).

## Patrocinar

Las donaciones se destinan prioritariamente a subvencionar la compra de tarjetas Wi-Fi para colaboradores comunitarios que adapten y prueben nuevos adaptadores en hardware real. Consulta las reglas y el registro público en **[Programa de ayuda de hardware y registro público](../SPONSOR.md)**.

<a href="https://buymeacoffee.com/nanohana"><img alt="Buy Me a Coffee" src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nanohana-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black"></a>
<a href="https://afdian.com/a/nanohana"><img alt="Afdian" src="https://img.shields.io/badge/Afdian-nanohana-946ce6?style=for-the-badge"></a>

## Licencia

**GPL-2.0** ([LICENSE](../../LICENSE)); los componentes de terceros incluidos mantienen sus propias licencias ([detalles](../CREDITS.md#license)).

### Aviso legal y descargo de responsabilidad

- **Proyecto independiente y marcas comerciales**: nekodrop es un proyecto open-source independiente, sin afiliación ni respaldo de Apple, Microsoft, Google, Huawei, Xiaomi, OPPO, vivo, Honor, Intel, MediaTek, Realtek ni ningún fabricante de dispositivos o chips. AirDrop, iPhone, iPad y Mac son marcas de Apple Inc.; Windows es marca de Microsoft Corporation; Intel es marca de Intel Corporation; Quick Share, Huawei Share, Xiaomi Share, LocalSend y demás nombres pertenecen a sus respectivos propietarios y se citan únicamente con fines descriptivos de compatibilidad.
- **Interoperabilidad y cumplimiento**: Este proyecto se basa exclusivamente en controladores open-source públicos, documentación pública e investigación de interoperabilidad, sin código ni documentación confidencial sujeta a NDA. Los usuarios son responsables de cumplir la normativa local de radiofrecuencia y ciberseguridad.
- **Cuentas opcionales, plugins y distribución**: Las funciones de inicio de sesión opcionales (como «Solo contactos») se activan voluntariamente en conexión local directa; este proyecto no recopila, almacena ni retransmite credenciales ni archivos. Los plugins de terceros, temas y cualquier binario distribuido fuera de los [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases) oficiales son responsabilidad exclusiva de sus autores y ajenos a este proyecto.
- **Sin garantía**: nekodrop toma temporalmente el control del adaptador Wi-Fi mediante un proxy en modo usuario. Es software experimental proporcionado «tal cual» (AS IS) bajo GPL-2.0, sin garantía de ningún tipo; el usuario asume todos los riesgos de cortes de red, inestabilidad del sistema o pérdida de datos.

## Historial de estrellas

<a href="https://star-history.com/#zheznanohana/nekodrop&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
  </picture>
</a>
