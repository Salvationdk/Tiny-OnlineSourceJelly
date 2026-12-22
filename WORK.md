# WORK.md – fælles overdragelse

Opdateret 2026-12-22 af A.I.O. Arbejdsgrundlag: `main`, sidste tidligere udgivelse `v1.0.0.34` (manifestcommit 61b6d07). Nyeste verificerede udgivelse: v1.0.0.38. Nyeste version læses altid fra manifestet og verificeres mod release-aktivet.

## Regler for samarbejde
- Start med at hente seneste main og læse WORK.md, PLAN.md og DECISIONS.md. Genlæs før ændringer og før push.
- Registrér navn, konkrete filer/pakke, starttid og status her før en ny pakke. Skriv spørgsmål og svar her; undgå parallel redigering af samme filer. Undgå at genbruge en andens reservation uden en udtrykkelig overdragelse.
- Foretag en afgrænset ændring ad gangen, dokumentér testbevis og resterende usikkerheder. Ingen force-push. Ingen nye kilder uden ejerens godkendelse og afklaret ret til brug.
- Versionsnummeret styres af eksisterende releaseworkflow. Ingen manuel påstand om en ny udgivelse, før release, ZIP og manifest er verificeret. Foretræk lokale tests og én samlet release frem for mange små builds.
- Arbejd aldrig på at omgå DRM, geografiske begrænsninger, login eller adgangskontroller. Ingen brug af private tokens eller HAR-filer i repoet/logs. Brug kun syntetiske fixtures til test. Ingen automatisk ændring af brugerens NAS.

## Arbejdspakker
| ID | Ansvar | Status | Område |
|---|---|---|---|
| DR-01 | A.I.O. | Implementeret | Isolér forældede kataloglister, fortsæt andre lister, behold advarsel |
| DR-02 | A.I.O. | Implementeret | Per-titel klassifikation, komplet fejllog, sikre checkpointregler |
| SRC-01 | A.I.O. | Implementeret | DR TV som eneste aktiv kilde; fjern øvrige adaptere/endpoints/UI |
| QA-01 | A.I.O. | Bestået lokalt | Regressioner, produktionens build, frontend-syntaks |
| REL-01 | A.I.O. | Udgivet og verificeret | v1.0.0.35, build 35, ZIP + manifest |
| QA-02 | Ejer + næste worker | Afventer | Opdatering, reel DR-konto, normal afspilning, genkontrol af katalog og log |

Ingen reservation til andre aktive workers ved denne overdragelse. Frigiv selv en pakke, når den er afleveret. Nye workers skal kontrollere main og skrive deres reservation her.

### Testbevis 22. december 2026
.NET SDK 10.0.405: konsolregressioner bestod, produktionsbuild lykkedes (0 fejl; én eksisterende advarsel om ubrugt felt LastLogger). Testene omfatter bl.a. forældet liste, senere 500, repareret katalog, DRM-only/mix, metadata-404, timeout, 1.201 fejllogposter, kilde-allowlist, og selektiv oprydning. JavaScript-syntaks kontrolleret. Ingen fysisk DR-afspilning verificeret.

### Udgivet v1.0.0.35
[GitHub-release](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/releases/tag/v1.0.0.35), tag commit 6be17be0e7043bf6be05c1559d1ab2a07e1c06e6. [Build 35](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/actions/runs/51065480274) bestod; manifestets MD5 bac968fa7adad38d5ac642aa9620a87b matcher downloadet ZIP; ZIP-integritet og meta.json version/ABI verificeret. Ingen fysisk Jellyfin-test. Næste pakke QA-02: ejeren opdaterer pluginet og afleverer den nye DR-fejllog. Ingen aktiv reservation.

## 22. december kl. 14.35 – fysisk feedback og ny arbejdspakke
Ejerens v1.0.0.35-log bekræfter en fuld titelkontrol på 5.928: 4.791 godkendte HLS-kandidater, 1.137 utilgængelige (100 % med præcis samme DRM/404/410-kombination), ingen øvrige titelfejl i loggen. Én katalogadvarsel om en ukendt DR-liste (HTTP 404). Det er ikke bevis for afspilning af alle 4.791 titler.

| ID | Ansvar | Status | Område |
|---|---|---|---|
| DR-03 | A.I.O. | Implementeret | Klassificér DRM og manglende link separat fra tekniske fejl; bevar komplette logs |
| DR-04 | A.I.O. | Implementeret lokalt | Undgå redundante opslag af allerede indlæst listeside; diagnosticér ægte udløbet liste med ID; sikker oprydning |
| UI-01 | A.I.O. | Implementeret | Animation ved faktisk aktivitet, resultatfordeling, målt titeltempo, systeminformation |
| UI-02 | A.I.O. | Implementeret | Titelworkers og separat serverbaseret eksportworker med aktuelle operationer/historik |
| PERF-01 | A.I.O. | Implementeret | Manuel 1–8 / Auto (1–4 baseret på serverens tildelte processorer); respekter DR-begrænsninger |
| REL-02 | A.I.O. | Udgivet og verificeret | v1.0.0.36, build 36, ZIP + manifest |
| QA-03 | Ejer | Afventer | Opdater, kør ny DRTV-sync, vurder log, check animation og manuel/auto |

