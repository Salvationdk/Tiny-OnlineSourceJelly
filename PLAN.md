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
