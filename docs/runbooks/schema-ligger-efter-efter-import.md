# Schema ligger efter efter import — operatör-runbook

## Symtom
- Portal eller applikation ger 500-fel som nämner en saknad kolumn, t.ex.
  `Invalid column name '...'`.
- En modultabell saknar kolumner som finns beskrivna i SQL-skriptet.
- Valideringen på `/admin/moduledefinitions` visar rött för en modul.
- Ett paket med "senaste koden" har nyligen importerats, men databasschemat
  verkar inte uppdaterat.

## Rotorsak
Import av ett artifact-zip är **versionsgated**, inte schemagated. Importen
skapar eller uppdaterar bara `omp.Artifacts`; den kör INTE moduldefinitionens
SQL-skript. Skripten körs när själva moduldefinitionen importeras och dess
`definitionVersion` är **lika med eller nyare än** den tillämpade: då körs varje
skript, utom valideringsskript, som saknar en lyckad körning för sitt aktuella
innehåll (SHA-256 i `omp.ModuleDefinitionSqlExecutions`). En äldre definition
kör inte sina skript. Två undantag finns (se
`ArtifactZipImportService.ExecuteModuleDefinitionSqlAsync` och
`RequiresPreApplySqlRepairs`): för plattformskärnan `omp_core` körs de
inbäddade reparationsskripten alltid före tillämpning, oavsett version; för
övriga moduler jämförs det fysiska schemat med det definitionen deklarerar
(scheman, tabeller, kolumner, index, constraints, triggers) och de skript
vars objekt saknas körs om, även när versionsgrinden annars hoppar över
definitionen. Med en äldre definition läks alltså inte ett objekt som
definitionen inte deklarerar.

Om `definitionVersion` redan hade höjts vid ett tidigare importtillfälle utan
att SQL:en exekverades räcker det att importera samma, oförändrade
moduldefinition igen. Ändrat innehåll kräver ett nytt `definitionVersion`. Om
ett skript på en tillämpad definition ändå saknar en lyckad körning markeras
importen som misslyckad. Om någon artifact i paketet misslyckas skjuts
SQL-körningen för övriga moduler än `omp_core` upp till nästa import där alla
artifacts lyckas.

## Åtgärd
1. Öppna Portal → Admin → Module Definitions och kontrollera vilken
   `definitionVersion` som är aktiv för modulen.
2. Identifiera det idempotenta setup/repair-SQL som motsvarar modulen. För
   OMP core är det:
   `sql/1-setup-openmoduleplatform.sql`
   För andra moduler finns sökvägen i moduldefinitionens `sqlScripts`.
3. Kör SQL-skriptet mot `OpenModulePlatform`-databasen med `sqlcmd` eller
   SSMS. Skriptet är idempotent, så det är säkert att köra igen.
4. Verifiera att felet försvinner och att `/admin/moduledefinitions` visar
   grönt.
5. Om nödvändigt, lägg på eller tillämpa den aktuella moduldefinitionen så
   att den tillämpade versionen matchar det avsedda kontraktet.

## Förebygg
- Varje gång en moduldefinition-ägd `.sql`-fil ändras måste samma
  commit/ändring också:
  1. Höja `definitionVersion` i aktuell `.module-definition.json`.
  2. Köra `scripts/dev/embed-module-definition-sql.ps1` för att bädda in det
     uppdaterade SQL:et och uppdatera `sha256`.
  3. Uppdatera relevanta `minModuleDefinitionVersion` i
     `omp-components.json` om en komponent behöver det nya kontraktet.