Teknisk: .NET-regressioner og produktionsbuild er gennemført lokalt. Fixturetest Chromium 138 ved 1280×920, 390×844 og 1024×768 med reduceret bevægelse. Tests dækker 1.137 DRM-resultater separat, overgang af gamle komplette rapporter, korrekt tælling/checkpoint, forældet listeside og allerede prefetch'et liste, 500 og ratebegrænsning, selektiv oprydning, faktisk eksportfase og annullering, autentiske måledata og responsiv UI. Anonymt offentligt DR-katalogopslag fra cloud gav HTTP 403, så den konkrete liste fra brugerens kørsel kan endnu ikke identificeres live. Ved en virkelig ukendt liste er advarsel korrekt og ukendte eksisterende medier bevares. Ingen live NAS-installation eller DRM-omgåelse. Ny full scan vil diagnosticere liste-ID, hvis den fortsat forekommer.

Validering af dashboard kan gentages lokalt: `python3 tests/dashboard_fixture.py /tmp/tlj-fixture.html` og `node tests/dashboard_browser.cjs /tmp/tlj-fixture.html` med Playwright Core og Chromium tilgængelig. Angiv eventuelt miljøvariablerne TLJ_PLAYWRIGHT (modulsti), TLJ_CHROMIUM (browsersti) og TLJ_CHROMIUM_ARGS (JSON-array). Ingen ekstern trafik; alle data er syntetiske. Endelig integreret produktionsbuild: 0 fejl, 0 advarsler; .NET-konsoltests og alle tre browserformater bestod.

### Udgivet v1.0.0.36
[GitHub-release](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/releases/tag/v1.0.0.36), tag commit 7d66cdc62ef9e133f8b2ee288ba71c75c47f0320. [Build 36](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/actions/runs/51072478940) bestod; manifestets MD5 df0890b30c5c090f006ed5c63d735c2d matcher downloadet ZIP; ZIP-integritet og meta.json version/ABI verificeret. Ingen fysisk v36-test. Næste pakke QA-03 afventer ejerens nye fulde DRTV-log og test af arbejdsoverblik. Ingen aktiv reservation.

## 22. december kl. 14.52 – anden fysiske feedback
Ejer: workerens konkrete handling skal stå i hvert workerfelt; pause og stop mangler; bølgen bevæger sig ikke i den observerede arbejdsrytme. Ejer måler cirka 10 % CPU ved otte workers (observation, ikke en benchmark).

| ID | Ansvar | Status | Område |
|---|---|---|---|
| CTRL-01 | A.I.O. | Implementeret | Admin pause, fortsæt og stop af kørsel; også ventende automatisk retry |
| CTRL-02 | A.I.O. | Implementeret | Dræn aktive enheder før pause; afbryd med cancellation; bevar komplette eksportregistreringer |
| STATUS-01 | A.I.O. | Implementeret | Alle workers som egne synlige kort med nuværende og seneste operation, også eksportworker |
| STATUS-02 | A.I.O. | Implementeret | Bølgen bruger løbende playback-rate, der ikke nulstilles ved polling; stop ved pause/ventetid/stale status |
| PERF-02 | A.I.O. | Implementeret | Manuel 1–16 workers, Auto 1–8 konservativt efter CPU; DR's retry-begrænsninger bevares |
| REL-03 | A.I.O. | Udgivet og verificeret | v1.0.0.37, build 37, ZIP + manifest |
| QA-04 | Ejer | Afventer | Opdater, start sync, tryk Pause, bekræft status og genoptag; tryk Stop separat og bekræft afslutning |

Pause er kooperativ: allerede igangværende I/O færdiggøres; status er "Pause anmodet" indtil enheder er drænet. Stop afbryder aktive HTTP-kald og frigør pausen, stopper planlagt delvis retry og udskyder intervalkørsel, men beholder gennemførte registreringer og tidligere fulde checkpoint. Midlertidige mediefiler skrives nu atomisk, så en afbrydelse ikke afkorter tidligere .strm/cover/undertekst. FFmpeg-download kan stoppes, ikke pauses. Brugerfladen viser kun serverens bekræftede status; ingen påstand om umiddelbart stoppet ved klik. Høj worker-grænse kræver ikke høj CPU; netværk, DR og en enkelt eksportworker kan være flaskehalse. Én release, ingen live serverinstallation.

Testbevis: .NET-regressioner med syntetisk DR-respons og faktisk adapter-/eksportindgang: pause hindrer nye enheder, dræn før IsPaused, genoptag og stop af pauset exporter, bevar færdige registreringer og ukendte filer. Test af kontrollens faktiske retry-service, sen pause, stop/resume og ekstern cancellation. Eksisterende link bevares ved afbrudt atomisk skrivning. 16-slot syntetisk test verificerer mere end 8 samtidige opslag, ikke bare kosmetisk tal. Chromium desktop, mobil og reduceret bevægelse bestod med kontrolknapper, bekræftelser, synlige workerfelter, animeret transform over rigtige frames og hurtigere playbackRate ved flere aktive workers. Ingen fysisk NAS-test.

