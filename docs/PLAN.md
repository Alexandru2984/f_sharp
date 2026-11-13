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
| 7. SEO / CI | Metadate publice, robots/sitemap, fără indexarea API; CI cu teste reale și audit dependențe | Build release, unit + integrare + browser, verificări fără date/secrete în artefacte | Planificat |

## Backlog după această livrare

- Import cu preview și maparea coloanelor băncilor, deduplicare cu confirmare și anularea unui lot.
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
