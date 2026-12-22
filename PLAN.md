# PLAN.md – Tiny OnlineSourceJelly

## Mål
Jellyfin 12.4.0, native .NET 10-plugin. Kun autoriserede kilder; DR TV er nu eneste understøttede kilde. Målet er afspillelige titler, ikke blot størrelsen på kataloget.

## 1. Katalog og fejl
- Gennemgå kataloget i batches; en ukendt liste (HTTP 404 Unknown list) skal ikke blokere resten.
- Ny fuld kørsel genprøver kilderne; gem checkpoint efter gennemført eksport.
- Skeln mellem fundet, kontrolleret, godkendt, fravalgt, fejl og ukendt. En fejlrapport skal have titlens ID og konkret årsag. Livevisningen viser seneste hændelser; kildevisningen har hele den gemte fejllog og JSON-download.
- 404/410 på samtlige videokvaliteter eller kun eksplicit DRM-beskyttede/ikke-tilgængelige kvaliteter betyder ingen understøttet afspilning via pluginet. Ukendt eller blandet svar, metadata-404, midlertidigt netværk, rate limit og loginfejl er ikke bevis på udløb.

## 2. Sikker oprydning
- Kun pluginregistrerede DR-eksporter omfattes af automatisk oprydning; ingen sletning af manuelt oprettede medier, eller hvor andre kilder bruger samme registrerede sti.
- Ingen generel oprydning ved ufuldstændig katalogisering/partial sync. Efter færdiggjort titelkontrol kan eksplicit bekræftede utilgængelige titler fjernes, når oprydning er aktiveret. Ved login-abort bevares eksisterende filer.
- Ingen genaktivering eller synkronisering af andre kilder. Gamle konfigurationsdata og historiske NAS-filer ændres ikke af denne migration. Hvis tidligere genererede filer fortsat findes i biblioteket, skal ejeren kontrollere og eventuelt fjerne de konkrete tidligere eksportmapper separat.

## 3. Test/release
1. `dotnet run --project tests/TinyOnlineSourceJelly.Tests.csproj -c Release` med syntetiske svar.
2. `dotnet build Jellyfin.Plugin.TinyOnlineSourceJelly/Jellyfin.Plugin.TinyOnlineSourceJelly.csproj -c Release`. Kontrollér JavaScript med `node --check` efter udtræk af scriptblokken.
3. Eksisterende GitHub-workflow bygger ZIP, meta.json og opdaterer manifest. Verificér release, checksum og manifestversion før aflevering.
4. Ejer: tag backup af Jellyfin-konfiguration og eksportregistrene. Opdater pluginet via Dashboard > Plugins, genstart tjenesten. Tjek at kun DR TV er synlig, start fuld synkronisering, og hent fejllog under kilden. Prøv en godkendt titel i Jellyfin og kontroller, at midlertidige fejl ikke fjerner eksisterende indhold.
5. Ingen påstand om faktisk afspilning/DR-login før fysisk test. Undgå at sende loginoplysninger eller signerede adresser i loggen.

## 4. Opfølgning
- Sammenlign faktisk afspilningsresultat og log med den tidligere batch på 5.928 kontrollerede titler og 1.152 ikke-godkendte (historisk brugerobservation, ikke nyt testresultat).
- Gennemgå eventuelle resterende tekniske fejl og ufuldstændige kataloger, uden at omgå adgangsbegrænsninger.

## 5. Drift og arbejdsvisning (22. december)
- Resultater: godkendt HLS-kandidat, DRM, andet manglende afspilningslink, teknisk fejl, kategorifravalg, samt evt. uafklarede checkpoints. Ikke-afspillelige titler er ikke programfejl. Komplet fejllog og fravalgslog adskilt i én JSON-rapport; kontrollerede = summen af disjunkte udfald.
- Hvis DR indlejrer en fuld listes første side, skal den ikke hentes igen blot fordi samme liste også fremgår som reference. Fetch næste sider når påkrævet. En reel 404 Unknown list registreres med sikkert liste-ID, separat katalogbemærkning; resten fortsætter. Ukendte titler må ikke slettes når inventaret er ufuldstændigt. En 500/anden ægte fejl er fortsat en fejl. Katalogets sidst forsøgte kørsel holdes adskilt fra seneste fuldt verificerede.
- Dashboardet viser realtidsmålinger: aktive titelworkers (metadata, streamopslag, kvalitetskontrol), separat eksport (STRM, NFO, billeder, undertekster, registrering/oprydning), resultatfordeling, observeret titeltempo, logiske CPU'er, Jellyfin-processens CPU/RAM. Ingen opdigtede værdier eller påstand om målte netværkshastigheder. Bølgeanimation stopper ved inaktivitet, ventetid eller mistet status; reduceret bevægelse respekteres.
- Indstillinger: stille 1, almindelig 2, hurtig 4, kraftig op til 8. Auto starter konservativt efter CPU (1–4); valg foretages efter server og netværk, ikke klientens telefon. Ingen aggressiv automatisk optrapning, og HTTP 429/Retry-After og checkpoint genoptagelse respekteres. Manuelt 8 garanterer ikke hurtigere total eksport, da disk og DR kan være flaskehalse.
- Fysisk accept: efter opdatering, start fuld synkronisering, se arbejdet, sammenlign summen af udfald, download rapport, og afprøv faktiske godkendte DR-titler. Ved gentaget ægte 404 undersøg sikkert liste-ID fra rapporten og officiel katalogreference, ingen omgåelse eller generel sletning.

