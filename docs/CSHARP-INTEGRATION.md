# Integrare Expense Tracker C# → Finance F#

## Scop acceptat

Abonamentele planificate în `expenseTracker_cs` alimentează prognoze și alerte în F#.
Nu se creează cheltuieli efective, nu se sincronizează modificări înapoi în C# și nu se
unifică automat conturi după username/email. Utilizatorul confirmă legătura printr-un
token personal creat în contul C# și introdus în sesiunea sa F#.

## Contract și limite de încredere

- Endpoint C# dedicat, doar GET, cu token aleatoriu cu prefix `fin_`. Tokenul nu permite
  login, modificări sau citirea datelor altui cont; hash SHA-256 în C#, expirare și revocare.
- Tokenurile de integrare folosesc infrastructura existentă de revocare (`RefreshTokens`),
  cu namespace distinct în hash (`finance:`). Endpointul normal de refresh nu poate
  accepta astfel de tokenuri. Logout global și resetarea parolei le revocă și pe acestea.
- F# stochează tokenul protejat cu ASP.NET DataProtection, cu scop criptografic legat de UserId, exclusiv pe userul autentificat.
  API-ul nu îl returnează; nu apare în URL, loguri, localStorage sau pagini HTML.
- Destinație fixă `https://expenses.micutu.com/api/integrations/finance/subscriptions`;
  conexiune pe loopback către nginx, TLS verificat pentru domeniul C#, fără redirecturi,
  cookies, proxy de mediu sau URL ales de utilizator. Protecție SSRF și fără extinderea
  accesului de rețea al serviciului F#.
- Snapshot limitat ca număr și bytes, maximum două conexiuni upstream simultane, timeout inclusiv la așteptare, anulare, validare strictă a sumelor,
  monedelor, identificatorilor și calendarelor. Înlocuire atomică doar după validarea
  întregului snapshot. Eșecul de sincronizare păstrează datele anterioare cu status vizibil.
- Sincronizare la cerere, cu cooldown/rate limiting. Fără transfer automat de date din
  conturile existente; niciun token real nu este generat sau legat de operator în teste.

## Comportament financiar

Sumele rămân separate pe valută. Costul anual este împărțit la 12 numai în echivalentul
lunar; o scadență anuală intră în cashflow cu suma întreagă. Datele lunare/anuale sunt
calculate pornind de la data originală, inclusiv sfârșit de lună și ani bisecți.
Abonamentele inactive nu intră în totaluri. Prognoza pe baza cheltuielilor și obligațiile
planificate sunt explicate separat, fără adunarea oarbă a două estimări care s-ar suprapune.
Alertele de integrare sunt separate de constatările motorului pe tranzacții efective.

## Etape și acceptare

1. Contract + model de amenințări (acest document), commit separat.
2. C#: emitere/listare/revocare tokenuri, export dedicat și UI de conectare; teste
   de autentificare, scope, expirare și izolare între utilizatori; commit separat.
3. F#: conexiune criptată, sincronizare atomică, calcule și alerte, pagină de integrare;
   teste de import invalid, erori upstream, idempotentă și separare financiară; commit separat.
4. Verificare HTTP/browser pe instanțe izolate, backup, deploy al celor două aplicații,
   verificare anonimă publică și documentație de operare; commit separat.

## Riscuri și recuperare

Un token furat expune doar snapshotul abonamentelor contului care l-a emis, până la
expirare/revocare. Nu schimbă schema sau sesiunea altui cont. Tokenurile nu sunt chei
administrative. Deconectarea F# șterge legătura și datele sincronizate; revocarea din C#
blochează sincronizările următoare, iar snapshotul vechi este marcat ca nesincronizat.
Modificările în C# se limitează la integrare și actualizările de runtime necesare unei
lansări susținute. Nu se includ backupuri `.env` sau alte fișiere preexistente necomise.

## Verificare efectuată

- C#: 35 teste, NuGet/npm fără advisories cunoscute în sursele consultate; .NET 10 și build Vite 8.
- F#: 112 teste unitare/SQLite, 48 verificări HTTP și 141 verificări Chromium/WCAG la 1440/390/320 px.
- `scripts/verify_csharp_integration.py`: PostgreSQL nou, API C# real, TLS nginx cu CA efemeră,
  server F# real, conturi fictive, creare token, import, prognoză, scumpire, plată efectivă
  explicită, revocare, păstrarea sesiunii F#, izolare pe user și deconectare. Totul într-o
  rețea separată; fără secrete/date/certificate de producție, fără schimbarea trust store-ului.
- Snapshotul are maximum 5000 înregistrări / 4 MiB. Cost și isActive sunt câmpuri JSON
  obligatorii, evitând transformarea implicită a unor câmpuri lipsă în valori zero/false.
- O scădere ulterioară de preț curăță o alertă de scumpire care nu mai reflectă prețul curent.

Testul complet se poate repeta cu sudo, o imagine C# locală și imaginea PostgreSQL locală:

```sh
sudo python3 scripts/verify_csharp_integration.py --csharp-image IMAGINE_API --postgres-image IMAGINE_PG
```

Conectarea conturilor reale rămâne o acțiune explicită a utilizatorului în interfețe.
Niciun token personal real nu a fost creat sau copiat prin conversație.
