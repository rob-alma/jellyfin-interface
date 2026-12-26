# Streamline op de tv (Samsung + Hisense) — plan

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
1 (testen tv-stand) → 2 → 3 (release, Rob werkt Streamline bij) → 4 Samsung-schil → 5 Hisense.
