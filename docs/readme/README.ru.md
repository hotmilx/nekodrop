<p align="center">
  <img src="../../app/assets/nekodrop.png" width="128" alt="nekodrop">
</p>

<h1 align="center">nekodrop</h1>

<p align="center">
  <b>Нативный AirDrop на Windows через встроенный Wi-Fi адаптер ноутбука без отключения интернета —<br>плюс Android Mutual Transmission Alliance, Xiaomi Share, Google Quick Share, Huawei Share, LocalSend и межэкосистемный ретранслятор по правилам.</b><br>
  Без USB-свистка, без отключения Secure Boot, без Linux-виртуалки и без Mac.
</p>

<p align="center">
  <a href="../../README.md">简体中文</a> · <a href="README.zh-Hant.md">繁體中文</a> · <a href="README.en.md">English</a> · <a href="README.ja.md">日本語</a> · <a href="README.ko.md">한국어</a> · <a href="README.fr.md">Français</a> · <a href="README.es.md">Español</a> · <b>Русский</b> · <a href="README.uk.md">Українська</a>
</p>

<p align="center">
  <a href="../../../../releases/latest">Скачать</a> · <a href="../ARCHITECTURE.md">Архитектура</a> · <a href="../COMPATIBILITY.md">Совместимость карт</a> · <a href="#адаптация-вашей-wi-fi-карты">Адаптировать карту</a> · <a href="../SPONSOR.md">Субсидии на железо</a> · <a href="../../CHANGELOG.md">История изменений</a>
</p>

<p align="center">
  <a href="#сообщество"><img alt="QQ Group 1137780084" src="https://img.shields.io/badge/QQ%20Group-1137780084-12b7f5?logo=qq&logoColor=white"></a>
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078d4">
  <img alt="speed" src="../badges/speed.svg">
  <img alt="protocols" src="../badges/protocols.svg">
  <img alt="card" src="../badges/card.svg">
  <img alt="license" src="https://img.shields.io/badge/license-GPL--2.0-blue">
  <a href="#поддержать-проект"><img alt="Sponsor" src="https://img.shields.io/badge/Sponsor-Buy%20Me%20a%20Coffee%20%7C%20Afdian-946ce6"></a>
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
> **Предупреждение о вирусах / вредоносном ПО**: **ЕДИНСТВЕННЫМ** официальным источником загрузки NekoDrop является [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases), отдельного официального сайта у проекта **НЕТ**. **`neko-drop.com` — поддельный вредоносный сайт, распространяющий вирусы/трояны** (его 67 МБ архив `NekoDrop.v0.1.1.zip` подменяет установщик и подталкивает отключить SmartScreen и выдать права администратора) — **НИ В КОЕМ СЛУЧАЕ ничего оттуда не скачивайте и не запускайте!**

<p align="center">
  <img src="../demo.gif" width="760" alt="Демонстрация на реальном железе: iPhone и Windows 11 обмениваются файлами через нативный AirDrop на встроенной Intel AX201 с активным Wi-Fi">
  <br>
  <sub>Реальное железо: стоковый iPhone (без приложений) ↔ Windows 11 со встроенной Intel AX201, Wi-Fi работает непрерывно.</sub>
</p>

## Одно приложение — шесть протоколов обмена

