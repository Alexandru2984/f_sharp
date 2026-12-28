# Finance Anomaly Detector

[![CI](https://github.com/Alexandru2984/f_sharp/actions/workflows/ci.yml/badge.svg)](https://github.com/Alexandru2984/f_sharp/actions/workflows/ci.yml)

A multi-tenant personal finance API and dashboard written in **F# (.NET 10 LTS)** with
**Giraffe**, **Dapper** and **SQLite**. It tracks expenses and budgets, and runs a
rule-based anomaly engine that flags suspicious spending: statistical outliers,
duplicate charges, subscription price hikes, merchant category switches and
late-night transactions. The frontend is a dependency-free vanilla JS SPA
(Chart.js vendored locally) served by the same process.

## Features

- **Anomaly engine v2** — six detection rules with stable rule codes:
  | Rule | What it flags |
  |------|---------------|
  | `CAT_OUTLIER` | z-score ≥ 3 vs. the category history (3x-average fallback on small samples) |
  | `MERCHANT_SPIKE` | amount over 4x the merchant's average |
  | `CAT_CHANGE` | merchant showing up in an unusual category |
  | `DUPLICATE` | same merchant + amount within 10 minutes |
  | `SUB_HIKE` | a stable recurring charge suddenly 20%+ more expensive |
  | `NIGHT` | transactions between 1 AM and 4 AM |

  Dismissed anomalies are remembered per `(expense, rule)` pair and never
  resurrected by later runs. Detection re-runs automatically in the
  background after every data change, and the engine is near-linear:
  a 10,000-expense run takes ~1.5s end to end.
- **C# Expense Tracker integration** — link a personal read-only token to import subscription plans, upcoming payments and price alerts. Encrypted credentials, revocation, atomic refresh and per-user isolation; planned payments never create actual expenses. [Contract and setup](docs/CSHARP-INTEGRATION.md).
- **Spending insights** — current-month forecast, daily average, same-period comparison, no-spend days, weekday breakdown and an interactive monthly-target planner. Forecasts use UTC calendar days through today and exclude future entries.
- **Responsive workspace** — desktop and mobile navigation, light/dark themes, keyboard-accessible dialogs, mobile table cards and browser-tested layouts down to 320 px.
- **Reviewed bank CSV imports** — map arbitrary columns, choose decimal/date formats and debit direction, preview duplicate candidates and currency-separated totals, resume after refresh and undo a batch while preserving edited expenses. [Workflow and limits](docs/CSV-IMPORT.md).
- **Recurring charge detection** — subscriptions/rent/utilities identified by
  amount stability across 3+ distinct months, separated by currency, with estimated next-payment dates and annualized commitments.
- **Multi-currency** — money aggregates never mix currencies; every stats
  endpoint takes `?currency=` (defaulting to the most used one) and the UI
  offers a selector when more than one currency exists.
- **Monthly reports** — per-category shares, top merchants, month-over-month
  change, anomaly counts.
- **One-click demo data** — empty accounts can seed a realistic five-month
  dataset that exercises every detection rule.
- **Budgets** — per-category, per-currency monthly limits with live progress; categories can be created before recording expenses.
- **Expense management** — paginated + filtered listing (search, category,
  date range, amount range, currency and sort order), editing and copying entries, CSV import (10k rows / 5 MB cap, transactional)
  and filtered RFC 4180 CSV export plus a downloadable import template.
- **Multi-tenant auth** — cookie sessions, BCrypt password hashing, per-IP
  rate limiting on auth endpoints, strict CSP, per-user data isolation
  enforced in every query.

## Architecture

```
src/FinanceAnomalyDetector/
  Domain.fs        # records shared across layers
  Validation.fs    # pure input validation
  Recurring.fs     # pure recurring-charge detection
  Storage.fs       # SQLite via Dapper (WAL, FKs, indexes, migrations)
  AnomalyRules.fs  # pure detection rules
  AnomalyEngine.fs # orchestration + resolution memory
  CsvImport.fs     # pure CSV parsing
  BankCsv.fs       # mapped bank CSV formats and strict numeric/date parsing
  ImportWorkflow.fs # private previews, atomic duplicate decisions and safe batch undo
  Stats.fs         # pure aggregations + storage-backed wrappers
  Insights.fs      # pure forecasts and recurring commitment summaries
  Program.fs       # Giraffe routes, middleware, config
tests/             # xUnit unit and database regression suite
public/            # vanilla JS SPA
```

The core follows *functional core, imperative shell*: rules, stats, CSV
parsing and recurring detection are pure functions over in-memory data —
that's what makes the test suite fast and DB-free for most of its surface.

Data access is deliberately synchronous: SQLite executes on the calling
thread either way, so async wrappers would only add overhead here. Swapping
SQLite for a networked DB would be the moment to revisit that.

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
python3 scripts/http_smoke.py src/FinanceAnomalyDetector/bin/Release/net10.0/FinanceAnomalyDetector.dll
npm ci --ignore-scripts
npm run check
npx playwright install chromium
node scripts/browser_smoke.cjs src/FinanceAnomalyDetector/bin/Release/net10.0/FinanceAnomalyDetector.dll
```

HTTP/browser checks start their own loopback server with temporary state and fake accounts;
they never connect to the production DB. Screenshots use demo data only and are ignored in
`.artifacts/`. The CI workflow uses pinned action commits, locked dependencies, dependency
audits, OpenAPI validation, WCAG checks and a smoke test of the self-contained publish output.
The GitHub workflow must run after these commits are pushed; local validation is separate.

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
| `ADMIN_USERNAME` / `ADMIN_PASSWORD` | – | seed an admin account at startup (both required; nothing is seeded otherwise) |

The schema is created and migrated automatically at startup (WAL mode,
enforced foreign keys, covering indexes).

Limits that keep one account from affecting the others: the expense quota above,
500 budgets per account, 10 registrations per hour from one network, and at most
two analytics requests or detection runs in memory at a time. A request that waits
more than 15 seconds gets HTTP 503 with `Retry-After`. Exports are streamed.

## API

Full endpoint documentation lives at [`/docs`](public/docs.html) on the
running app, with an OpenAPI 3 spec at [`/openapi.yaml`](public/openapi.yaml).
Summary:

| Method | Endpoint | Description |
|--------|----------|-------------|
| POST | `/api/register`, `/api/login`, `/api/logout` | cookie auth (rate limited) |
| GET | `/api/me` | current user |
| GET | `/api/expenses` | paginated list; `page`, `pageSize`, `category`, `search`, `from`, `to`, `currency`, `minAmount`, `maxAmount`, `sort` |
| POST | `/api/expenses` | create expense |
| PUT / DELETE | `/api/expenses/{id}` | update / delete (cascades anomalies) |
| POST | `/api/expenses/import-csv` | bulk import |
| GET/POST/DELETE | `/api/imports` and subroutes | reviewed CSV upload, previews, history, commit and safe undo |
| GET | `/api/expenses/export` | CSV download |
| GET | `/api/anomalies` | open anomalies |
| POST | `/api/anomalies/run` | run the detection engine |
| PATCH | `/api/anomalies/{id}/resolve` | dismiss an anomaly |
| GET | `/api/recurring` | currency-aware recurring patterns and next expected payment |
| GET | `/api/insights` | current-month forecast, daily/weekday totals and active recurring commitments |
| GET | `/api/currencies` | per-currency counts and totals |
| GET | `/api/stats`, `/api/categories`, `/api/trends` | dashboard aggregates (`?currency=`) |
| GET | `/api/reports/monthly?month=yyyy-MM` | monthly report (`?currency=`) |
| POST | `/api/demo-data` | seed sample data (empty accounts only) |
| GET / POST | `/api/budgets` | list / upsert budgets |
| DELETE | `/api/budgets/{category}` | remove a budget |
| POST | `/api/account/change-password` | change password; revoke other sessions |
| POST | `/api/account/revoke-sessions` | sign out every device |
| GET | `/health` | liveness probe |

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

Security controls include exact-origin CSRF checks, revocable cookie session versions,
BCrypt with bounded inputs, tenant-scoped SQL, no-store API responses, CSP, CSV formula
neutralization, body/upload limits, rate limits using verified proxy addresses, dedicated
OS identity and root-owned release files. New passwords require 12 characters and may not
exceed 72 UTF-8 bytes. Existing bounded legacy passwords can still sign in.

The [audit](docs/AUDIT-2026-11-14.md) documents findings, evidence and limitations.
The [delivery plan and backlog](docs/PLAN.md) separates shipped work from future ideas.
Encrypted off-host recovery now uses the VPS's existing crypt remote, with download and
restore verification; see [recovery operations](docs/OPERATIONS.md). Remaining operational
work includes an external alert destination/on-call and independent custody of the backup
decryption credentials. Dedicated F#/C# tunnel rules now verify their origin certificates.
The audit corrects the earlier claim about a database in Git: no database/key blob was found
in the complete local history or a fresh mirror of published refs; other clones/caches
were not inspected. This repo does not claim a completed external penetration test.
