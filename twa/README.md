# Android-TWA (APK/AAB)

Gebaut via GitHub-Action `android-twa.yml` (workflow_dispatch) aus `twa-manifest.json`
(Domain rct.oberschmid.homes). Signing-Keystore liegt als Repo-Secret
(ANDROID_KEYSTORE_BASE64/-PASSWORD, ANDROID_KEY_PASSWORD); Original + Passwörter:
/opt/stacks/rct/android-keystore/ auf der Box. Alias: rct.

Zwei Jobs: `build` baut mit Bubblewrap unsigniert (npm-Baum aus `bubblewrap/package-lock.json`, `npm ci
--ignore-scripts`, keine Secrets) und reicht das Artefakt `rct-android-unsigned` weiter; `sign` hat als einziger die
Secrets, nutzt nur `apksigner`/`jarsigner` und lädt `rct-android` hoch. Der Fingerabdruck steht am Ende des
Signier-Schritts im Log. Die Regeln für alle Workflows prüft `tests/Rct.Api.Tests/CiWorkflowTests.cs` (ohne Datenbank).

Wichtig: Die Icon-URLs müssen live erreichbar sein (Deploy vor dem ersten Build) und
für die adressleisten-freie TWA braucht es assetlinks.json (Digital Asset Links) unter
https://rct.oberschmid.homes/.well-known/assetlinks.json mit dem Cert-Fingerprint —
ohne sie läuft die App als Custom Tab (mit URL-Leiste).
