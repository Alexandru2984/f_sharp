# Plan de livrare

Fiecare etapă încheiată are commit separat cu identitatea umană folosită în repo, fără coautori sau atribuiri automate. Testele folosesc baze temporare. Producția se actualizează după verificarea buildului și un backup valid.

| Etapă | Livrabile | Criteriu de acceptare | Stare |
|---|---|---|---|
| 0. Audit | Surse, trust boundaries, inventar producție și riscuri | Constatări cu dovezi și limite explicite | Încheiat |
| 1. Recuperare | Backup al bazei active, integritate, retenție, timer, runbook și probă restaurare | Backup verificat; sursă inexistentă nu creează DB goală | Încheiat: backup activ restaurat în DB temporară, timer instalat; cron vechi eliminat |
| 2. Securitate aplicație | Origini exacte, sesiuni revocabile, parole/corpuri validate, no-store, limite numerice | Teste negative, izolare între conturi și sesiuni vechi respinse | Încheiat: 87 teste unitare și 27 verificări HTTP izolate trecute |
| 3. Corectitudine financiară | Monede separate în detector/abonamente/bugete, performanță și filtre/export | Regresii multi-currency, paginare, scoruri extreme și calcule deterministe | Încheiat: 93 teste unitare, 41 verificări HTTP; migrare bugete verificată |
| 4. Produs | Insights: prognoză, ritm zilnic, comparație, zile fără cheltuieli; abonamente cu următoarea plată; bugete cu monedă | Funcțiile rulează pe date reale ale contului și au stări goale utile | Încheiat: API insights, simulator, abonamente, filtre avansate, CSV filtrat și copie cheltuială |
| 5. UX | Design coerent, meniu mobil, grafice responsive, accesibilitate, mod luminos, URL navigation, acțiuni fără dublare | Probe browser desktop/mobil, tastatură, erori fără crash | Încheiat: Chromium desktop / 390px / 320px, mod luminos, dialog accesibil și navigare mobilă |
| 6. Runtime / lansare | .NET 10 LTS, nginx sigur, publish izolat, backup și rollback | Teste HTTP pe instanță izolată, health public și static assets după deploy | Încheiat: .NET 10.0.15 izolat, release imuabil activ, health local și assets verificate; nginx reîncărcat cu zonă nouă |
| 7. SEO / CI | Metadate publice, robots/sitemap, fără indexarea API; CI cu teste reale și audit dependențe | Build release, unit + integrare + browser, verificări fără date/secrete în artefacte | Verificat local: metadate/crawl rules, OpenAPI valid, dependențe blocate, CI pregătit; execuția GitHub urmează după push |

## Backlog după această livrare

- Preseturi pentru exporturile băncilor și reguli personale de clasificare pentru importul CSV deja implementat.
- Obiective de economisire cu contribuții, venituri și cashflow separat de cheltuieli.
- Reguli personale pentru categorisire și praguri, explicarea scorului și istoricul deciziilor.
- WebAuthn/passkeys și recuperare cont cu flux verificat; fără resetare prin email neverificat.
- Notificări opt-in, email verificat, rezumat săptămânal și remindere abonamente.
- Conturi bancare/portofele, transferuri și curs valutar explicit cu sursă și dată.
- Localizare română/engleză, fus orar și monedă implicite per cont.
- Export integral al contului și ștergere cont cu reautentificare, retenție și backup documentate.
- PWA instalabilă; cache doar pentru shell public, fără API financiar offline implicit.
- Reconciliere, rapoarte anuale, împărțirea cheltuielilor, atașamente private și scanare malware.
- Landing page publică, onboarding ghidat, tur interactiv și mod demonstrativ izolat de date personale.

Funcțiile de mai sus sunt opțiuni prioritizate pentru iterații ulterioare; nu sunt prezentate ca implementate.

## Import CSV cu verificare înainte de salvare

Etapă implementată: alegere fișier → mapare coloane/formate → previzualizare → confirmare.
Suportă delimitatori virgulă/punct și virgulă/tab, date explicite, zecimale locale și
selectarea semnului pentru cheltuieli; creditele nu devin automat cheltuieli. Totalurile
sunt separate pe monedă. Duplicate candidate din fișier și istoricul existent, cu
decizie explicită și reverificare în tranzacție. Confirmare/retry și anulare idempotente.