## 6. Pause, stop og workerfelter (22. december)
- Admin POST Control/pause|resume|stop. Klient viser serverens faktiske status, skelner anmodning og bekræftet stoppet/pauset. Bevar aktuel kørsel og checkpoint ved pause; stop skal også annulere en ventende partial retry. Når stoppet, skal ejeren kunne starte en ny synkronisering fra sidst fuldførte batch. Stop afbryder/klarer igangværende enheder, ingen generel oprydning efter afbrudt inventar. Atomiske filskrivninger og korrekte rettigheder bevares.
- Arbejdsenheder: titelworker viser fx hent programdata, beskrivelse/genre, billedreferencer, serie/sæson, link og DRM, HLS-kvalitet. Eksportworker viser faktisk filoperation + titel, og hver titelworker beholder seneste konkrete trin mellem polling-svar. Bølgens faktiske afspilningshastighed afhænger af målte aktive workers/eksport, pauser ved reelle ventetider og ved manglende friske statusmålinger. Systemets reducerede bevægelse respekteres med eksplicit sidevalg.
- Manuel 1–16, Auto 1–8 baseret på serverens tildelte CPU. CPU 10 % ved 8 på ejerens server er forenelig med I/O-flaskehals, ikke tegn på at ekstra workers med sikkerhed kan fordoble hastigheden. Respekter timeout/429/Retry-After; start fx 12 og sammenlign målt titeltempo før 16.
- Fysisk accept: synkroniser, verificer at workerfelterne opdateres, pause mens titler indlæses, afvent status "På pause" og et standset kontroltal; genoptag, stop separat og afvent "Stoppet". Prøv også pause/stop under ventende delvis retry. Bekræft at tidligere gyldig titel stadig kan åbnes. Test grafiske bølger med systemets reducerede bevægelse hhv. sidevalg. Ingen claim om fysisk accept inden brugerens resultat.

## 7. Kontinuerlig parallel pipeline (22. december kl. 15.15)
- Titelworkers: manuel 1–16/Auto 1–8, henter programdata, metadata, kontrollerer link og understøttet kvalitet uafhængigt. Ledig plads tager næste titel; en langsom titel må ikke blokere allerede godkendte titler. Kategoriklassifikation skal stadig være kendt før eksport. Stop nye opslag ved konstateret loginfejl/429; dræn igangværende for at respektere længste Retry-After.
- Eksportworkers: uafhængig manuel 1–8 (standard 2), Auto 1–4 baseret på serverens tildelte CPU. Godkendte titler sendes straks til eksportkøen, også mens kataloget stadig kontrolleres. Eksport af samme serie eller overlappende mappesti serialiseres; forskellige film/serier kan skrives parallelt. Registrering og tællere opdateres serialiseret; oprydning først efter puljen er færdig. Enkeltfiler skrives atomisk, færdige poster gemmes ved pause/stop/fejl efter behov; en afbrudt titel kan efterlade en allerede færdig enkeltfil, men genprøves uden fremrykket checkpoint. Ingen DRM- eller kildepolitikændring.
- Dashboard: begge puljer og deres konkrete titler, seneste aktivitet, ikke færdige (inkl. aktive), antal eksporteret. Bølger dannes i kode (SVG requestAnimationFrame) af faktiske operationer, antal aktive og type. Fast reserverede felter med læsbar fuld tekst i tooltip, ikke layout-hop ved varierende status. Stop animation ved pause, ventetid, stagneret status og reduceret bevægelse med frivillig sideaktivering.
- Fysisk accept: prøv 12 titelworkers og 4 eksportworkers som udgangspunkt, sammenlign faktisk titler/min og disk/CPU/netværk; bekræft at eksport begynder før sidste katalogtitel. Prøv Pause/Fortsæt/Stop mens begge puljer er aktive. Bekræft at dashboardet ikke hopper ved lange titler; hent log ved fejl.

## 8. Anonymt katalog: personlige bogmærker (22. december kl. 18.24)
- Den fulde DR-log viste 0 tekniske titelfejl, 1.137 DRM-fravalg og præcis én katalogbemærkning: HTTP 404 Unknown list, liste `Bookmarks`, side 1.
- Katalogopslag bruger `sub=Anonymous`. Den eksakte tomme/referencebaserede Bookmarks-widget klassificeres uden for det offentlige katalog, før den bliver et planlagt listeopslag. Ingen request til den tomme personlige liste. Andre lister, faktisk indlejret indhold, konkret paginering og ægte katalogfejl beholder normale kontroller og advarsler; et tomt katalog er fortsat uverificeret.
- Ny fuld kørsel kræves til at afprøve rettelsen og genberegne katalogstatus. Et gammelt ufuldstændigt checkpoint omklassificeres ikke. Automatisk oprydning er fortsat underlagt eksisterende fuldstændigheds-, kilde- og eksportregisterkontroller.