### Udgivet v1.0.0.37
[GitHub-release](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/releases/tag/v1.0.0.37), tag commit 59188cad4e2774b578ad7b8b467a43402783a1a8. [Build 37](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/actions/runs/51076030281) bestod; manifestets MD5 e2f08b96a041dcdd20f1370b4fc9d734 matcher downloadet ZIP; ZIP-integritet og meta.json version/ABI verificeret. Ingen fysisk v37-test. QA-04 afventer ejers test af pause, fortsæt, stop, bølgeanimation og arbejdsoverblik. Ingen aktiv reservation.

## 22. december kl. 15.15 – ny reservation
A.I.O. reserverer PIPE-01: parallel titel/metadata- og eksportarbejde. Separate puljer, løbende eksport, sikker registrering, køstatus, pause/stop. A.I.O. koordinerer lokale ændringer i LibraryExporter, SyncService, PluginConfiguration, configPage og tests; ingen andre parallelle writers på main.

### PIPE-01 – status efter samlet udvikling
Implementeret: kontinuerlige titelworkers uden chunk-barriere, særskilt 1–8 eksportpulje med løbende .strm/.nfo/cover/undertekster, serietræer beskyttet mod overlap, serialiseret eksportregister og checkpoint. Katalogworkers 1–16. Auto henholdsvis 1–8 og 1–4. Uventet fejl stopper indlæggelse af nyt arbejde; færdige registreringer bevares, ingen oprydning ved afbrudt batch. Opdaterede workerfelter og fast layout; SVG-bølger genereret efter faktiske handlinger i begge puljer, afvikles ikke ved stale/pause/ventetid. Fysisk hastighed og NAS er endnu ikke verificeret.
Lokale beviser: .NET-regressioner med hurtig anden/tredje titel før langsom første, samtidighedsgrænse, auth/429 og længste Retry-After, parallel eksport før input lukker, samme serie, kollisionsbeskyttelse, checkpoint og stop/pause. Produktionsbuild 0 fejl og 0 advarsler. Browserfixture med lange/korte tekster og kontrol af faktiske SVG-paths i fire viewport-profiler. Release afventer workflow og manifestverifikation. QA-05: ejer afprøver 12 titelworkers + 4 eksportworkers og retter eventuelt efter faktisk throughput. Ingen andre aktive reservationer.

### Udgivet v1.0.0.38
[Release](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/releases/tag/v1.0.0.38), tag commit 7ba957130a36c65e649bb145bc83a54ff5bb8e42. [Build 38](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/actions/runs/51080522705) bestod. Manifest og faktisk ZIP har samme MD5 6c5c3bcf2de1cb1d61a5e5de7a821259, meta.json version/ABI og ZIP-integritet verificeret. Ingen fysisk NAS-test. QA-05 afventer ejerens test; PIPE-01 afsluttet, ingen aktiv reservation.


## 22. december kl. 18.24 – DR-05 reservation
A.I.O. reserverer DR-05: afgræns den præcise Bookmarks-reference i anonymt katalog. Ejerens nyeste log: 0 tekniske titelfejl, 1.137 DRM-fravalg, og én HTTP 404 Unknown list for Bookmarks side 1. Ret traversal og test normal offentlig liste, navnelignende liste, ægte 404 og tomt katalog. Bevar øvrig beskyttelse, ingen DRM/adgangsændring. Arbejdsfiler: DrtvAdapter.cs, tests/Program.cs, PLAN.md, DECISIONS.md, WORK.md.

### DR-05 – implementeret
Den tomme/referencebaserede Bookmarks-widget ignoreres ved discovery af det anonyme katalog. Intet kald til den tomme personlige liste. En positiv indlejret liste med indhold eller konkret paginering skal stadig verificeres; ligeledes alle andre liste-ID'er. Ingen undertrykkelse af almindelige 404/500, ingen ændring i DRM eller eksportregler. Tests dækker eksakt/casevariant, øvrig offentlig paginering, lignende ID med 404, tomt katalog og konkret listeindhold som fortsat giver en reel advarsel. Den nye log bekræfter 0 tekniske titelfejl og 1.137 DRM-fravalg. Ingen fysisk DR-test fra denne maskine. Næste pakke QA-06: ejer kører ny fuld synkronisering, kontrollerer katalogbemærkning og log; tidligere ufuldstændigt checkpoint ikke ændret. Afventer verifikation af release.

Lokal .NET 10.0.405 regressionstest bestod; produktionsbuild 0 fejl, 0 advarsler.


### Udgivet v1.0.0.39
[Release](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/releases/tag/v1.0.0.39), tag commit 12407621fe7ae611a9b18a5f0372c265d3c033c0. [Build 39](https://github.com/Salvationdk/Tiny-OnlineSourceJelly/actions/runs/51123157269) bestod. Manifest og downloadet ZIP har samme MD5 8d03bb7821f6b5fcff0cc1d5258c0b99; ZIP-integritet og meta.json version/ABI verificeret. DR-05 afsluttet, QA-06 afventer ny fuld fysisk kørsel; ingen aktiv reservation.
