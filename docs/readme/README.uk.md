<p align="center">
  <img src="../../app/assets/nekodrop.png" width="128" alt="nekodrop">
</p>

<h1 align="center">nekodrop</h1>

<p align="center">
  <b>Нативний AirDrop на Windows через вбудований Wi-Fi адаптер ноутбука без втрати інтернету —<br>плюс Android Mutual Transmission Alliance, Xiaomi Share, Google Quick Share, Huawei Share, LocalSend і міжекосистемний ретранслятор за правилами.</b><br>
  Без USB-адаптера, без вимкнення Secure Boot, без Linux-віртуалки і без Mac.
</p>

<p align="center">
  <a href="../../README.md">简体中文</a> · <a href="README.zh-Hant.md">繁體中文</a> · <a href="README.en.md">English</a> · <a href="README.ja.md">日本語</a> · <a href="README.ko.md">한국어</a> · <a href="README.fr.md">Français</a> · <a href="README.es.md">Español</a> · <a href="README.ru.md">Русский</a> · <b>Українська</b>
</p>

<p align="center">
  <a href="../../../../releases/latest">Завантажити</a> · <a href="../ARCHITECTURE.md">Архітектура</a> · <a href="../COMPATIBILITY.md">Сумісність карт</a> · <a href="#адаптація-вашої-wi-fi-карти">Адаптувати карту</a> · <a href="../SPONSOR.md">Субсидії на залізо</a> · <a href="../../CHANGELOG.md">Історія змін</a>
</p>

<p align="center">
  <a href="#спільнота"><img alt="QQ Group 1137780084" src="https://img.shields.io/badge/QQ%20Group-1137780084-12b7f5?logo=qq&logoColor=white"></a>
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078d4">
  <img alt="speed" src="../badges/speed.svg">
  <img alt="protocols" src="../badges/protocols.svg">
  <img alt="card" src="../badges/card.svg">
  <img alt="license" src="https://img.shields.io/badge/license-GPL--2.0-blue">
  <a href="#підтримати-проєкт"><img alt="Sponsor" src="https://img.shields.io/badge/Sponsor-Buy%20Me%20a%20Coffee%20%7C%20Afdian-946ce6"></a>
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
> **Попередження про віруси / шкідливе ПЗ**: **ЄДИНИМ** офіційним джерелом завантаження NekoDrop є [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases), окремого офіційного сайту у проєкту **НЕМАЄ**. **`neko-drop.com` — підроблений шкідливий сайт, що поширює віруси/трояни** (його 67 МБ архів `NekoDrop.v0.1.1.zip` підміняє інсталятор і змушує обійти SmartScreen та надати права адміністратора) — **НІ В ЯКОМУ РАЗІ нічого звідти не завантажуйте та не запускайте!**

<p align="center">
  <img src="../demo.gif" width="760" alt="Демонстрація на реальному залізі: iPhone і Windows 11 обмінюються файлами через нативний AirDrop на вбудованій Intel AX201 з активним Wi-Fi">
  <br>
  <sub>Реальне залізо: стоковий iPhone (без додатків) ↔ Windows 11 із вбудованою Intel AX201, Wi-Fi працює безперервно.</sub>
</p>

## Один застосунок — шість протоколів обміну