Istoric al ultimelor 20 de loturi, reluarea previzualizării după refresh, expirare la
15 minute, countdown și ștergere imediată la cerere. Anularea păstrează tranzacțiile
editate; triggerul SQLite protejează și modificările făcute cu un binar anterior după
rollback. Interfață verificată la 1440/390/320 px, tastatură și WCAG automat.

Verificări: 136 teste F#/SQLite, 48 HTTP existente + 27 HTTP pentru import, 141 browser
existente + 81 pentru import. Testele folosesc numai conturi, fișiere și baze temporare.
Contractul, limitele, retenția previzualizărilor și modelul de amenințări sunt descrise
în [CSV-IMPORT.md](CSV-IMPORT.md). CI include probele noi; execuția GitHub necesită push-ul operatorului.

Lansat pe VPS: `20261114T180953Z-e2b035e`. Artefactul self-contained instalat a trecut
din nou cele 75 probe HTTP pe baze temporare. Assets publice JS/CSS/OpenAPI comparate
cu sursa, `/api/imports` anonim 401/no-store, health public F#/C# 200. Schema și
triggerul verificate în baza activă fără conturi/loturi sintetice în producție.
Backupul extern post-migrare este verificat prin download/restaurare; monitorul operațional
este sănătos. Commiturile rămân locale, fără push sau execuție CI pe GitHub.

## Livrare verificată

- 98 teste unitare/SQLite și 45 verificări HTTP pe stare temporară.
- 114 verificări Chromium la 1440, 390 și 320 px, inclusiv scenarii de produs și verificări WCAG automate.
- Backupul producției a fost restaurat local și verificat fără suprascrierea bazei active.
- Release .NET 10 LTS cu assets izolate, rollback automat, nginx cu IP verificat și origine API protejată.
- CI GitHub este configurat în repo; nu este prezentat drept rulat pe GitHub înainte de push.

## Acțiuni operaționale rămase

1. Reinvestigare Git încheiată: nici istoricul local complet/reflogurile, nici mirrorul nou al referințelor publice nu conțin backupul menționat de mesajul `01a4ae8`. Diff-ul acelui commit nu șterge o bază. Afirmația inițială a fost corectată în audit; nu se blochează conturi și nu se face force-push fără un obiect expus identificat. CI verifică istoricul complet pentru DB și chei private. Referințele nepublicate/copiile terților rămân în afara verificării.
2. Backup extern criptat încheiat: remote-ul Drive criptat existent al VPS-ului, prefix separat Finance, proces dedicat, DB + chei, upload urmat de download și verificare restaurare; timer zilnic. Păstrarea independentă a configurației de decriptare rămâne responsabilitatea operatorului. Destinatarul extern pentru alerte/on-call rămâne de stabilit.
3. Încheiat: reguli dedicate F# și C# cu verificare TLS, SNI și Host explicite; ACME și celelalte reguli păstrate. Rollout prin replică temporară, rollback pregătit, cinci rute publice verificate; tunelul principal are patru conexiuni active.
4. Verificați legal scopul și retenția datelor; auditul tehnic nu confirmă incidente sau conformitate juridică.

## Continuare operațională verificată

- Istoric Git verificat independent și control preventiv CI; afirmația anterioară de expunere DB corectată după inspectarea obiectelor.
- TLS origine verificat pentru ambele aplicații, rollout prin replică și păstrarea celorlalte aplicații.
- Backup complet DB + chei trimis pe Drive criptat, descărcat și verificat; timer zilnic activ.
- Monitor local la cinci minute, TLS/freshness/job failures și incidente/rezolvări persistente; prima rulare sănătoasă. Destinatarul extern nu este configurat.
- 14 regresii Python: istoric șters, arhive malițioase, checksum/SQLite/chei, freshness și incidente, status invalid, HTTP real. Nu se folosesc date de producție în teste.
- Remediere suplimentară C#: headerul CF brut nu mai selectează bucketul de rate limiting; nginx normalizează IP-ul și elimină antetele brute, iar API acceptă un singur hop doar de la gateway-ul explicit. 45 teste C# și proba reală C# → F# trecute pe noua imagine înainte de publicare.
