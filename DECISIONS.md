# DECISIONS.md – beslutninger

## 2026-12-22 – DRTV og kildepolitik
- Nicolaj bad om at rette DRTV og fjerne ikke-lovlige streamudbydere. StreamIMDB og 123MoviesPlay fjernes fra aktiv kode, brugerflade og API. Katalogvisningerne for FMovies24 og HDFMovies fjernes også; kun DR TV er aktivt. Gamle filer og indstillinger efterlades uændrede, ikke kørt eller genaktiveret; historisk kode ligger i Git-historikken.
- Ingen DRM-omgåelse. DRM-only er en dokumenteret årsag til, at pluginet ikke tilbyder titelafspilning. Tvetydige svar behandles som ukendte, ikke permanent udløb.
- Et ukendt katalog beviser ikke, at tidligere titler er udløbet; gem fuld fejldiagnose. Bevar ukendte og beskyttede titler.
- Versionsstyring anvender det eksisterende GitHub-releaseworkflow. Ingen ændring af Jellyfin-serverens installation uden ejerens egen handling.
