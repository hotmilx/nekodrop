<p align="center">
  <img src="../../app/assets/nekodrop.png" width="128" alt="nekodrop">
</p>

<h1 align="center">nekodrop</h1>

<p align="center">
  <b>AirDrop natif sur Windows via la carte Wi-Fi intégrée de votre PC portable tout en restant connecté —<br>plus Android Mutual Transmission Alliance, Xiaomi Share, Google Quick Share, Huawei Share, LocalSend et relais inter-écosystèmes par règles.</b><br>
  Sans clé USB, sans désactiver Secure Boot, sans VM Linux et sans Mac.
</p>

<p align="center">
  <a href="../../README.md">简体中文</a> · <a href="README.zh-Hant.md">繁體中文</a> · <a href="README.en.md">English</a> · <a href="README.ja.md">日本語</a> · <a href="README.ko.md">한국어</a> · <b>Français</b> · <a href="README.es.md">Español</a> · <a href="README.ru.md">Русский</a> · <a href="README.uk.md">Українська</a>
</p>

<p align="center">
  <a href="../../../../releases/latest">Télécharger</a> · <a href="../ARCHITECTURE.md">Architecture</a> · <a href="../COMPATIBILITY.md">Compatibilité cartes</a> · <a href="#adapter-votre-carte-wi-fi">Adapter votre carte Wi-Fi</a> · <a href="../SPONSOR.md">Aide matérielle</a> · <a href="../../CHANGELOG.md">Journal des modifications</a>
</p>

<p align="center">
  <a href="#communauté"><img alt="QQ Group 1137780084" src="https://img.shields.io/badge/QQ%20Group-1137780084-12b7f5?logo=qq&logoColor=white"></a>
  <img alt="platform" src="https://img.shields.io/badge/platform-Windows%2010%20%7C%2011%20x64-0078d4">
  <img alt="speed" src="../badges/speed.svg">
  <img alt="protocols" src="../badges/protocols.svg">
  <img alt="card" src="../badges/card.svg">
  <img alt="license" src="https://img.shields.io/badge/license-GPL--2.0-blue">
  <a href="#soutenir"><img alt="Sponsor" src="https://img.shields.io/badge/Sponsor-Buy%20Me%20a%20Coffee%20%7C%20Afdian-946ce6"></a>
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
> **Alerte Virus / Malware** : La **SEULE** source officielle de téléchargement de NekoDrop est [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases) ; NekoDrop n'a **AUCUN site officiel indépendant**. **`neko-drop.com` est un faux site malveillant distribuant des virus/chevaux de Troie** (son fichier `NekoDrop.v0.1.1.zip` de 67 Mo incite à contourner SmartScreen et à accorder les droits administrateur) — **NE téléchargez et N'exécutez RIEN depuis ce site !**

<p align="center">
  <img src="../demo.gif" width="760" alt="Démo sur matériel réel : iPhone et Windows 11 échangeant via AirDrop natif avec un Intel AX201 intégré tout en gardant le Wi-Fi actif">
  <br>
  <sub>Matériel réel : iPhone d'origine (sans app) ↔ Windows 11 avec Intel AX201 intégré, Wi-Fi connecté en continu.</sub>
</p>

## Une application, six protocoles de partage

