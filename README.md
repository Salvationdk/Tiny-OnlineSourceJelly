# Tiny-OnlineSourceJelly

Native Jellyfin-plugin (12.4.0) til at synkronisere lovlige videokilder (f.eks. DR TV) til standard `.strm`, `.nfo`, cover (`poster.jpg`) og undertekster (`.vtt`) direkte i et Jellyfin-bibliotek.

## Funktioner
- Kontrolpanel direkte i Jellyfin Dashboard (`Dashboard -> Plugins -> TinyOnlineSourceJelly`)
- Tilføj kilder med navn, link, maks. antal elementer og aktiver/deaktiver/slet
- Automatisk oprydning af ugyldige/fjernede titler (kun mapper oprettet af plugin'et røres)
- Direkte streaming fra originalkilden via HTTP 302-redirect (`/TinyOnlineSource/Play/{provider}/{id}`)
- Automatisk opdatering via Jellyfin Scheduled Tasks

## Installation via Jellyfin Plugin Repository
1. Gå til **Dashboard -> Plugins -> Repositories -> +**
2. Navn: `Tiny-OnlineSourceJelly`
3. URL: `https://raw.githubusercontent.com/Salvationdk/Tiny-OnlineSourceJelly/main/manifest.json`
4. Installer **TinyOnlineSourceJelly** fra **Catalog** og genstart Jellyfin.

## Udvikling og overdragelse
Læs [WORK.md](WORK.md), [PLAN.md](PLAN.md) og [DECISIONS.md](DECISIONS.md). Kun DR TV er understøttet i den nye kode.
