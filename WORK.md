# WORK.md – fælles overdragelse

Opdateret 2026-12-22 af A.I.O. Arbejdsgrundlag: `main`, sidste tidligere udgivelse `v1.0.0.34` (manifestcommit 61b6d07). Nyeste verificerede udgivelse: v1.0.0.35. Nyeste version læses altid fra manifestet og verificeres mod release-aktivet.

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