| Экосистема / Протокол | Устройства | Без приложения на телефоне? | Примечания |
|---|---|---|---|
| **Apple AirDrop** (нативный AWDL) | iPhone · iPad · Mac | ✅ Нативно | Появляется прямо в системном меню AirDrop; до **74,6 МБ/с**; поддерживает **Только контакты** (вход по Apple ID или импорт сертификата Mac) и iOS / iPadOS 26.x |
| **Android Mutual Transmission Alliance** (MTA v2, эксперим.) | Проверено: OPPO · OnePlus · realme; vivo · Honor не тестировались | ✅ Нативно | Обнаружение по BLE-радару и быстрая двусторонняя передача в одной Wi-Fi сети, плюс обезличенный BLE-сканер диагностики (выкл. по умолчанию) |
| **Xiaomi Share** (HyperOS / MIUI, эксперим.) | Xiaomi, Redmi, HyperOS / MIUI | ✅ Встроено | Один раз войдите в аккаунт Xiaomi по QR в NekoDrop. Затем нативный Lyra / mDNS обеспечивает передачу ПК ↔ телефон в той же LAN без QR для каждой передачи, ADB и Xiaomi PC Manager. Проверено на реальном оборудовании: ПК → телефон с Xiaomi 12S Ultra и 17 Pro Max; телефон → ПК с Xiaomi 12S Ultra и 17 Pro Max. Приём по QR сохранён как запасной вариант для старых устройств |
| **Google Quick Share** (эксперим.) | Pixel · Samsung · другие Android со встроенным Quick Share | ✅ Нативно | Двусторонняя передача в одной LAN; сверьте код на обоих устройствах перед приёмом. Установите видимость «Все»; Wi-Fi Direct и режим контактов пока не поддерживаются (выкл. по умолчанию; сообщайте о моделях в [#128](../../../../issues/128)) |
| **Huawei Share** (эксперим.) | Смартфоны и планшеты Huawei · HarmonyOS | ✅ Нативно | Двусторонняя передача в одной LAN; выберите «Все» для первой передачи. Основано на реализации Huawei Share из [anDrop](https://github.com/TakeruF/androp) (GPL-3.0); на Windows с устройством Huawei пока не проверено (выкл. по умолчанию) |
| **LocalSend** (v2, эксперим.) | Android · iOS · macOS · Windows · Linux | Нужен LocalSend | Универсальный LAN-вариант с взаимными TLS-сертификатами, использующий тот же радар и интерфейс отправки, что и AirDrop (выкл. по умолчанию) |
| **Релей по правилам** (схема потоков) | Любая пара AirDrop ⇄ Android MTA ⇄ LocalSend | — | Превращает ПК на Windows в локальный мост без настройки: односторонние или двусторонние правила по устройствам; подходящие источники принимаются и пересылаются автоматически (Quick Share и Huawei Share пока не участвуют) |

## Главные особенности

- **До 74,6 МБ/с:** нативный Rust-движок AirDrop в v3 передал тот же файл 846 МБ на 74,6 МБ/с — примерно на 30% быстрее старого движка; на Intel AX201 — 53 МБ/с в обе стороны, 846 МБ за ~16 с с 0 потерь на Intel AX201, стабильные повторные отправки без BLE-помех, сбрасывающих Wi-Fi на разблокированном iPhone ([замеры](#скорость)).
- **Интернет не пропадает во время AirDrop:** Intel и MediaTek (MT7902 / MT7925 / MT7922) работают в **одновременном режиме (Concurrent)** (Wi-Fi + AirDrop на одной карте); по умолчанию сохраняется родной MAC-адрес Windows (DHCP и MAC-фильтры продолжают работать), а при неподдерживаемом шифровании роутера (например, смешанный WPA/TKIP) карта корректно возвращается Windows.
- **Чистый user-mode, без ядерных драйверов:** Работает через UMDF-прокси регистров и 5 радио-бэкендов в пользовательском пространстве (Intel / MediaTek / Realtek). **Не нужно отключать Secure Boot или включать тестовый режим Windows**; откат к штатному Wi-Fi Windows в один клик.
- **Нативный интерфейс Windows:** Радар в стиле AirDrop, пункт первого уровня в контекстном меню Windows 11 (**Отправить через nekodrop**), плавающее окно у края экрана (перетаскивание файлов, ссылок и веб-картинок на одно или несколько устройств), Ctrl+V для отправки файлов / скриншотов / текста, устройства по умолчанию, интеграция с панелью «Поделиться» Windows, предпросмотр в уведомлениях с копированием в буфер в один клик, понятные карточки для неподдерживаемых типов ([поддерживаемые типы](../FILE-TYPES.md)) и очистка очереди в один клик.
- **Экспериментальные ускорители (выкл. по умолчанию):** В одновременном режиме Intel доступны **Wi-Fi 6 (HE)** и **ускорение тракта данных** (64-слотовая переупорядочивание STA RX Block Ack + двойной асинхронный TAP-писатель, 156–200 Мбит/с в многопоточной загрузке).
- **Установил и забыл:** Единый установщик, встроенное автообновление (каналы Stable / Preview, опциональные зеркала GitHub и проверка SHA-256), автовосстановление службы; все рискованные экспериментальные функции выключены по умолчанию.

> Как взаимодействуют клиент, модули и магазин плагинов, шесть движков протоколов, релей, виртуальные интерфейсы и пять пользовательских радиопрограмм — смотрите в **[обзоре архитектуры](../ARCHITECTURE.md)** и **[как это работает](../HOW-IT-WORKS.md)**.

## Скорость

**Нативный движок AirDrop в v3** (`v3.0.0+`): тот же файл 846 МБ на тот же iPhone — 57,3 МБ/с на старом движке и **74,6 МБ/с** на v3, примерно на 30% быстрее (другой замер: 68,8 МБ/с).

Замеры на Intel AX201, Windows 11, `v2.2.9+` в режиме высокой пропускной способности (HE80 + MTU 1500):

| Направление | Скорость | Тест |
|---|---|---|
| ПК → iPhone | **53.00 МБ/с** (50.55 МиБ/с) | 846 МБ за 15.97 с, 99.85% Block Ack, 0 потерь |
| iPhone → ПК | **53.28 МБ/с** чистая (50.81 МиБ/с) · 49.66 МБ/с сквозная | 846 МБ за 15.84 с чистых / 17.00 с всего, 0 потерь |

Intel AX211 (`v2.4.1+`, после исправления A-MPDU семейства AX210): ПК → iPhone **~20–58 МБ/с** по тестам сообщества (ранее 0.3–4 МБ/с; см. [#133](../../../../pull/133)).

Другие подтверждённые результаты: Realtek RTL8852CE ~**24.5 МБ/с** (по запросу); MediaTek MT7902 ~**15 МБ/с** RX с двусторонним A-MPDU; одновременный Wi-Fi Intel в многопотоке **156–200 Мбит/с** с ускорением тракта данных. Методика замеров: [docs/TESTING.md](../TESTING.md).

## Поддерживаемые Wi-Fi карты

Используется встроенная PCIe / CNVi Wi-Fi карта ноутбука или ПК — внешний USB-адаптер не нужен. Карты разделены на пять уровней по реальным тестам:

| Уровень | Критерии |
|---|---|
| <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> | Одновременный Wi-Fi + стабильный двусторонний AirDrop и **≥ 20 МБ/с в обе стороны** (с замерами) |
| <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> | Одновременный Wi-Fi + стабильный двусторонний AirDrop и чистый возврат Wi-Fi системе Windows |
| <img src="../badges/tier-gold.png" alt="Gold" height="24"> | Стабильный двусторонний AirDrop в режиме «По запросу» и чистый возврат Wi-Fi системе Windows |
| <img src="../badges/tier-silver.png" alt="Silver" height="24"> | Двусторонний AirDrop проверен на реальном железе, но есть заметные оговорки или тест лишь на одном ПК |
| <img src="../badges/tier-bronze.png" alt="Bronze" height="24"> | Драйвер собирается или проверен запуск прошивки / DMA, но обмен с устройствами Apple ещё не тестировался |
| <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> | Нет открытой прошивки или открытого пути реализации драйвера в user-mode |

| Вендор | Бэкенд | Карты | Режимы | Уровень |
|---|---|---|---|---|
| **Intel** | `iwxradio` | AX201 (обычные Qu/QuZ CNVi, напр. `43F0`) · AX211 (обычные) | Одновременный Wi-Fi / По запросу | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **Intel** | `iwxradio` | AX200 · AX210 · AX203 (Arrow Lake) · AX411 / Killer AX1690 · 9560 · 9462 | Одновременный Wi-Fi / По запросу | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **Intel** | `iwxradio` | Редкий вариант AX201 SoF/HR2 ([заметки](../AX201-SOF.md), `7AF0` + `SUBSYS_00748086`) | Одновременный Wi-Fi / По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>На канале 149 автоматически 20 МГц</sub> |
| **Intel** | `iwxradio` | AX211 (Meteor Lake CNVi, `8086:7E40`, Ma) | Одновременный Wi-Fi / По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Тест 1 карты, медленно вне ch 149</sub> |
| **Intel** | `iwxradio` | BE201 (Wi-Fi 7, CNVi, `8086:A840`) | Одновременный (эксп.) / По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Зависания RX в concurrent, перезапуск FW</sub> |
| **Intel** | `iwxradio` | BE200 (Wi-Fi 7, MLD, `8086:272B`) | Одновременный (экспериментально) / По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Одновременный приём между каналами до 25,8 МБ/с без разрыва Wi-Fi; отправка ~2,5 МБ/с</sub> |
| **Intel** | `iwxradio` | AX211 / BE211 (Panther Lake, Sc CNVi, `8086:E440`, радио GF) | Одновременный / По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Обе стороны на одной машине; замеров скорости пока нет</sub> |
| **MediaTek / AMD** | `mtradio` | MT7925 / AMD RZ717 | 5 ГГц одновременный Wi-Fi / По запросу | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7902 | 5 ГГц одновременный Wi-Fi / По запросу | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7927 / AMD RZ738 (`14C3:7927` / `6639` / `0738`, Wi-Fi 7) | По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Экспериментально, проверено на одной карте</sub> |
| **MediaTek / AMD** | `mtkradio` | MT7922 / AMD RZ616 | 5 ГГц одновременный Wi-Fi / По запросу | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtkradio` | MT7921 / AMD RZ608 | По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Работает в обе стороны; отправка ~0,5 МБ/с</sub> |
| **Realtek** | `devourer` | RTL8852CE | По запросу | <img src="../badges/tier-gold.png" alt="Gold" height="24"> |
| **Realtek** | `rtw89radio` | [RTL8922AE (`10EC:8922`, Wi-Fi 7)](../RTL8922AE.md) | Только по запросу | <img src="../badges/tier-gold.png" alt="Gold" height="24"><br><sub>Замерено 22–33 МБ/с</sub> |
| **Realtek** | `devourer` | RTL8852BE (`10EC:B852` / `B85B`) | По запросу | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Проверено на одном ПК, 32–40 МБ/с в обе стороны</sub> |
| Другие | — | Qualcomm, Broadcom, Intel BE211 (радио WH), старые Intel 9260 / 9560 (8–9 пок.), USB-адаптеры | — | <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> |

> **Повышение и понижение:** Карта повышается в уровне (Bronze → Silver → Gold → Platinum → Diamond) после подтверждения диагностическим отчётом и замерами скорости; при серьёзных неисправленных регрессиях уровень может быть снижен.
> Неуказанные карты не поддерживают AWDL. Полный список PCI ID, прошивок и руководство по портированию: **[Совместимость карт](../COMPATIBILITY.md)** · **[Статус и портирование](../CARDS.md)**.

## Адаптация вашей Wi-Fi карты

Если вашей карты нет в списке, используйте встроенный в репозиторий [**скилл `add-wifi-card`**](../../.agents/skills/add-wifi-card/SKILL.md) или открытого [**агента `wifi-card-adapter`**](../../.claude/agents/wifi-card-adapter.md).

- **Скилл** описывает поэтапную методику: определить чип и ревизию, оценить применимость бэкенда, собрать и проверить двусторонний AirDrop и возврат Wi-Fi Windows (запуск → [ускорение Block Ack / A-MPDU](../../.agents/skills/add-wifi-card/references/throughput.md) → одновременный режим → стабильность сна/сканирования/возврата, включая [удалённое тестирование с владельцем карты](../../.agents/skills/add-wifi-card/references/field-testing.md)).
- **Агент** выполняет скилл от начала до конца: читает ID оборудования или issue, оценивает до правок, прогоняет офлайн-проверки и формирует инструкцию теста. Он никогда не ставит драйвер и не запускает радио на вашем ПК без явного подтверждения.

1. Клонируйте репозиторий и откройте его корень в вашем ИИ-ассистенте (скилл уже внутри).

   ```powershell
   git clone https://github.com/zheznanohana/nekodrop.git
   cd nekodrop
   ```

2. Скопируйте первый полный ИД оборудования в **Диспетчер устройств → Сетевые адаптеры → Свойства → Сведения → ИД оборудования** и запишите версию Windows (или соберите [отчёт диагностики](../SUPPORT.md#reporting-a-problem-the-diagnostic-report)).
3. В Claude Code напишите «use wifi-card-adapter to adapt my card» или вызовите `/add-wifi-card`; в Codex вызовите `$add-wifi-card`. Для других ассистентов укажите [`.agents/skills/add-wifi-card/SKILL.md`](../../.agents/skills/add-wifi-card/SKILL.md).
4. Не хотите делать сами? Создайте issue по шаблону [**New Wi-Fi card**](../../../../issues/new?template=new_card.yml) с ИД оборудования и отчётом диагностики.

> Use `add-wifi-card` to assess and adapt my Wi-Fi card. Its hardware ID is `<full hardware ID>` and my Windows version and build are `<version and build>`. First check whether an existing backend applies, with two-way AirDrop in On-Demand mode as the initial goal.

Фактическая поддержка зависит от тестов на реальном Windows ПК. Если вы планируете купить карту для портирования и тестирования для сообщества, ознакомьтесь с **[Программой субсидирования оборудования и открытым отчётом](../SPONSOR.md)**.

## Установка и восстановление

На ПК без поддерживаемой Wi-Fi-карты новая установка запускается в режиме локальной сети. Подключите ПК по Ethernet, а iPhone или iPad к той же локальной сети. Откройте на устройстве [LocalSend](https://localsend.org/) и разрешите приложению доступ к локальной сети. На ПК LocalSend включён по умолчанию. Штатный пункт AirDrop на iPhone и iPad использует прямое подключение по Wi-Fi.

### Установка для штатного AirDrop

> [!WARNING]
> **Отказ от ответственности:** Установка и использование nekodrop связаны с заменой или перехватом драйвера Wi-Fi адаптера и сетевых компонентов системы, что несёт риск сбоев Wi-Fi, конфликтов драйверов или других системных неполадок. **Настоятельно рекомендуется создать точку восстановления Windows перед установкой или обновлением** (Пуск → «Создание точки восстановления» → включить защиту для системного диска → «Создать») и сделать резервную копию важных данных. Программа предоставляется «как есть», без каких-либо гарантий; вы используете её на свой страх и риск.

1. Требования: **Windows 10 2004+ / Windows 11 x64**, поддерживаемая Wi-Fi карта, включённый Bluetooth.
2. Скачайте `nekodrop-<version>-setup.exe` из **[Releases](../../../../releases/latest)** и запустите. *(Установщик пока не имеет коммерческой цифровой подписи; если сработает Windows SmartScreen, нажмите **Подробнее → Выполнить в любом случае**. Подробнее в [политике конфиденциальности](../PRIVACY.md).)*
3. Нажмите на фиолетового котика в трее и включите **Разрешить приём**. На iPhone выберите AirDrop **Для всех на 10 минут** (или войдите в Apple ID для режима **Только контакты**).
4. Чтобы включить **Android Share (MTA)**, **Xiaomi Share**, **Quick Share**, **Huawei Share**, **LocalSend** или **Правила релея**, откройте **Настройки → Обмен и релей**. (Начиная с preview 2.7.4 чистая установка включает только AirDrop: сначала включите нужный модуль в **Настройки → Плагины**; при обновлении всё сохраняется.)

**Что-то пошло не так?** Пуск → **nekodrop - restore Windows Wi-Fi** мгновенно вернёт Wi-Fi адаптер штатному драйверу Windows. Подробнее: [Решение проблем](../SUPPORT.md).

## Скриншоты

<table>
  <tr>
    <td align="center"><img src="../screenshots/main-radar.png" width="260" alt="Главное окно: радар"><br><sub>Устройства рядом на радаре</sub></td>
    <td align="center"><img src="../screenshots/send.png" width="230" alt="Окно отправки"><br><sub>ПКМ → Отправить через nekodrop</sub></td>
    <td align="center"><img src="../screenshots/wifi.png" width="240" alt="Окно Wi-Fi"><br><sub>Встроенный Wi-Fi nekodrop</sub></td>
  </tr>
</table>

Больше скриншотов и полное описание: [Руководство пользователя](../USAGE.md).

## Документация

| Документ | Содержание |
|---|---|
| [Руководство пользователя](../USAGE.md) | Все функции, установка, режимы, безопасность Wi-Fi, Только контакты, Android / LocalSend / Релей, обновления и удаление |
| [Решение проблем](../SUPPORT.md) | Частые ошибки, откат в один клик, создание обезличенного отчёта диагностики |
| [Совместимость карт](../COMPATIBILITY.md) · [Статус](../CARDS.md) | Полные PCI ID, прошивки, заметки по картам и руководство по портированию |
| [Поддерживаемые типы файлов](../FILE-TYPES.md) | Правила и ограничения отправки файлов и папок |
| [Архитектура](../ARCHITECTURE.md) · [Как это работает](../HOW-IT-WORKS.md) | 4-уровневая схема, внутреннее устройство, сборка из исходников |
| [Благодарности](../CREDITS.md) | Участники, заимствованный открытый код и лицензии |
| [Программа субсидий на железо и отчёт](../SPONSOR.md) | Правила субсидирования Wi-Fi карт, подача заявок и публичный учёт поступлений/выплат |
| [Гайд по модулям](../MODULE-GUIDE.md) · [Спецификация модулей](../PLUGINS.md) | Создание модулей, разрешения и настройки, публикация в магазине плагинов |
| [Конфиденциальность](../PRIVACY.md) | Куда подключается nekodrop и какие данные передаёт |
| [История изменений](../../CHANGELOG.md) | Полная история сборок Stable и Preview |

## Сообщество

Присоединяйтесь к группе пользователей nekodrop в QQ для общения и обмена логами тестов: **1137780084**

<p>
  <img src="../community/qq-group.jpg" width="240" alt="QR-код группы QQ nekodrop, номер 1137780084">
</p>

Ссылка на сообщество: [LINUX DO](https://linux.do/).

## Участники

[@ZyphrZero](https://github.com/ZyphrZero) протестировал двусторонний AirDrop, ширину каналов и режимы Wi-Fi на [варианте AX201 SoF/HR2](../AX201-SOF.md).

Спасибо [@BaiBaiAi](https://github.com/BaiBaiAi), [@XXD051030](https://github.com/XXD051030), [@GGBond-cer](https://github.com/GGBond-cer), [@DaiJiequn](https://github.com/DaiJiequn), [@sh17632](https://github.com/sh17632), [@YiHoooong](https://github.com/YiHoooong), [@Yanlyn](https://github.com/Yanlyn), [@lincoo2019](https://github.com/lincoo2019), [@CarzyBilly](https://github.com/CarzyBilly), [@Aobing-code](https://github.com/Aobing-code), [@Futaoj](https://github.com/Futaoj), [@Benson5650](https://github.com/Benson5650), [@FaithAluten](https://github.com/FaithAluten), [@CaoLiang114](https://github.com/CaoLiang114), [@LiGonghao3](https://github.com/LiGonghao3), [@Zhanyuanium](https://github.com/Zhanyuanium), [@fysdm](https://github.com/fysdm), [@xiaohei2333](https://github.com/xiaohei2333), [@dddd-zdf](https://github.com/dddd-zdf), [@xiaoyueRX](https://github.com/xiaoyueRX), [@GUOLTAI](https://github.com/GUOLTAI), [@leod86](https://github.com/leod86), [@jebhi](https://github.com/jebhi) и всем, кто присылал логи и отзывы с реального железа. См. [Благодарности](../CREDITS.md#contributors).

Переводы интерфейса (традиционный китайский, японский, корейский, французский, испанский, русский, украинский) ведутся на [Crowdin](https://crowdin.com/project/nekodrop). Новые строки сначала переводятся ИИ со статусом «не подтверждено» — носители языка могут вычитать и улучшить их прямо в браузере.

Сообщения об ошибках с [отчётом диагностики](../SUPPORT.md#reporting-a-problem-the-diagnostic-report) приветствуются в [Issues](../../../../issues).

## Поддержать проект

Пожертвования в первую очередь направляются на субсидирование покупки Wi-Fi карт для контрибьюторов сообщества, портирующих и тестирующих новые адаптеры на реальном железе. Правила и все записи доходов/расходов публикуются в **[Программе субсидирования оборудования и открытом отчёте](../SPONSOR.md)**.

<a href="https://buymeacoffee.com/nanohana"><img alt="Buy Me a Coffee" src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nanohana-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black"></a>
<a href="https://afdian.com/a/nanohana"><img alt="Afdian" src="https://img.shields.io/badge/Afdian-nanohana-946ce6?style=for-the-badge"></a>

## Лицензия

**GPL-2.0** ([LICENSE](../../LICENSE)); встроенные сторонние компоненты сохраняют собственные лицензии ([подробнее](../CREDITS.md#license)).

### Отказ от ответственности и товарные знаки

- **Независимый проект и товарные знаки**: nekodrop — независимый проект с открытым исходным кодом, не связанный и не одобренный Apple, Microsoft, Google, Huawei, Xiaomi, OPPO, vivo, Honor, Intel, MediaTek, Realtek или другими производителями. AirDrop, iPhone, iPad и Mac — товарные знаки Apple Inc.; Windows — товарный знак Microsoft Corporation; Intel — товарный знак Intel Corporation; Quick Share, Huawei Share, Xiaomi Share, LocalSend и прочие названия принадлежат их правообладателям и упоминаются исключительно для описания совместимости.
- **Совместимость и соблюдение законов**: Проект основан исключительно на публичных open-source драйверах, открытых материалах и исследованиях совместимости и не содержит закрытого кода или документации под NDA. Пользователь самостоятельно отвечает за соблюдение местных норм использования радиочастот и законодательства.
- **Опциональные аккаунты, плагины и источники загрузки**: Опциональный вход в аккаунт (например, режим «Только для контактов») включается пользователем добровольно и работает локально напрямую с официальными сервисами; проект не собирает, не хранит и не передаёт учётные данные или файлы. Сторонние плагины, темы и любые сборки вне официальных [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases) находятся исключительно под ответственностью их авторов и не связаны с проектом.
- **Отсутствие гарантий**: Во время работы nekodrop временно берёт управление Wi-Fi адаптером через user-mode прокси. Это экспериментальное ПО, предоставляемое «как есть» (AS IS) по лицензии GPL-2.0 без каких-либо гарантий; все риски обрыва сети, сбоев системы или потери данных пользователь несёт самостоятельно.

## История звёзд

<a href="https://star-history.com/#zheznanohana/nekodrop&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
  </picture>
</a>
