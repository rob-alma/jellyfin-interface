# Streamline op de tv (Samsung + Hisense) — plan

> **Begin elke sessie met Machteld te vragen:** Hisense-model + VIDAA-versie; staan de tv's in hetzelfde netwerk als de servers;
> bij installeren: zij zet ontwikkelaarsmodus aan op de Samsung + eenmalig inloggen met Samsung-account (certificaat); Rob werkt Streamline bij bij release.

Branch `tv-mode` (2026-12-26). Nog NIET getest, nog niet released.

## Gedaan (eerste opzet, home.js `initTv` + einde home.css)
- Tv herkennen: user-agent (Tizen, webOS, VIDAA/Hisense, Android TV, ...) of Jellyfin's `layout-tv`;
  handmatig `?sltv=1` / `?sltv=0` (onthouden in localStorage `streamline-tv`).
- Op een tv: Jellyfin's eigen TV-layout aanzetten (`localStorage.layout = "tv"`, eenmalig herladen) zodat
  detailpagina's en speler ook met pijltjes gaan.
- Eigen ruimtelijke navigatie met de pijltjes over Streamline-kaarten, knoppen, nav en dialogen;
  rij scrolt mee, pagina scrolt de rij in beeld, banner pauzeert bij focus. OK = klikken. Terug sluit dialoog.
- Witte focusrand, kaart vergroot bij focus, scrollpijlen verborgen.

## Nog te doen
1. Testen: test-Jellyfin (.devdb/jellyfin, poort 8097) + Playwright op .14 met Tizen- en VIDAA-user-agent,
   alleen pijltjes/Enter/Backspace. Let op: botsing met Jellyfin's eigen keyboardnavigation, header in TV-layout,
   zoekpagina (typen), genre-/collectie-dialogen, banner (links/rechts = andere slide?).
2. Hover-preview vervangen door iets voor tv (info bij focus, of preview na even stilstaan).
3. Release + Rob laten bijwerken.
4. Samsung-app als DUNNE SCHIL (eis Machteld: de app moet vanzelf meegaan met onze wijzigingen):
   - Tizen-webapp waarvan config.xml direct `https://jellyfin.djgd.nl/web/?sltv=1` opent
     (`<content src>` + `<access origin>` / `tizen:allow-navigation`), zoals de webOS-app doet.
     Dan komt alles (Jellyfin-web, Streamline, onze CSS) live van de server: elke Streamline-release en
     elke Jellyfin-update staat meteen op de tv, zonder herinstallatie.
   - NIET de standaard jellyfin-tizen-build nemen: die heeft een eigen kopie van jellyfin-web in de app en loopt dus achter.
   - Tizen-specifiek (afstandsbedieningsknoppen registreren via `tizen.tvinputdevice.registerKey`
     voor play/pauze/terug, app sluiten met `tizen.application.getCurrentApplication().exit()`) in
     Streamline-JS zetten, achter `if (window.tizen)`; dan updatet ook dat mee. Te controleren of
     tizen-API's op een remote startpagina beschikbaar zijn; zo niet: lokale index.html die de remote pagina laadt
     en de keys registreert.
   - Herinstallatie alleen nodig als de schil zelf verandert (icoon, naam). Controleren hoe lang het
     ontwikkelaarscertificaat geldig is (Samsung-certificaat via gratis Samsung-account; verloopt mogelijk).
   - Installeren: ontwikkelaarsmodus (Apps → 1-2-3-4-5, IP van de pc), dan `sdb connect` + `tizen install`
     vanaf een pc in hetzelfde netwerk als de tv. Docker-image als basis: Georift/install-jellyfin-tizen.
   - Nog vragen aan Machteld: modeljaar tv, staat hij in hetzelfde thuisnetwerk als de servers
     (dan kan het vanaf de mini-pc)?
5. Hisense VIDAA: in de tv-browser `hisense://debug` → eigen app met URL
   `https://jellyfin.djgd.nl/web/?sltv=1#/home`. Werkt niet op elke firmware. Ook dit is een
   snelkoppeling naar de server, dus updatet vanzelf mee. Vragen: model/VIDAA-versie.

## Volgorde volgende sessie
1 (testen tv-stand) → afspelen (AV1 uit op tv) → 2 → 3 (release, Rob werkt Streamline bij) → 4 Samsung-schil → 5 Hisense.

## Afspelen soepel maken (eis Machteld: in de Hisense-browser nu lang laden en soms haperen)
Eerste blik in de serverlogs (.14, 2026-12-26):
- De server is niet de rem: hij zet om met de Intel Arc A310 (QSV) op 10–35x realtime.
- Wel opvallend: sommige web-sessies krijgen een omzetting naar **AV1** (av1_qsv), bijvoorbeeld Harry Potter op 26-12 rond 17:40.
  Tv-browsers melden soms dat ze AV1 kunnen, maar decoderen dat dan in software → haperen. Verdachte nr. 1 voor de Hisense.
  Nog niet bewezen dat dat de Hisense was: bij de volgende test kijken naar Dashboard → Activiteit / sessie-info (client, codec, reden omzetten).
- Lang laden: mkv met omzetting (HLS) start trager dan direct afspelen.
Aanpak:
1. Op de tv (Streamline-JS bij `sl-tv`) de afspeelmogelijkheden vastzetten: H.264/HEVC, geen AV1, bitrate-limiet voor
   tv (Jellyfin's "maximale streamingkwaliteit" per apparaat) → de server kiest iets wat de tv in hardware afspeelt.
2. Meten: speltijd tot eerste beeld en haperingen loggen (Playwright met Tizen/VIDAA-user-agent + sessie-info van de server).
3. Server: transcode-segmentlengte/throttling bekijken; Jellyfin-instelling "AV1-codering toestaan" uit als (1) niet genoeg is.
4. Samsung-schil: de Tizen-app kan HEVC/HDR direct afspelen (AVPlay); controleren dat Jellyfin dat herkent.

## Stand 2026-12-26 (tweede sessie)
- Samsung = **OLED 55S85D (2024, Tizen 8)** → installeren met Samsung-certificaat (gratis account, DUID). Hisense-model volgt.
- Gedaan: AV1 verbergen op tv's in `early.js` (vóór Jellyfin zijn afspeelprofiel maakt); Tizen-mediatoetsen in `initTv`;
  Samsung-schil in `tv-apps/samsung/` (config.xml, index.html met "server niet bereikbaar"-scherm, icoon, README met installatiestappen).
- Alles nog ongetest; volgende stap blijft: tv-stand testen met Playwright (Tizen/VIDAA-UA), dan release, dan installeren op de S85D
  (Machteld moet dan ontwikkelaarsmodus aanzetten en iemand moet inloggen voor het Samsung-certificaat).
