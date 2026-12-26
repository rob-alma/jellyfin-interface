# Samsung-app (Tizen) — dunne schil om jellyfin.djgd.nl

Opent `https://jellyfin.djgd.nl/web/?sltv=1` (Streamline in tv-stand). Alles komt live van de server, dus
de app gaat vanzelf mee met elke Streamline- of Jellyfin-update. Opnieuw installeren alleen als deze map verandert.

Doel-tv: Samsung OLED 55S85D (2024, Tizen 8) van Machteld. Nog NIET op de tv getest.

## Installeren (Tizen 7+ vraagt een Samsung-certificaat)
1. Tv: Apps openen → op de afstandsbediening 1-2-3-4-5 → Developer mode **On**, Host PC IP = IP van de pc
   die installeert (mini-pc 192.168.178.70 als de tv in hetzelfde netwerk zit) → tv uit/aan.
2. Pc: Tizen CLI (of docker-image Georift/install-jellyfin-tizen als basis), `sdb connect <tv-ip>`,
   DUID van de tv ophalen (`sdb shell 0 getduid` of uit Device Manager).
3. Samsung-certificaat maken met de Samsung Certificate Extension (inloggen met een gratis Samsung-account,
   DUID invullen). Dit inloggen moet een mens in de browser doen.
4. `tizen package -t wgt -s <profiel> -- .` en `tizen install -n DjgdJlfn01.Jellyfin.wgt -t <tv>`.
5. Developer mode mag daarna weer uit; de app blijft staan (weg na fabrieksreset).

## Te controleren op de tv
- Laadt de server-pagina binnen de app (allow-navigation), werken pijltjes/OK/terug?
- Is `window.tizen` op de server-pagina beschikbaar (mediatoetsen registreren, zie initTv in home.js)?
  Zo niet: server in een iframe binnen index.html laden en toetsen hier registreren.
- Afspelen: direct play van mkv/HEVC/4K-HDR, geen AV1 (early.js), tijd tot eerste beeld.
- Hoe lang is het Samsung-certificaat geldig?
