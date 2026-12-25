# Real Chess Training (RCT)

Eigenständiges Trainings-Portal für **Noel Studer** (Next Level Chess), Programm **„Real Chess Training"**.
Abgeleitet vom RookHub-Stack (`/home/kahalm/claude/rookhubstack/rookhub`), aber ein **neues, schlankes**
Projekt mit **genau einem Feature**: dem Kalkulations-Trial.

## Was es ist

1. **Registrierung mit E-Mail als Pflichtfeld** (bei RookHub ist E-Mail optional — hier NICHT) + Login.
   Auth (JWT) aus RookHub übernommen.
2. Nach dem Login: **nur ein „Trial"-Knopf**.
3. Trial öffnet die **„Real Chess Training Guidelines"** (der Erklärtext) und dann die 6 Test-Stellungen.
4. Die Stellungen laufen im **exakten RookHub-Kalkulationsmodus** (wie der Noel-Kurs): interaktives Brett
   ohne Lösung, Nutzer legt EINE Linie/Festlegung an, Trainingszeit läuft, Selbstbewertung danach.
   45-Minuten-Timer über alle Stellungen (Guidelines: „Hard stop").
5. **Review-Schritt am Ende: das Breakdown-Video** — vom eigenen Server, YouTube-Link nur für Admins
   (siehe „Review-Videos").

## Stack (voller RookHub-Klon)

- Backend: **.NET 10** Minimal-hosting API + **EF Core (MySQL)** + JWT-Auth.
- Frontend: **Angular 21.2** (gepinnt! siehe ⚠️-Abschnitt) standalone + Material + **ngx-translate (de/en)** + chessground-Brett.
- **docker-compose** (db + api + frontend) + **CI** (GitHub Actions).
- Layout gespiegelt von RookHub: `src/api/Rct.Api`, `src/frontend/app`.

## Trial-Inhalt (fix)

Kalkulationsbuch „Real Chess Training — Trial" mit 6 Stellungen (IsCalculation, je eine Info-/Calc-Position):

```
r1b2rk1/pppq1ppp/1bn5/8/3N4/4BB2/PPPQ1PPP/R3K2R w KQ - 0 1
2r2rk1/1b1qbppp/p3p3/1p1pP3/3P1N2/P3PNP1/1P1Q3P/2R2RK1 b - - 0 1
7r/k1p1Npp1/p1P4p/4p3/4q3/1R6/PPP3P1/3R2K1 w - - 0 1
2rr3k/4q2p/2npb3/p3pp2/1pP4P/1P1Q2P1/P1N2PBK/3R1R2 w - - 0 1
rn1qkb1r/ppp1pppp/8/3n1b2/8/4PN2/PP1P1PPP/RNBQKB1R w KQkq - 0 1
2r2rk1/2qnbppp/p2p1n2/1p2pP2/4P3/PNNQB3/1PP3PP/1K1R3R w - - 0 1
```

Breakdown-Video: https://www.youtube.com/watch?v=EgDwm7AOLTg (`CalculationService.TrialVideoUrl`)

## Review-Videos (seit v0.10.0)

- Alle sehen die **lokale Datei**; die YouTube-Adresse (`ChapterRelease.VideoUrl`) geht auch im JSON
  **nur an Admins** — beim Ergänzen von Endpunkten beachten. Andere bekommen nur `hasVideo`.
- Ordner: `Videos__Path` (leer = aus, Anzeige „not available"). In `compose.yml` per `VIDEOS_HOST_DIR`
  in `.env`, nur lesend nach `/videos`. Zuordnung über `[<YouTube-Id>].mp4` am Dateinamen
  (Unterordner ok, Symlinks nie); neue Dateien werden nach höchstens 30 s ohne Neustart gefunden.
- `GET /api/calculations/positions/{id}/video` (angemeldet, Zugriffsprüfung wie die Stellung) liefert
  Stand + signierte Adresse `/api/videos/{token}` (6 h, an Nutzer + Stellung + Video gebunden, eigener
  aus `Jwt:Key` abgeleiteter Schlüssel, kein JWT). Zugriff wird beim Abspielen erneut geprüft.
- `/api/videos/` hat einen eigenen Rate-Limit-Topf und eine eigene nginx-location (kein Puffern, kein
  access_log, KEIN `add_header` darin). Der Service Worker wird per `?ngsw-bypass` umgangen.

## Anmeldung mit RookHub (seit v0.11.0)

- Knopf „Sign in with RookHub" auf der Anmeldeseite, nur mit Konfiguration (`RookHub__BaseUrl`, `RookHub__SharedSecret`,
  optional `RookHub__ApiUrl`; in `.env` `ROOKHUB_*`). Ohne sie: kein Knopf, Endpunkte 404. Gegenstück in RookHub:
  `docs/api/rct-anmeldung.md`, dort `RCT_BASE_URL` + `RCT_SHARED_SECRET` und das Recht **`rct.access`**.
- Ablauf: `POST /api/auth/rookhub/start` legt state + PKCE-Verifier in ein signiertes `__Host-`-Cookie → RookHub
  `/connect/rct` (Anmeldung, Bestätigung, Rechteprüfung) → zurück auf `/auth/rookhub#code=…&state=…` →
  `POST …/complete` löst den Einmal-Code Server zu Server ein → eigenes RCT-JWT mit den Claims `rh`/`rhat`.
- **Zuordnung NUR über `AppUser.RookHubUserId`** (eindeutig), nie über Name oder E-Mail: RookHub bestätigt E-Mails nicht.
  Bestehende Konten verbindet der Nutzer im Profil (Passwort nötig, Vorgang ans startende Konto gebunden).
- **Kurszugang wird abgeleitet, nie in `CourseAccess` geschrieben** (`CalculationService.GetCourseAccessAsync`); Admin oder
  Tester wird man dadurch nie.
- `RookHubAccessService` fragt je Nutzer höchstens alle 5 min nach. Nein → RookHub-Sitzung (401) und abgeleiteter
  Zugang enden. RookHub ohne klare Antwort → letzte Bestätigung gilt bis 12 h weiter. Konten ohne Verbindung fragen nie.
- Über RookHub entstandene Konten haben `PasswordHash = ""` und die Adresse `rookhub-<id>@rct.invalid`: Passwörter nur über
  `AuthService.VerifyPassword`/`HasProof` prüfen, Adressen nur über `AppUser.RealEmail` zeigen oder anschreiben. Passwort
  setzen, E-Mail setzen und Konto löschen verlangen dort eine höchstens 10 min alte RookHub-Anmeldung.
- `AppUser.RookHubUsername` ist nur Anzeige (Stand der letzten Anmeldung/Verbindung, null = noch unbekannt). Lösen immer über
  `AppUser.DisconnectRookHub()`; im Profil nur mit eigenem Passwort. Ein neues Passwort löst die Verbindung nicht von selbst: die
  Reset-Seite fragt danach (`POST /api/auth/reset-password/info`, nur mit gültigem Link), nie vorausgewählt, weil die nächste
  RookHub-Anmeldung sonst ein zweites Konto anlegt; bleibt die Auskunft aus, verweist sie aufs Profil. Neues Verbinden meldet eine Mail an die Adresse des Kontos (nebenher, darf scheitern).

## Konten und Passwörter

- Angemeldet wird mit Benutzername ODER E-Mail, deshalb darf ein Name nie die E-Mail eines anderen Kontos sein (und umgekehrt): neue
  Stellen prüfen über `AuthService.IsUsernameTakenAsync`/`IsEmailTakenAsync`. Bestehende Überschneidungen bleiben beide anmeldbar.
- Falsche Passwörter bremsen (bis 4 s je Prüfung), sperren aber nie. Bei angemeldeten Konten über `VerifyPasswordThrottledAsync`/`HasProofAsync`
  prüfen und dem Endpunkt eine Rate-Limit-Policy geben (`auth` bzw. `profile`, je 10/min und Adresse).
- Reset-Links: ein neuer entwertet die früheren nicht (anfordern kann ihn jeder); Einlösen und jede Änderung von Passwort oder E-Mail beenden alle.
- Beispielwerte aus dem Repo (`PlaceholderSecrets`): als `Jwt:Key` startet die API damit nur in Development, `ADMIN_PASSWORD` und das
  RookHub-Geheimnis gelten als nicht gesetzt. Das Admin-Konto aus der `.env` entsteht nur, solange es keinen aktiven Admin gibt.
- `ExecuteDelete`/`ExecuteUpdate` wirken sofort: dürfen sie nur zusammen mit einem `SaveChanges` gelten, beides in `AppDbContext.InTransactionAsync`.

## Rechenzeit an RookHub (seit v0.12.0)

- `CalculationService` bucht jede Schreibung in EINER Transaktion mit Sperre auf der Kontozeile (`InUserTransactionAsync`) und hält die
  wirklich neu angerechneten Sekunden je Konto und **UTC-Tag** in `TrainingDays` fest. Zugriffsprüfungen gehören davor, nicht hinein
  (sie schreiben über eine andere Verbindung in dieselbe Zeile). Alte Gesamtsummen sind bewusst nicht nachgebucht.
- `RookHubTrainingSync` (Hintergrund, alle 2 min, bei Fehlern bis 1 h Pause) meldet offene Tage **verbundener** Konten als Tagessumme an
  `POST /api/rct-connect/training`, mit demselben Geheimnis wie die Anmeldung. Das Speichern im Trainer wartet nie darauf.
- Offen = `Seconds > SyncedSeconds`, also übersteht es Ausfälle und Neustarts; wer sich später verbindet, dessen Tage werden nachgeholt.
  Ein gemeldeter Tag geht nie an ein anderes RookHub-Konto. Lehnt RookHub ein Konto ab, bleibt sein Tag offen (neuer Versuch nach 1 h).
- Übertragen werden nur Konto-Nummer, Tag und Sekunden. Das Ansehen der Review-Videos wird nicht gemessen.

## Speichern beim Verlassen der Seite

- `pagehide` schickt Offenes mit `keepalive` (HttpClient mit `withFetch`; gemeinsamer Vorrat unter der 64-KB-Grenze, Bewertung vor Baum)
  und legt es zusätzlich je Konto im Gerätespeicher ab (`calc-leave.ts`: `rct_calc_unload_*` Baum, `rct_calc_review_*` Zeit, Festlegung,
  Bewertung). Auch eine gescheiterte Meldung und Offenes beim Verlassen des Trainers liegen dort. Bestätigt = Kopie weg; sonst reicht der
  nächste Besuch des Buchs sie nach. Ohne Konto gibt es keine Kopien (dort IST der Gerätespeicher das Ziel).
- Ob eine Kopie schon ankam, sagt nie der Inhalt, sondern die Kennung des letzten Schreibvorgangs: `CalculationTrees.TreeWriteId` (Client
  vergleicht) und `ReviewWriteId` (Server vergleicht über `KnownReviewWriteIds`). Steht der Server auf einem anderen Stand, gewinnt er.
- Zeit zählt je Marke nur einmal, auch wenn sie nach neueren kommt: `SecondsTokenLog` hält die letzten 50 Marken je Stellung.
- „Baum verwerfen" lässt die Zeile mit leerem Baum stehen (sonst ginge die Kennung verloren).

## Guidelines-Text (Trial-Erklärseite)

> **The Goal:** Train your decision-making under pressure.
> **The Process:** 45-min timer; manage your time; commit to ONE move per puzzle (write it down as you'd
> play it); hard stop when the timer rings; review with the breakdown video afterwards.
> **The Mindset:** embrace the struggle (0 points is okay); push through the wall (commit to the least bad
> option); focus on the process, not the outcome; good enough, not perfect.
> **The Golden Rule:** exactly one choice per position, every single time.
> **Benefits:** confidence, time management, spotting tactics without hints, distinguishing key moments from
> „good enough", games feeling easier.

## Port-Herkunft (aus RookHub übernommen)

- Auth-Vertikale (AppUser, AuthService/Controller, JWT, Frontend auth.service/guard/interceptor,
  Login/Register) — **E-Mail als Pflicht** angepasst.
- Kalkulationsmodus-Vertikale (Book/BookPuzzle/CalculationTree/Grades, CalculationService/Controller +
  DTOs; Frontend CalculationComponent + Brett + calc-review) — auf „ein fixes Trial-Buch" reduziert
  (ohne Kurs-/Gruppen-/Chessable-/Serien-Kopplung).

Später doch übernommen (v0.3.0): Profil-Vertikale (Name/E-Mail/Passwort ändern, Konto löschen),
Passwort-Reset per Mail, PWA (ngsw + Manifest) und TWA-Android-Build, Kapitel-Authoring
(FenListParser verbatim). Nicht übernommen: Repertoires, Turniere, Puzzles, Freunde, Endless,
Kurse-allgemein, Chessable-Import, Kalkulations-Serie/Scheduler, Benachrichtigungen.

## ⚠️ Angular-Version: 21.2 ist PFLICHT (nicht upgraden!)

RCT ist bewusst auf **Angular 21.2.x gepinnt** — NICHT auf 22 heben, solange der Code nicht auf
Signals/markForCheck umgebaut ist. Grund (2026-08-20 hart erarbeitet): **Angular 22 rendert nach
HTTP-Antworten nicht mehr neu**, wenn Views nicht explizit markiert sind (Signals, AsyncPipe,
markForCheck, DOM-Events, impure Pipes). Der klassische Zone-Pfad (Feld-Mutation im subscribe →
onMicrotaskEmpty → globaler Tick → CheckAlways-Refresh) refresht in 22.1.x unmarkierte Views NICHT
mehr — selbst `provideZoneChangeDetection()` + zone.js ändern das nicht (in frischer `ng new`-App
reproduziert). Symptom hier: Brett/Trial luden nie („Spinner für immer"), Zustand war korrekt
gesetzt, nur die View blieb stehen; jeder Tastendruck holte alles nach (Event-Marks).

## Build/Dev-Konventionen

- .NET 10 SDK in `~/.dotnet` (nicht im PATH): `export PATH="$HOME/.dotnet:$PATH"`; `dotnet ef` braucht
  `ConnectionStrings__DefaultConnection` als Env (DesignTimeDbContextFactory wirft sonst).
- Frontend: Node 24 (via `~/.local/bin`), `npx ng build` / `npx ng serve` (Proxy `/api`→`localhost:5080`).
- JWT: `Jwt__Key` ≥ 32 Bytes Pflicht (Fail-fast beim Start).
- CI: Push auf `main` → `:dev`-Images (ghcr.io/kahalm/rct-api|rct-frontend), Tag `v*` → `:latest`.
  Gate: Build + `tests/Rct.Api.Tests` gegen eine MariaDB. Lokal `RCT_TEST_MYSQL="server=127.0.0.1;port=…;user=root;password=…"` auf einen
  Wegwerf-Container setzen (nie die Live-DB), dann `cd tests/Rct.Api.Tests && dotnet test`.
- Workflows: `permissions: {}` oben, Rechte je Job; Actions nur per Commit-SHA mit Versionskommentar, dieselbe Action überall
  auf demselben Stand; Secrets nur über `env:`/`with:`, Android-Schlüssel nur im `sign`-Job. Geprüft von `CiWorkflowTests`
  (ohne DB: `dotnet test --filter FullyQualifiedName~CiWorkflowTests`).
- `audit.yml` sucht montags bekannte Lücken: ab „high" in Ausgeliefertem (NuGet der API, npm ohne dev) wird der Lauf rot (Mail von GitHub),
  Bauwerkzeuge geben nur eine Warnung. Bau und Images hängen nicht daran.
- Versionskonvention wie RookHub: `src/environments/changelog.ts` (APP_VERSION, nur typografische „…").

## Status

Remote: https://github.com/kahalm/rct (public, CI auf main). **LIVE als Stack /opt/stacks/rct**
(https://rct.oberschmid.homes; Frontend :8092, API :5004; `:dev`-Images; weder Watchtower noch
ein Deploy-Webhook — ein main-Push geht erst mit einem Pull im Stack live). Secrets/Admin-Zugang: /opt/stacks/rct/.env;
TWA-Keystore: /opt/stacks/rct/android-keystore/. v0.2.0 AdminSeeder + 45-Minuten-Hinweis;
v0.3.0 Profil/Reset/Authoring/PWA/TWA; v0.3.1 Code-Review-Härtung + Dark-Mode (Standard dunkel).
ACHTUNG: `compose up` im Repo-Verzeichnis kollidiert mit den Live-Containernamen (rct-api/…) —
lokale Tests gegen Wegwerf-MariaDB + `dotnet run` fahren, NIE gegen den Live-Stack.
