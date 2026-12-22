# DECISIONS.md – beslutninger

## 2026-12-22 – DRTV og kildepolitik
- Nicolaj bad om at rette DRTV og fjerne ikke-lovlige streamudbydere. StreamIMDB og 123MoviesPlay fjernes fra aktiv kode, brugerflade og API. Katalogvisningerne for FMovies24 og HDFMovies fjernes også; kun DR TV er aktivt. Gamle filer og indstillinger efterlades uændrede, ikke kørt eller genaktiveret; historisk kode ligger i Git-historikken.
- Ingen DRM-omgåelse. DRM-only er en dokumenteret årsag til, at pluginet ikke tilbyder titelafspilning. Tvetydige svar behandles som ukendte, ikke permanent udløb.
- Et ukendt katalog beviser ikke, at tidligere titler er udløbet; gem fuld fejldiagnose. Bevar ukendte og beskyttede titler.
- Versionsstyring anvender det eksisterende GitHub-releaseworkflow. Ingen ændring af Jellyfin-serverens installation uden ejerens egen handling.

## 2026-12-22 – fysisk feedback fra v1.0.0.35
- 1.137 DRM/404-kombinationer i den komplette log er utilgængeligt indhold, ikke tekniske fejl. Bevar detaljer og markér særskilt; migrér kun gamle fulde rapporter med entydig præcis årsag og matchende antal. Ægte tekniske fejl forbliver fejl.
- Forældet DR-liste: fjern redundante kald til første side, når indhold faktisk er prefetch'et. Hvis DR stadig svarer 404 Unknown list, er det en katalogbemærkning med listeidentitet, ikke bevis for udløb af tidligere titler. Fortsæt resten og bevar ukendte eksisterende titler. Offentligt metadataopslag fra cloud afvist med 403; gælder ikke nødvendigvis ejerens server.
- Vælg workerprofil efter server og netværk. Auto anvender konservativ CPU-heuristik, ikke en fejlagtig automatisk internetmåling. Vis ægte procesmålinger og faktiske arbejdstrin; ingen simulerede fremskridt.

## 2026-12-22 – pause/stop, arbejdskort og kapacitet
- Brugeren forventer en direkte synkroniseringskontrol, ikke en kildeindstilling, der kun påvirker næste kørsel. Pause dræner aktive enheder og blokerer nye, stop annullerer og forhindrer, at en allerede ventende retry genopliver kørslen. Ingen ubekræftet "stoppet". Afsluttet eksportregistrering bevares.
- Skriv .strm og binære eksportmedier atomisk; behold gamle gyldige filer, når operationen afbrydes.
- Titelworkers er egentlige parallelle titelkontroller; filwriter er én separat worker til sikker eksport. Begge skal have nuværende og seneste arbejdsbeskrivelser. Manuel cap 16 og Auto 1–8; ingen automatisk belastningsoptrapning alene ud fra CPU, da netværk/kilde kan være flaskehals.

## 2026-12-22 – adskilte workerpuljer og stabilt dashboard
- Nicolaj vil have samtidig katalog/metadata og diskeksport, uden at vente på hele kataloget eller langsomme titler. Selvstændige grænser, ikke én fælles slider. Start med 12 + 4 til prøve, ikke en påstået optimal profil. Konservativ Auto, ingen kunstig hastighedsmåling.
- Én langvarig titel må ikke blokere de andre slots; en delt serie eller kolliderende sti må ikke skrives samtidigt. Registrer kun gennemført titel, bevar færdige filer, ingen generel oprydning ved afbrudt inventar. Sikkerhed, rate limit, adgang og DRM uændret.
- Statuskort har faste tekstfelter (afkortning med fuld tekst ved hover), og SVG tegnes direkte fra reelle workerhandlinger. Ingen animation baseret på køens størrelse alene. Reduceret bevægelse respekteres.

## 2026-12-22 – Bookmarks i anonymt katalog
- Ejerens log identificerer præcis `Bookmarks`, ikke en ukendt offentlig programliste. Den tomme/referencebaserede widget skal ikke behandles som en offentlig katalogkilde. Filtrér den eksakte ID (case-insensitive) ved discovery, ikke ved generelt at skjule HTTP 404 eller tvinge katalogflag til fuldendt.
- Bevar almindelig kontrol ved sammenlignelige men andre liste-ID'er, faktisk indlejret indhold og konkret paginering. Andre fejl beskytter fortsat ukendte eksisterende medier. Testen er syntetisk; reel DR-verifikation afventer næste fulde kørsel hos ejeren.