| Écosystème / Protocole | Appareils pairs | Sans app sur le pair ? | Notes |
|---|---|---|---|
| **Apple AirDrop** (AWDL natif) | iPhone · iPad · Mac | ✅ Natif | Apparaît directement dans la feuille AirDrop d'Apple ; jusqu'à **74,6 Mo/s** ; prend en charge **Contacts uniquement** (connexion Apple ID ou import de certificat Mac) et iOS / iPadOS 26.x |
| **Android Mutual Transmission Alliance** (MTA v2, expérimental) | Testé : OPPO · OnePlus · realme ; vivo · Honor non testés | ✅ Natif | Découverte radar BLE et transferts LAN rapides bidirectionnels sur le même Wi-Fi, plus scanner BLE de diagnostic anonymisé (opt-in) |
| **Xiaomi Share** (HyperOS / MIUI, expérimental) | Xiaomi, Redmi, HyperOS / MIUI | ✅ Intégré | Connectez-vous une seule fois par QR à un compte Xiaomi dans NekoDrop. Lyra / mDNS natif permet ensuite l’envoi et la réception entre PC et téléphone sur le même LAN, sans QR par transfert, ADB ni Xiaomi PC Manager. Testé sur matériel : PC → téléphone avec Xiaomi 12S Ultra et 17 Pro Max ; téléphone → PC avec Xiaomi 12S Ultra et 17 Pro Max. La réception par QR reste disponible pour les appareils anciens |
| **Google Quick Share** (expérimental) | Pixel · Samsung · autres Android avec Quick Share intégré | ✅ Natif | Bidirectionnel sur le même LAN ; vérifiez le code sur les deux appareils avant d'accepter. Réglez la visibilité sur Tout le monde ; pas de Wi-Fi Direct ni mode contacts pour l'instant (opt-in ; signalez votre modèle dans [#128](../../../../issues/128)) |
| **Huawei Share** (expérimental) | Téléphones et tablettes Huawei · HarmonyOS | ✅ Natif | Bidirectionnel sur le même LAN ; réglez le téléphone sur Tout le monde pour le premier transfert. Basé sur l'implémentation Huawei Share d'[anDrop](https://github.com/TakeruF/androp) (GPL-3.0) ; non encore testé sur Windows avec un appareil Huawei (opt-in) |
| **LocalSend** (v2, expérimental) | Android · iOS · macOS · Windows · Linux | App LocalSend requise | Solution de secours LAN universelle avec certificats TLS mutuels, partageant le même radar et la même interface qu'AirDrop (opt-in) |
| **Relais inter-écosystèmes par règles** (avec diagramme) | Toute paire AirDrop ⇄ Android MTA ⇄ LocalSend | — | Transforme votre PC Windows en passerelle locale sans configuration : règles unidirectionnelles ou bidirectionnelles par appareil ; seules les sources correspondantes sont acceptées et relayées automatiquement (Quick Share et Huawei Share pas encore inclus) |

## Points forts

- **Jusqu'à 74,6 Mo/s :** le moteur AirDrop natif en Rust de la v3 a transféré le même fichier de 846 Mo à 74,6 Mo/s, environ 30 % plus vite que l'ancien moteur ; sur Intel AX201, 53 Mo/s dans les deux sens et 846 Mo transférés en ~16 s sans aucune perte sur Intel AX201, envois enchaînés fiables et aucune interférence BLE coupant le Wi-Fi d'un iPhone déverrouillé ([mesures](#vitesse)).
- **Rester en ligne pendant AirDrop :** Intel et MediaTek (MT7902 / MT7925 / MT7922) prennent en charge le **mode simultané** (Wi-Fi + AirDrop sur une seule carte) ; conserve l'adresse MAC Windows d'origine par défaut (baux DHCP et filtres MAC préservés) et rend proprement la carte à Windows en cas de chiffrement routeur non pris en charge (ex. WPA/TKIP mixte).
- **100 % mode utilisateur, zéro pilote noyau :** Pilote proxy de registres UMDF et 5 backends radio en espace utilisateur (Intel / MediaTek / Realtek). **Pas de désactivation de Secure Boot ni de mode Signature de test Windows**, retour en un clic au Wi-Fi Windows d'origine.
- **Expérience Windows native :** Vue radar style AirDrop, clic droit premier niveau dans l'Explorateur Windows 11 (**Envoyer avec nekodrop**), fenêtre flottante en bord d'écran (fichiers, liens ou images web vers un ou plusieurs appareils), Ctrl+V pour coller fichiers / captures / texte, appareils par défaut, intégration au panneau Partager de Windows, aperçu dans les notifications avec copie en un clic, cartes d'avertissement claires ([types de fichiers pris en charge](../FILE-TYPES.md)) et vidage en un clic.
- **Options haut débit expérimentales (opt-in) :** Le mode simultané Intel propose le **Wi-Fi 6 (HE)** et l'**accélération du plan de données** (réordonnancement STA RX Block Ack 64 slots + double écriture TAP asynchrone, mesuré à 156–200 Mbit/s en multi-connexions).
- **Installer et oublier :** Installateur unique, mise à jour automatique intégrée (canaux Stable / Preview, miroirs GitHub optionnels et vérification SHA-256), récupération automatique du service et toutes les fonctions expérimentales désactivées par défaut.

> Consultez l'**[Architecture](../ARCHITECTURE.md)** et **[Comment ça marche](../HOW-IT-WORKS.md)** pour voir comment le client, les modules et la boutique de plugins, les six moteurs de protocoles, le relais par règles, les interfaces virtuelles et les cinq programmes radio en mode utilisateur fonctionnent ensemble.

## Vitesse

**Moteur AirDrop natif de la v3** (`v3.0.0+`) : le même fichier de 846 Mo vers le même iPhone passe de 57,3 Mo/s avec l'ancien moteur à **74,6 Mo/s**, environ 30 % plus vite (autre essai : 68,8 Mo/s).

Mesuré sur Intel AX201, Windows 11, `v2.2.9+` en mode haut débit (HE80 + MTU 1500) :

| Sens | Vitesse | Test |
|---|---|---|
| PC → iPhone | **53,00 Mo/s** (50,55 Mio/s) | 846 Mo en 15,97 s, 99,85 % Block Ack, 0 perte |
| iPhone → PC | **53,28 Mo/s** net (50,81 Mio/s) · 49,66 Mo/s bout en bout | 846 Mo en 15,84 s net / 17,00 s total, 0 perte |

Intel AX211 (`v2.4.1+`, après correction A-MPDU famille AX210) : PC → iPhone **environ 20–58 Mo/s** lors des tests communautaires (contre 0,3–4 Mo/s auparavant ; voir [#133](../../../../pull/133)).

Autres valeurs vérifiées : Realtek RTL8852CE ~**24,5 Mo/s** (à la demande) ; MediaTek MT7902 ~**15 Mo/s** en réception avec A-MPDU bidirectionnel ; Wi-Fi simultané Intel multi-connexions **156–200 Mbit/s** avec accélération activée. Méthodologie : [docs/TESTING.md](../TESTING.md).

## Cartes Wi-Fi prises en charge

Utilise la carte Wi-Fi PCIe / CNVi intégrée de votre PC portable ou fixe — aucun adaptateur USB requis. Les cartes sont classées en cinq niveaux selon les tests sur matériel réel :

| Niveau | Critères |
|---|---|
| <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> | Wi-Fi simultané + AirDrop bidirectionnel stable avec débit mesuré **≥ 20 Mo/s dans les deux sens** (avec mesures) |
| <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> | Wi-Fi simultané + AirDrop bidirectionnel stable et restitution propre du Wi-Fi à Windows |
| <img src="../badges/tier-gold.png" alt="Gold" height="24"> | AirDrop bidirectionnel stable en mode À la demande et restitution propre du Wi-Fi à Windows |
| <img src="../badges/tier-silver.png" alt="Silver" height="24"> | AirDrop bidirectionnel vérifié sur matériel réel, avec restrictions connues ou test initial sur une seule machine |
| <img src="../badges/tier-bronze.png" alt="Bronze" height="24"> | Pilote compilé ou firmware / DMA vérifié, mais AirDrop de bout en bout avec Apple pas encore testé |
| <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> | Aucun firmware amont ni voie ouverte en mode utilisateur |

| Fabricant | Backend | Cartes | Modes | Niveau |
|---|---|---|---|---|
| **Intel** | `iwxradio` | AX201 (Qu/QuZ CNVi standard, ex. `43F0`) · AX211 (standard) | Wi-Fi simultané / À la demande | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **Intel** | `iwxradio` | AX200 · AX210 · AX203 (Arrow Lake) · AX411 / Killer AX1690 · 9560 · 9462 | Wi-Fi simultané / À la demande | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **Intel** | `iwxradio` | Variante rare AX201 SoF/HR2 ([notes](../AX201-SOF.md), `7AF0` + `SUBSYS_00748086`) | Wi-Fi simultané / À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>20 MHz automatique sur le canal 149</sub> |
| **Intel** | `iwxradio` | AX211 (Meteor Lake CNVi, `8086:7E40`, Ma) | Wi-Fi simultané / À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Test mono-carte, lent hors ch 149</sub> |
| **Intel** | `iwxradio` | BE201 (Wi-Fi 7, CNVi, `8086:A840`) | Simultané (exp.) / À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Blocage RX simultané, redémarrage FW</sub> |
| **Intel** | `iwxradio` | BE200 (Wi-Fi 7, MLD, `8086:272B`) | Simultané (expérimental) / À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Réception simultanée inter-canaux jusqu'à 25,8 Mo/s sans couper le Wi-Fi ; envoi ~2,5 Mo/s</sub> |
| **Intel** | `iwxradio` | AX211 / BE211 (Panther Lake, Sc CNVi, `8086:E440`, radio GF) | Simultané / À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Dans les deux sens sur une machine ; pas encore de mesure de débit</sub> |
| **MediaTek / AMD** | `mtradio` | MT7925 / AMD RZ717 | Wi-Fi simultané 5 GHz / À la demande | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7902 | Wi-Fi simultané 5 GHz / À la demande | <img src="../badges/tier-platinum.png" alt="Platinum" height="24"> |
| **MediaTek / AMD** | `mtradio` | MT7927 / AMD RZ738 (`14C3:7927` / `6639` / `0738`, Wi-Fi 7) | À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Expérimental, testé sur une carte</sub> |
| **MediaTek / AMD** | `mtkradio` | MT7922 / AMD RZ616 | Wi-Fi simultané 5 GHz / À la demande | <img src="../badges/tier-diamond.png" alt="Diamond" height="24"> |
| **MediaTek / AMD** | `mtkradio` | MT7921 / AMD RZ608 | À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Bidirectionnel ; envoi à ~0,5 Mo/s</sub> |
| **Realtek** | `devourer` | RTL8852CE | À la demande | <img src="../badges/tier-gold.png" alt="Gold" height="24"> |
| **Realtek** | `rtw89radio` | [RTL8922AE (`10EC:8922`, Wi-Fi 7)](../RTL8922AE.md) | À la demande uniquement | <img src="../badges/tier-gold.png" alt="Gold" height="24"><br><sub>Mesuré 22–33 Mo/s</sub> |
| **Realtek** | `devourer` | RTL8852BE (`10EC:B852` / `B85B`) | À la demande | <img src="../badges/tier-silver.png" alt="Silver" height="24"><br><sub>Testé sur un PC, 32–40 Mo/s dans les deux sens</sub> |
| Autres | — | Qualcomm, Broadcom, Intel BE211 (radio WH), anciens Intel 9260 / 9560 (8e–9e gén.), adaptateurs USB | — | <img src="../badges/tier-unsupported.png" alt="Unsupported" height="24"> |

> **Promotion et rétrogradation :** Toute carte progresse (Bronze → Silver → Gold → Platinum → Diamond) dès que des rapports de diagnostic et mesures réelles répondent aux critères ; les cartes présentant des régressions graves non maintenues peuvent être rétrogradées.
> Les cartes non listées ne sont pas prises en charge pour AWDL. Liste complète des PCI ID et guide de portage : **[Compatibilité cartes](../COMPATIBILITY.md)** · **[Statut et portage](../CARDS.md)**.

## Adapter votre carte Wi-Fi

Si votre carte ne figure pas dans la liste, utilisez le [**skill `add-wifi-card`**](../../.agents/skills/add-wifi-card/SKILL.md) inclus dans le dépôt ou confiez la tâche à l'[**agent open-source `wifi-card-adapter`**](../../.claude/agents/wifi-card-adapter.md).

- Le **skill** fournit la méthode étape par étape : identifier la puce, vérifier si un backend existant convient, compiler puis tester AirDrop bidirectionnel et la restitution Wi-Fi (démarrage → [débit Block Ack / A-MPDU](../../.agents/skills/add-wifi-card/references/throughput.md) → mode simultané → fiabilité veille/scan/restitution, avec [flux de test à distance](../../.agents/skills/add-wifi-card/references/field-testing.md)).
- L'**agent** exécute ce skill de bout en bout : lit l'ID matériel ou l'issue, évalue avant de modifier, lance les vérifications hors ligne et résume les changements avec un plan de test. Il n'installe jamais de pilote ni ne démarre la radio sans votre confirmation explicite.

1. Clonez le dépôt et ouvrez sa racine dans votre assistant de code (le skill est déjà inclus).

   ```powershell
   git clone https://github.com/zheznanohana/nekodrop.git
   cd nekodrop
   ```

2. Copiez le premier ID matériel complet dans **Gestionnaire de périphériques → Cartes réseau → Propriétés → Détails → Numéros d'identification du matériel** et notez votre version Windows (ou générez un [rapport de diagnostic](../SUPPORT.md#reporting-a-problem-the-diagnostic-report)).
3. Dans Claude Code, demandez « use wifi-card-adapter to adapt my card » ou lancez `/add-wifi-card` ; dans Codex, lancez `$add-wifi-card`. Pour d'autres assistants, pointez vers [`.agents/skills/add-wifi-card/SKILL.md`](../../.agents/skills/add-wifi-card/SKILL.md).
4. Vous préférez ne pas le faire vous-même ? Ouvrez une issue [**New Wi-Fi card**](../../../../issues/new?template=new_card.yml) avec l'ID matériel et un rapport de diagnostic.

> Use `add-wifi-card` to assess and adapt my Wi-Fi card. Its hardware ID is `<full hardware ID>` and my Windows version and build are `<version and build>`. First check whether an existing backend applies, with two-way AirDrop in On-Demand mode as the initial goal.

La prise en charge dépend des tests réels sur Windows. Si vous envisagez d'acheter une carte pour l'adapter pour la communauté, consultez le **[Programme d'aide matérielle et registre transparent](../SPONSOR.md)**.

## Installation et restauration

> [!WARNING]
> **Avertissement :** L'installation et l'utilisation de nekodrop remplacent ou prennent le contrôle du pilote de votre carte Wi-Fi et de composants réseau du système, ce qui comporte un risque de dysfonctionnement Wi-Fi, de conflit de pilotes ou d'autres problèmes système. **Il est vivement recommandé de créer un point de restauration Windows avant d'installer ou de mettre à jour** (menu Démarrer → « Créer un point de restauration » → activer la protection sur le lecteur système → « Créer ») et de sauvegarder vos données importantes. Ce logiciel est fourni « tel quel », sans garantie d'aucune sorte ; vous l'utilisez à vos propres risques.

1. Prérequis : **Windows 10 2004+ / Windows 11 x64**, une carte Wi-Fi prise en charge, Bluetooth activé.
2. Téléchargez `nekodrop-<version>-setup.exe` depuis **[Releases](../../../../releases/latest)** et lancez-le. *(Les installateurs ne sont pas encore signés numériquement ; si Windows SmartScreen s'affiche, cliquez sur **Informations complémentaires → Exécuter quand même**. Voir la [politique de confidentialité](../PRIVACY.md).)*
3. Cliquez sur le chat violet dans la zone de notification et activez **Autoriser la réception**. Sur votre iPhone, réglez AirDrop sur **Tout le monde pendant 10 minutes** (ou connectez votre Apple ID pour **Contacts uniquement**).
4. Pour activer **Android Share (MTA)**, **Xiaomi Share**, **Quick Share**, **Huawei Share**, **LocalSend** ou les **règles de relais**, ouvrez **Paramètres → Partage et relais**. (À partir de la preview 2.7.4, une nouvelle installation n'inclut qu'AirDrop : activez d'abord le module dans **Paramètres → Plugins** ; les mises à jour conservent vos modules.)

**Un problème ?** Menu Démarrer → **nekodrop - restore Windows Wi-Fi** rend immédiatement votre carte Wi-Fi à Windows. Plus d'infos : [Dépannage](../SUPPORT.md).

## Captures d'écran

<table>
  <tr>
    <td align="center"><img src="../screenshots/main-radar.png" width="260" alt="Fenêtre principale : radar"><br><sub>Appareils à proximité sur le radar</sub></td>
    <td align="center"><img src="../screenshots/send.png" width="230" alt="Fenêtre d'envoi"><br><sub>Clic droit → Envoyer avec nekodrop</sub></td>
    <td align="center"><img src="../screenshots/wifi.png" width="240" alt="Fenêtre Wi-Fi"><br><sub>Wi-Fi intégré de nekodrop</sub></td>
  </tr>
</table>

Plus de captures et toutes les fonctionnalités : [Guide d'utilisation](../USAGE.md).

## Documentation

| Document | Contenu |
|---|---|
| [Guide d'utilisation](../USAGE.md) | Fonctionnalités, installation, modes, sécurité Wi-Fi, Contacts uniquement, Android / LocalSend / Relais, mises à jour, désinstallation |
| [Dépannage](../SUPPORT.md) | Problèmes courants, restauration en un clic, génération d'un rapport de diagnostic anonymisé |
| [Compatibilité cartes](../COMPATIBILITY.md) · [Statut](../CARDS.md) | PCI IDs complets, firmwares, notes par carte et guide de portage |
| [Types de fichiers pris en charge](../FILE-TYPES.md) | Règles et limites d'envoi de fichiers/dossiers |
| [Architecture](../ARCHITECTURE.md) · [Comment ça marche](../HOW-IT-WORKS.md) | Schéma d'architecture en 4 couches, fonctionnement interne, compilation depuis les sources |
| [Crédits](../CREDITS.md) | Contributeurs, sources open-source amont, licences |
| [Programme d'aide matérielle et registre](../SPONSOR.md) | Règles de subvention Wi-Fi, procédure de demande et registre public des recettes/dépenses |
| [Guide de création de modules](../MODULE-GUIDE.md) · [Référence modules](../PLUGINS.md) | Créer un module, permissions et paramètres, publier dans la boutique |
| [Confidentialité](../PRIVACY.md) | Adresses contactées et données envoyées par nekodrop |
| [Journal des modifications](../../CHANGELOG.md) | Historique complet des versions Stable et Preview |

## Communauté

Rejoignez le groupe QQ des utilisateurs nekodrop pour échanger et partager vos journaux matériels : **1137780084**

<p>
  <img src="../community/qq-group.jpg" width="240" alt="QR code du groupe QQ nekodrop, numéro 1137780084">
</p>

Lien communautaire : [LINUX DO](https://linux.do/).

## Contributeurs

[@ZyphrZero](https://github.com/ZyphrZero) a testé AirDrop bidirectionnel, les largeurs de canal et les modes Wi-Fi sur la [variante AX201 SoF/HR2](../AX201-SOF.md).

Merci à [@BaiBaiAi](https://github.com/BaiBaiAi), [@XXD051030](https://github.com/XXD051030), [@GGBond-cer](https://github.com/GGBond-cer), [@DaiJiequn](https://github.com/DaiJiequn), [@sh17632](https://github.com/sh17632), [@YiHoooong](https://github.com/YiHoooong), [@Yanlyn](https://github.com/Yanlyn), [@lincoo2019](https://github.com/lincoo2019), [@CarzyBilly](https://github.com/CarzyBilly), [@Aobing-code](https://github.com/Aobing-code), [@Futaoj](https://github.com/Futaoj), [@Benson5650](https://github.com/Benson5650), [@FaithAluten](https://github.com/FaithAluten), [@CaoLiang114](https://github.com/CaoLiang114), [@LiGonghao3](https://github.com/LiGonghao3), [@Zhanyuanium](https://github.com/Zhanyuanium), [@fysdm](https://github.com/fysdm), [@xiaohei2333](https://github.com/xiaohei2333), [@dddd-zdf](https://github.com/dddd-zdf), [@xiaoyueRX](https://github.com/xiaoyueRX), [@GUOLTAI](https://github.com/GUOLTAI), [@leod86](https://github.com/leod86), [@jebhi](https://github.com/jebhi), ainsi qu'à tous ceux qui ont envoyé des logs et retours matériels. Voir [Crédits](../CREDITS.md#contributors).

Les traductions de l'interface (chinois traditionnel, japonais, coréen, français, espagnol, russe, ukrainien) sont gérées sur [Crowdin](https://crowdin.com/project/nekodrop). Les nouvelles chaînes sont d'abord pré-remplies par IA et marquées non approuvées ; les locuteurs natifs sont invités à les relire directement dans le navigateur.

Les rapports de bugs avec un [rapport de diagnostic](../SUPPORT.md#reporting-a-problem-the-diagnostic-report) sont les bienvenus dans [Issues](../../../../issues).

## Soutenir

Les dons servent en priorité à subventionner l'achat de cartes Wi-Fi pour les contributeurs communautaires qui adaptent et testent de nouveaux contrôleurs sur matériel réel. Règles et registre public disponibles dans le **[Programme d'aide matérielle et registre transparent](../SPONSOR.md)**.

<a href="https://buymeacoffee.com/nanohana"><img alt="Buy Me a Coffee" src="https://img.shields.io/badge/Buy%20Me%20a%20Coffee-nanohana-FFDD00?style=for-the-badge&logo=buymeacoffee&logoColor=black"></a>
<a href="https://afdian.com/a/nanohana"><img alt="Afdian" src="https://img.shields.io/badge/Afdian-nanohana-946ce6?style=for-the-badge"></a>

## Licence

**GPL-2.0** ([LICENSE](../../LICENSE)) ; les composants tiers intégrés conservent leurs propres licences ([détails](../CREDITS.md#license)).

### Avertissement et clause de non-responsabilité

- **Projet indépendant et marques déposées** : nekodrop est un projet open-source indépendant, sans affiliation ni approbation d'Apple, Microsoft, Google, Huawei, Xiaomi, OPPO, vivo, Honor, Intel, MediaTek, Realtek ou de tout autre fabricant. AirDrop, iPhone, iPad et Mac sont des marques d'Apple Inc. ; Windows est une marque de Microsoft Corporation ; Intel est une marque d'Intel Corporation ; Quick Share, Huawei Share, Xiaomi Share, LocalSend et autres noms appartiennent à leurs propriétaires respectifs et ne sont mentionnés qu'à titre descriptif de compatibilité.
- **Interopérabilité et conformité** : Ce projet repose exclusivement sur des pilotes open-source publics, des spécifications publiques et des recherches d'interopérabilité ; il ne contient aucun code ni document interne soumis à un accord de confidentialité (NDA). Les utilisateurs doivent respecter les réglementations locales en matière de radiofréquences et de cybersécurité.
- **Comptes optionnels, plugins et distribution** : Les fonctionnalités de connexion optionnelles (comme « Contacts uniquement ») sont activées volontairement par l'utilisateur en connexion locale directe ; ce projet ne collecte, ne stocke ni ne relaie aucun identifiant ou fichier. Les plugins tiers, thèmes et tout binaire distribué hors des [GitHub Releases](https://github.com/zheznanohana/nekodrop/releases) officielles relèvent exclusivement de leurs éditeurs respectifs et sont sans lien avec ce projet.
- **Absence de garantie** : nekodrop prend temporairement le contrôle de votre carte Wi-Fi via un proxy en mode utilisateur. Logiciel expérimental fourni « tel quel » (AS IS) sous GPL-2.0, sans aucune garantie ; tout risque de coupure réseau, d'instabilité système ou de perte de données incombe à l'utilisateur.

## Historique des étoiles

<a href="https://star-history.com/#zheznanohana/nekodrop&Date">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date&theme=dark" />
    <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
    <img alt="Star History Chart" src="https://api.star-history.com/svg?repos=zheznanohana/nekodrop&type=Date" />
  </picture>
</a>
