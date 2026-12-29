# Finance Anomaly Detector

[![CI](https://github.com/Alexandru2984/f_sharp/actions/workflows/ci.yml/badge.svg)](https://github.com/Alexandru2984/f_sharp/actions/workflows/ci.yml)

Your bank statement, checked line by line. Import a CSV or type in what you spend, and
eight rules compare every charge with your own history and mark the ones that do not fit.
Live at [f.micutu.com](https://f.micutu.com), with a demo that needs no account.

![A sample statement with one charge marked](public/images/share.png)

Written in **F# (.NET 10 LTS)** with **Giraffe**, **Dapper** and **SQLite**. The frontend is
plain JavaScript modules, CSS and SVG, served by the same process. There is no build step
and nothing is loaded from other hosts.

## Features

### Checks

| Rule | What it marks, with the default limit |
|------|---------------|
| `CAT_OUTLIER` | 3 standard deviations above the category's average (3 times the average with 3 or 4 charges) |
| `MERCHANT_SPIKE` | more than 4 times the merchant's average |
| `SUB_HIKE` | a stable monthly charge more than 20% above its usual price |
| `DUPLICATE` | same merchant and amount within 10 minutes |
| `BURST` | 4 or more charges at one merchant within an hour |
| `NEW_MERCHANT` | a first charge above 5 times the typical charge |
| `CAT_CHANGE` | a known merchant in another category |
| `NIGHT` | paid between 01:00 and 04:59 |

Every account can move the limits, see at once how many charges they would mark, switch a
rule off, or stop it for one merchant. Dismissed findings are remembered per charge and rule,
and can be put back. Detection runs again in the background after every change.
The rules are explained for users at [`/how-it-works`](public/how-it-works.html).

### Money

- **Overview** with this month against the last one, a month-end estimate, upcoming bills, budgets and goals.
- **CSV import** for any bank: match the columns once, review every row, leave out duplicates, undo a whole
  import. Layouts are remembered per account. [Workflow and limits](docs/CSV-IMPORT.md).
- **Category rules** that file imported charges, and renaming or merging of categories.
- **Budgets** with the expected month-end per category and suggested limits; **savings goals** with a date.
- **Income and cashflow**, monthly and yearly reports, a page for every merchant.
- **Recurring bills** with estimated dates, also as an iCalendar file.
- **Several currencies**, never converted or added together.
- **C# Expense Tracker connection** with a personal read-only token. [Contract and setup](docs/CSHARP-INTEGRATION.md).

### Account

- Username and password, no email. Eight single-use recovery codes replace the email reset.
- Passkeys: sign-in with a fingerprint, face or PIN. A passkey can also confirm sensitive actions and replace a forgotten password.
- Two-step sign-in with any authenticator app, a list of open sessions and of security events.
- Full JSON export, erasing of all records and deletion of the account, without asking anybody.
- A private 24-hour demo that can be turned into an account.

### Interface

In English and Romanian: the browser decides at first, and the choice in Settings or on the sign-in page stays.

Works from 320 px up, in light and dark, with a keyboard (`N` adds an expense, `/` or `Ctrl K` searches, and
`12.50 lidl` in the search box is an expense) and with a screen reader. WCAG 2.2 AA rules are checked automatically
on every page and in both themes.

## Architecture

```
src/FinanceAnomalyDetector/
  Domain.fs, Validation.fs, Clock.fs   # records, input rules, the account's calendar
  Security.fs, Totp.fs                 # proxies, origins, attempt limits, RFC 6238
  Recurring.fs, Insights.fs, Stats.fs  # pure aggregations and forecasts
  AnomalyRules.fs, AnomalyEngine.fs    # pure rules; settings, memory of decisions, background runs
  CsvImport.fs, BankCsv.fs, ImportWorkflow.fs  # parsing; previews, duplicates, undo
  Storage.fs, Accounts.fs, Planning.fs # SQLite: records, sessions and codes, income, goals and rules
  Passkeys.fs                          # stored public keys; WebAuthn checks by ASP.NET Core
  Review.fs, Playground.fs             # overview and reports; the statement on the start page
  Http.fs, *Api.fs, Program.fs         # handlers, routes, middleware, configuration
tests/                                 # unit and database tests
scripts/                               # HTTP, abuse, load and browser suites; deployment
public/                                # pages, js/ modules, css/, images/, fonts/
```

Rules, reports, parsing and forecasts are pure functions over lists, so most tests need no database.
Data access is synchronous on purpose: SQLite runs on the calling thread either way. Work that holds a whole
history in memory goes through `HistoryGate`, which admits two accounts at a time.

In the browser, all markup is made by the escaping `html` template in `public/js/core.js`. It also puts the fixed text of a
template into the chosen language; text outside of markup is written as ``t`...` ``. English is the key, `public/js/ro.js` holds
the Romanian, and `npm run check` fails when a text of the interface or an answer of the server has no translation. The Content Security Policy
allows only scripts and styles from this host, nothing inline, and Trusted Types refuse any other way of creating markup.

## Running

Requires .NET SDK 10.0.4xx (see `global.json`), Python 3 for verification scripts, and Node 24 for browser checks.

```bash
dotnet run --project src/FinanceAnomalyDetector/FinanceAnomalyDetector.fsproj
# listens on http://localhost:5000
```

### Tests

```bash
dotnet restore --locked-mode
dotnet test -c Release
APP=src/FinanceAnomalyDetector/bin/Release/net10.0/FinanceAnomalyDetector.dll
for suite in http import feature limits security; do python3 "scripts/${suite}_smoke.py" $APP; done
npm ci --ignore-scripts
npm run check
npx playwright install chromium
node scripts/browser_smoke.cjs $APP
node scripts/browser_import_smoke.cjs $APP
```

Every suite starts its own server on a free loopback port with temporary state and made-up accounts, so they can run
at the same time and never touch a real database. `security_smoke.py` repeats the abuse cases found in the security
review. `npm run check` also compares the routes in `Program.fs` with `public/openapi.yaml`. The browser
suites leave screenshots in `.artifacts/`, which is ignored. After a visible change, `node scripts/render_images.cjs http://127.0.0.1:5000`
draws the screenshots, icons and share image again from a running local instance.

### Docker

```bash
docker build -t finance-anomaly-detector .
docker run -p 8080:8080 -v finance-data:/data finance-anomaly-detector
```

## Configuration

All settings come from environment variables (a `.env` file is honored, but
real environment variables win). See `.env.example`.

| Variable | Default | Purpose |
|----------|---------|---------|
| `APP_PORT` | `5000` | Kestrel port (localhost binding) |
| `ASPNETCORE_URLS` | – | overrides `APP_PORT`, e.g. in containers |
| `DB_PATH` | `data/finance.db` | SQLite database file |
| `PUBLIC_DIR` | `./public` | static frontend directory |
| `MAX_EXPENSES_PER_USER` | `50000` | expenses one account may hold; existing rows stay when it is lowered |
| `MAX_DATABASE_MB` | `4096` | size at which new records are refused; signing in, exporting and deleting keep working |
| `KEYS_DIR` | next to the database | keys that protect cookies, two-step secrets and connection tokens |
| `ALLOWED_ORIGINS` | the request's own host | exact origins allowed to change data; set it in production |
| `CSHARP_INTEGRATION_ENABLED` | `false` | connection to the C# Expense Tracker |
| `ADMIN_USERNAME` / `ADMIN_PASSWORD` | – | seed an admin account at startup (both required; nothing is seeded otherwise) |

The schema is created and migrated automatically at startup (WAL mode,
enforced foreign keys, covering indexes).

Limits that keep one account from affecting the others: the expense quota above,
500 budgets per account, 10 new accounts and 10 demos per hour from one network, and at most
two analytics requests or detection runs in memory at a time. A request that waits
more than 15 seconds gets HTTP 503 with `Retry-After`. Exports are streamed.

## API

The application uses its own HTTP API for everything. It is described at [`/docs`](public/docs.html) and, field by field,
in [`/openapi.yaml`](public/openapi.yaml).

## Production deployment

Production runs a dedicated `financeapp` user with systemd hardening and self-contained
.NET 10 releases in `/opt/finance-anomaly-detector/releases/`. `current` points to the active
release, including its immutable static assets. State and signing keys live separately in
`/var/lib/finance-anomaly-detector`; the old `data/finance.db` in the checkout is not live.

```bash
DOTNET_BIN=/path/to/dotnet-10 scripts/deploy.sh
```

The script validates the matching publish output in isolation, takes a verified backup,
activates the release and rolls back the binary/configuration on failed local probes.
It does not roll back or overwrite customer data. The applied unit/vhost templates are
in `ops/`; see [operations and recovery](docs/OPERATIONS.md).

Daily verified snapshots use `finance-backup.timer`; private archives in
`/var/backups/finance-anomaly-detector`, retention 14. The backup validates SQLite integrity
and foreign keys, refuses a missing source and publishes archives atomically.

Security controls: exact-origin checks on every change, sessions stored on the server and revocable one by one, bcrypt,
passkeys that require user verification, two-step sign-in with replay protection, attempt limits per account and per address, tenant-scoped SQL, a strict
Content Security Policy with Trusted Types, neutralised CSV formulas, bounded uploads and memory, a storage ceiling, a
dedicated system user with a system call filter, and root-owned release files. New passwords need 12 characters, at most
72 UTF-8 bytes, and may not be a common one.

The [first audit](docs/AUDIT-2026-11-14.md) and the [plan](docs/PLAN.md) record findings, evidence and limits; off-host
recovery is described in [operations](docs/OPERATIONS.md). Open operational work: an outside address for alerts, and
keeping the backup decryption credentials away from this server. This project has had no external penetration test.