| Екосистема / Протокол | Пристрої | Без додатка на телефоні? | Примітки |
|---|---|---|---|
| **Apple AirDrop** (нативний AWDL) | iPhone · iPad · Mac | ✅ Нативно | З'являється прямо в системному меню AirDrop; до **74,6 МБ/с**; підтримує **Лише контакти** (вхід через Apple ID або імпорт сертифіката Mac) та iOS / iPadOS 26.x |
| **Android Mutual Transmission Alliance** (MTA v2, експерим.) | Перевірено: OPPO · OnePlus · realme; vivo · Honor не тестувалися | ✅ Нативно | Виявлення через BLE-радар та швидка двостороння передача в одній мережі Wi-Fi, плюс знеособлений BLE-сканер діагностики (вимк. за замовчуванням) |
| **Xiaomi Share** (HyperOS / MIUI, експерим.) | Xiaomi, Redmi, HyperOS / MIUI | ✅ Вбудовано | Один раз увійдіть в акаунт Xiaomi за QR у NekoDrop. Далі нативний Lyra / mDNS забезпечує передавання ПК ↔ телефон у тій самій LAN без QR для кожної передачі, ADB чи Xiaomi PC Manager. Перевірено на реальному обладнанні: ПК → телефон із Xiaomi 12S Ultra та 17 Pro Max; телефон → ПК із Xiaomi 12S Ultra та 17 Pro Max. Приймання за QR збережено для старих пристроїв |
| **Google Quick Share** (експерим.) | Pixel · Samsung · інші Android із вбудованим Quick Share | ✅ Нативно | Двостороння передача в одній LAN; звірте код на обох пристроях перед прийомом. Встановіть видимість «Усі»; Wi-Fi Direct і режим контактів поки не підтримуються (вимк. за замовчуванням; повідомляйте моделі в [#128](../../../../issues/128)) |
| **Huawei Share** (експерим.) | Смартфони та планшети Huawei · HarmonyOS | ✅ Нативно | Двостороння передача в одній LAN; оберіть «Усі» для першої передачі. Базується на реалізації Huawei Share з [anDrop](https://github.com/TakeruF/androp) (GPL-3.0); на Windows із пристроєм Huawei ще не перевірено (вимк. за замовчуванням) |
| **LocalSend** (v2, експерим.) | Android · iOS · macOS · Windows · Linux | Потрібен LocalSend | Універсальний LAN-варіант із взаємними TLS-сертифікатами, що використовує той самий радар та інтерфейс надсилання, як AirDrop (вимк. за замовчуванням) |
| **Релей за правилами** (схема потоків) | Будь-яка пара AirDrop ⇄ Android MTA ⇄ LocalSend | — | Перетворює ПК на Windows на локальний міст без налаштування: односторонні або двосторонні правила для пристроїв; відповідні джерела приймаються та пересилаються автоматично (Quick Share і Huawei Share поки не беруть участі) |

## Ключові переваги

- **До 74,6 МБ/с:** нативний Rust-рушій AirDrop у v3 передав той самий файл 846 МБ на 74,6 МБ/с — приблизно на 30% швидше за старий рушій; на Intel AX201 — 53 МБ/с в обидва боки, 846 МБ за ~16 с із 0 втрат на Intel AX201, стабільні послідовні відправки без BLE-перешкод, що скидають Wi-Fi на розблокованому iPhone ([виміри](#швидкість)).
- **Інтернет не зникає під час AirDrop:** Intel та MediaTek (MT7902 / MT7925 / MT7922) підтримують **одночасний режим (Concurrent)** (Wi-Fi + AirDrop на одній карті); за замовчуванням зберігається рідна MAC-адреса Windows (DHCP і MAC-фільтри продовжують працювати), а при непідтримуваному шифруванні роутера (напр., змішаний WPA/TKIP) карта коректно повертається Windows.
- **Чистий user-mode, без драйверів ядра:** Працює через UMDF-проксі регістрів та 5 радіобекендів в просторі користувача (Intel / MediaTek / Realtek). **Не потрібно вимикати Secure Boot або вмикати тестовий режим Windows**; повернення до штатного Wi-Fi Windows в один клік.
- **Нативний інтерфейс Windows:** Радар у стилі AirDrop, пункт першого рівня у контекстному меню Windows 11 (**Надіслати через nekodrop**), плаваюче вікно біля краю екрана (перетягування файлів, посилань та веб-зображень на один чи кілька пристроїв), Ctrl+V для надсилання файлів / скриншотів / тексту, пристрої за замовчуванням, інтеграція з панеллю «Поділитися» Windows, попередній перегляд у сповіщеннях із копіюванням у буфер в один клік, зрозумілі картки для непідтримуваних типів ([підтримувані типи](../FILE-TYPES.md)) та очищення черги в один клік.
- **Експериментальні прискорювачі (вимк. за замовчуванням):** В одночасному режимі Intel доступні **Wi-Fi 6 (HE)** та **прискорення тракту даних** (64-слотове перевпорядкування STA RX Block Ack + подвійний асинхронний TAP-записувач, 156–200 Мбіт/с у багатопотоковому завантаженні).
- **Встановив і забув:** Єдиний інсталятор, вбудоване автооновлення (канали Stable / Preview, опціональні дзеркала GitHub і перевірка SHA-256), автовідновлення служби; усі ризиковані експериментальні функції вимкнені за замовчуванням.

> Як взаємодіють клієнт, модулі й магазин плагінів, шість рушіїв протоколів, релей, віртуальні інтерфейси та п'ять користувацьких радіопрограм — дивіться в **[огляді архітектури](../ARCHITECTURE.md)** та **[як це працює](../HOW-IT-WORKS.md)**.

## Швидкість

**Нативний рушій AirDrop у v3** (`v3.0.0+`): той самий файл 846 МБ на той самий iPhone — 57,3 МБ/с на старому рушії та **74,6 МБ/с** на v3, приблизно на 30% швидше (інший вимір: 68,8 МБ/с).

Виміряно на Intel AX201, Windows 11, `v2.2.9+` у режимі високої пропускної здатності (HE80 + MTU 1500):

| Напрямок | Швидкість | Тест |
|---|---|---|
| ПК → iPhone | **53.00 МБ/с** (50.55 МіБ/с) | 846 МБ за 15.97 с, 99.85% Block Ack, 0 втрат |
| iPhone → ПК | **53.28 МБ/с** чиста (50.81 МіБ/с) · 49.66 МБ/с наскрізна | 846 МБ за 15.84 с чистих / 17.00 с усього, 0 втрат |

Intel AX211 (`v2.4.1+`, після виправлення A-MPDU сімейства AX210): ПК → iPhone **~20–58 МБ/с** у тестах спільноти (раніше 0.3–4 МБ/с; див. [#133](../../../../pull/133)).

Інші підтверджені результати: Realtek RTL8852CE ~**24.5 МБ/с** (за запитом); MediaTek MT7902 ~**15 МБ/с** RX із двостороннім A-MPDU; одночасний Wi-Fi Intel у багатопотоці **156–200 Мбіт/с** із прискоренням тракту даних. Методика: [docs/TESTING.md](../TESTING.md).

## Підтримувані Wi-Fi карти

Використовується вбудована PCIe / CNVi Wi-Fi карта ноутбука або ПК — зовнішній USB-адаптер не потрібен. Карти поділено на п'ять рівнів за реальними тестами:

| Рівень | Критерії |
|---|---|
| <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> | Одночасний Wi-Fi + стабільний двосторонній AirDrop і **≥ 20 МБ/с в обидва боки** (із вимірами) |
| <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> | Одночасний Wi-Fi + стабільний двосторонній AirDrop і чисте повернення Wi-Fi системі Windows |
| <img src="../badges/tier-gold.png" alt="Gold" height="24"> | Стабільний двосторонній AirDrop у режимі «За запитом» і чисте повернення Wi-Fi системі Windows |
| <img src="../badges/tier-silver.png" alt="Silver" height="24"> | Двосторонній AirDrop перевірено на реальному залізі, але є суттєві обмеження або тест лише на одному ПК |
| <img src="../badges/tier-bronze.png" alt="Bronze" height="24"> | Драйвер збирається або перевірено запуск прошивки / DMA, але обмін із пристроями Apple ще не тестувався |
| <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> | Немає відкритої прошивки або відкритого шляху реалізації драйвера в user-mode |

| Виробник | Бекенд | Карти | Режими | Рівень |
|---|---|---|---|---|
| **Intel** | `iwxradio` | AX201 (звичайні Qu/QuZ CNVi, напр. `43F0`) · AX211 (звичайні) | Одночасний Wi-Fi / За запитом | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **Intel** | `iwxradio` | AX200 · AX210 · AX203 (Arrow Lake) · AX411 / Killer AX1690 · 9560 · 9462 | Одночасний Wi-Fi / За запитом | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **Intel** | `iwxradio` | Рідкісний варіант AX201 SoF/HR2 ([нотатки](../AX201-SOF.md), `7AF0` + `SUBSYS_00748086`) | Одночасний Wi-Fi / За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>На каналі 149 автоматично 20 МГц</sub> |
| **Intel** | `iwxradio` | AX211 (Meteor Lake CNVi, `8086:7E40`, Ma) | Одночасний Wi-Fi / За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Тест 1 карти, повільно поза ch 149</sub> |
| **Intel** | `iwxradio` | BE201 (Wi-Fi 7, CNVi, `8086:A840`) | Одночасний (експ.) / За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Зависання RX у concurrent, перезапуск FW</sub> |
| **Intel** | `iwxradio` | BE200 (Wi-Fi 7, MLD, `8086:272B`) | Одночасний (експериментально) / За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Одночасне приймання між каналами до 25,8 МБ/с без розриву Wi-Fi; надсилання ~2,5 МБ/с</sub> |
| **Intel** | `iwxradio` | AX211 / BE211 (Panther Lake, Sc CNVi, `8086:E440`, радіо GF) | Одночасний / За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Обидва напрямки на одній машині; замірів швидкості ще немає</sub> |
| **MediaTek / AMD** | `mtradio` | MT7925 / AMD RZ717 | 5 ГГц одночасний Wi-Fi / За запитом | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7902 | 5 ГГц одночасний Wi-Fi / За запитом | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7927 / AMD RZ738 (`14C3:7927` / `6639` / `0738`, Wi-Fi 7) | За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Експериментально, перевірено на одній карті</sub> |
| **MediaTek / AMD** | `mtkradio` | MT7922 / AMD RZ616 | 5 ГГц одночасний Wi-Fi / За запитом | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtkradio` | MT7921 / AMD RZ608 | За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Працює в обидва боки; надсилання ~0,5 МБ/с</sub> |
| **Realtek** | `devourer` | RTL8852CE | За запитом | <img src="../badges/tier-gold.png" alt="Gold" height="24"> |
| **Realtek** | `rtw89radio` | [RTL8922AE (`10EC:8922`, Wi-Fi 7)](../RTL8922AE.md) | Лише за запитом | <img src="../badges/tier-gold.png" alt="Gold" height="24"><br><sub>Виміряно 22–33 МБ/с</sub> |
| **Realtek** | `devourer` | RTL8852BE (`10EC:B852` / `B85B`) | За запитом | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Перевірено на одному ПК, 32–40 МБ/с в обидва боки</sub> |
| Інші | — | Qualcomm, Broadcom, Intel BE211 (радіо WH), старі Intel 9260 / 9560 (8–9 пок.), USB-адаптери | — | <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> |

> **Підвищення та пониження:** Карта підвищується у рівні (Bronze → Silver → Gold → Platinum → Diamond) після підтвердження діагностичним звітом та вимірами швидкості; у разі серйозних невиправлених регресій рівень може бути знижено.
> Невказані карти не підтримують AWDL. Повний список PCI ID, прошивок і посібник із портування: **[Сумісність карт](../COMPATIBILITY.md)** · **[Статус і портування](../CARDS.md)**.

## Адаптація вашої Wi-Fi карти

Якщо вашої карти немає в списку, скористайтеся вбудованим у репозиторій [**скілом `add-wifi-card`**](../../.agents/skills/add-wifi-card/SKILL.md) або відкритим [**агентом `wifi-card-adapter`**](../../.claude/agents/wifi-card-adapter.md).

- **Скіл** описує поетапну методику: визначити чип і ревізію, оцінити придатність бекенда, зібрати й перевірити двосторонній AirDrop та повернення Wi-Fi Windows (запуск → [прискорення Block Ack / A-MPDU](../../.agents/skills/add-wifi-card/references/throughput.md) → одночасний режим → стабільність сну/сканування/повернення, включно з [віддаленим тестуванням із власником карти](../../.agents/skills/add-wifi-card/references/field-testing.md)).
- **Агент** виконує скіл від початку до кінця: читає ID обладнання або issue, оцінює до редагування, запускає офлайн-перевірки й надає підсумок змін із планом тестування. Він ніколи не встановлює драйвери й не запускає радіо на вашому ПК без явного підтвердження.

1. Клонуйте репозиторій та відкрийте його корінь у вашому ШІ-асистенті (скіл уже всередині).

   ```powershell
   git clone https://github.com/zheznanohana/nekodrop.git
   cd nekodrop
   ```

2. Скопіюйте перший повний ІД обладнання у **Диспетчер пристроїв → Мережеві адаптери → Властивості → Відомості → ІД обладнання** та занотуйте версію Windows (або зберіть [звіт діагностики](../SUPPORT.md#reporting-a-problem-the-diagnostic-report)).
3. У Claude Code напишіть «use wifi-card-adapter to adapt my card» або викличте `/add-wifi-card`; у Codex викличте `$add-wifi-card`. Для інших асистентів вкажіть [`.agents/skills/add-wifi-card/SKILL.md`](../../.agents/skills/add-wifi-card/SKILL.md).
4. Не хочете робити самостійно? Створіть issue за шаблоном [**New Wi-Fi card**](../../../../issues/new?template=new_card.yml) із ІД обладнання та звітом діагностики.

> Use `add-wifi-card` to assess and adapt my Wi-Fi card. Its hardware ID is `<full hardware ID>` and my Windows version and build are `<version and build>`. First check whether an existing backend applies, with two-way AirDrop in On-Demand mode as the initial goal.

Фактична підтримка залежить від тестів на реальному Windows ПК. Якщо ви плануєте придбати карту для портування й тестування для спільноти, ознайомтеся з **[Програмою субсидування обладнання та відкритим звітом](../SPONSOR.md)**.

## Встановлення та відновлення

> [!WARNING]
> **Відмова від відповідальності:** Встановлення та використання nekodrop передбачає заміну або перехоплення драйвера Wi-Fi адаптера та системних мережевих компонентів, що несе ризик збоїв Wi-Fi, конфліктів драйверів або інших системних проблем. **Наполегливо рекомендується створити точку відновлення Windows перед встановленням або оновленням** (Пуск → «Створення точки відновлення» → увімкнути захист для системного диска → «Створити») та зробити резервну копію важливих даних. Програма надається «як є», без жодних гарантій; ви використовуєте її на власний ризик.

1. Вимоги: **Windows 10 2004+ / Windows 11 x64**, підтримувана Wi-Fi карта, увімкнений Bluetooth.
2. Завантажте `nekodrop-<version>-setup.exe` із **[Releases](../../../../releases/latest)** та запустіть. *(Інсталятор поки не має комерційного цифрового підпису; якщо з'явиться Windows SmartScreen, натисніть **Докладніше → Все одно виконати**. Докладніше в [політиці конфіденційності](../PRIVACY.md).)*
3. Натисніть на фіолетового котика в треї та увімкніть **Дозволити прийом**. На iPhone виберіть AirDrop **Для всіх на 10 хвилин** (або увійдіть в Apple ID для режиму **Лише контакти**).
4. Щоб увімкнути **Android Share (MTA)**, **Xiaomi Share**, **Quick Share**, **Huawei Share**, **LocalSend** або **Правила релею**, відкрийте **Налаштування → Обмін і релей**. (Починаючи з preview 2.7.4 чиста інсталяція включає лише AirDrop: спершу увімкніть потрібний модуль у **Налаштування → Плагіни**; при оновленні все зберігається.)

**Щось пішло не так?** Пуск → **nekodrop - restore Windows Wi-Fi** миттєво поверне Wi-Fi адаптер штатному драйверу Windows. Докладніше: [Вирішення проблем](../SUPPORT.md).

## Скриншоти

<table>
  <tr>
    <td align="center"><img src="../screenshots/main-radar.png" width="260" alt="Головне вікно: радар"><br><sub>Пристрої поруч на радарі</sub></td>
    <td align="center"><img src="../screenshots/send.png" width="230" alt="Вікно надсилання"><br><sub>ПКМ → Надіслати через nekodrop</sub></td>
    <td align="center"><img src="../screenshots/wifi.png" width="240" alt="Вікно Wi-Fi"><br><sub>Вбудований Wi-Fi nekodrop</sub></td>
  </tr>
</table>

Більше скриншотів і повний опис: [Посібник користувача](../USAGE.md).

## Документація

| Документ | Зміст |
|---|---|
| [Посібник користувача](../USAGE.md) | Усі функції, встановлення, режими, безпека Wi-Fi, Лише контакти, Android / LocalSend / Релей, оновлення та видалення |
| [Вирішення проблем](../SUPPORT.md) | Часті помилки, повернення в один клік, створення знеособленого звіту діагностики |
| [Сумісність карт](../COMPATIBILITY.md) · [Статус](../CARDS.md) | Повні PCI ID, прошивки, нотатки щодо карт і посібник із портування |
| [Підтримувані типи файлів](../FILE-TYPES.md) | Правила та обмеження надсилання файлів і папок |
| [Архітектура](../ARCHITECTURE.md) · [Як це працює](../HOW-IT-WORKS.md) | 4-рівнева схема, внутрішня будова, збірка з вихідного коду |
| [Подяки](../CREDITS.md) | Учасники, використаний відкритий код і ліцензії |
| [Програма субсидій на залізо та звіт](../SPONSOR.md) | Правила субсидування Wi-Fi карт, подання заявок і публічний облік надходжень/виплат |
| [Гайд із модулів](../MODULE-GUIDE.md) · [Специфікація модулів](../PLUGINS.md) | Створення модулів, дозволи й налаштування, публікація в магазині плагінів |
| [Конфіденційність](../PRIVACY.md) | Куди підключається nekodrop і які дані надсилає |
| [Історія змін](../../CHANGELOG.md) | Повна історія релізів Stable і Preview |

## Спільнота

Приєднуйтесь до групи користувачів nekodrop у QQ для спілкування та обміну логами тестів: **1137780084**

<p>
  <img src="../community/qq-group.jpg" width="240" alt="QR-код групи QQ nekodrop, номер 1137780084">
</p>

Посилання на спільноту: [LINUX DO](https://linux.do/).

## Учасники

[@ZyphrZero](https://github.com/ZyphrZero) протестував двосторонній AirDrop, ширину каналів і режими Wi-Fi на [варіанті AX201 SoF/HR2](../AX201-SOF.md).

Дякуємо [@BaiBaiAi](https://github.com/BaiBaiAi), [@XXD051030](https://github.com/XXD051030), [@GGBond-cer](https://github.com/GGBond-cer), [@DaiJiequn](https://github.com/DaiJiequn), [@sh17632](https://github.com/sh17632), [@YiHoooong](https://github.com/YiHoooong), [@Yanlyn](https://github.com/Yanlyn), [@lincoo2019](https://github.com/lincoo2019), [@CarzyBilly](https://github.com/CarzyBilly), [@Aobing-code](https://github.com/Aobing-code), [@Futaoj](https://github.com/Futaoj), [@Benson5650](https://github.com/Benson5650), [@FaithAluten](https://github.com/FaithAluten), [@CaoLiang114](https://github.com/CaoLiang114), [@LiGonghao3](https://github.com/LiGonghao3), [@Zhanyuanium](https://github.com/Zhanyuanium), [@fysdm](https://github.com/fysdm), [@xiaohei2333](https://github.com/xiaohei2333), [@dddd-zdf](https://github.com/dddd-zdf), [@xiaoyueRX](https://github.com/xiaoyueRX), [@GUOLTAI](https://github.com/GUOLTAI), [@leod86](https://github.com/leod86), [@jebhi](https://github.com/jebhi) та всім, хто надсилав логи й відгуки з реального заліза. Див. [Подяки](../CREDITS.md#contributors).

Переклади інтерфейсу (традиційна китайська, японська, корейська, французька, іспанська, російська, українська) ведуться на [Crowdin](https://crowdin.com/project/nekodrop). Нові рядки спершу заповнюються ШІ зі статусом «не підтверджено» — носії мови можуть вичитати та покращити їх прямо у браузері.

Повідомлення про помилки зі [звітом діагностики](../SUPPORT.md#reporting-a-problem-the-diagnostic-report) вітаються в [Issues](../../../../issues).

## Підтримати проєкт

Пожертви насамперед спрямовуються на субсидування купівлі Wi-Fi карт для контриб'юторів спільноти, які портують і тестують нові адаптери на реальному залізі. Правила та всі записи надходжень/виплат публікуються у **[Програмі субсидування обладнання та відкритому звіті](../SPONSOR.md)**.

<a href="https://buymeacoffee.com/nanohana"><img alt="Buy Me a Coffee" src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nanohana-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black"></a>
<a href="https://afdian.com/a/nanohana"><img alt="Afdian" src="https://img.shields.io/badge/Afdian-nanohana-946ce6?style=for-the-badge"></a>

## Ліцензія

**GPL-2.0** ([LICENSE](../../LICENSE)); вбудовані сторонні компоненти зберігають власні ліцензії ([докладніше](../CREDITS.md#license)).

### Відмова від відповідальності та торговельні марки

- **Незалежний проєкт і торговельні марки**: nekodrop — незалежний проєкт із відкритим вихідним кодом, не пов'язаний і не схвалений Apple, Microsoft, Google, Huawei, Xiaomi, OPPO, vivo, Honor, Intel, MediaTek, Realtek чи іншими виробниками. AirDrop, iPhone, iPad і Mac — торговельні марки Apple Inc.; Windows — торговельна марка Microsoft Corporation; Intel — торговельна марка Intel Corporation; Quick Share, Huawei Share, Xiaomi Share, LocalSend та інші назви належать їхнім правовласникам і згадуються лише для опису сумісності.
- **Сумісність і дотримання законів**: Проєкт створено виключно на основі публічних open-source драйверів, відкритих матеріалів і досліджень сумісності; він не містить конфіденційного коду чи документації під NDA. Користувач самостійно відповідає за дотримання місцевих правил використання радіочастот і законодавства.
- **Опціональні облікові записи, плагіни та джерела завантаження**: Опціональний вхід (наприклад, «Лише для контактів») вмикається добровільно й працює локально напряму з офіційними сервісами; проєкт не збирає, не зберігає й не ретранслює облікові дані чи файли. Сторонні плагіни, теми та будь-які збірки поза офіційними [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases) є виключною відповідальністю їхніх авторів і не пов'язані з цим проєктом.
- **Без гарантій**: Під час роботи nekodrop тимчасово перебирає керування Wi-Fi адаптером через user-mode проксі. Це експериментальне ПЗ, яке надається «як є» (AS IS) за ліцензією GPL-2.0 без жодних гарантій; усі ризики збоїв мережі, нестабільності системи чи втрати даних користувач бере на себе.

## Історія зірок

<a href="https://star-history.com/#zheznanohana/nekodrop&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
  </picture>
</a>
