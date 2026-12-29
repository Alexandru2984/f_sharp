# Reviewed CSV imports

The Add Data workflow supports UTF-8 CSV files up to 5 MiB, 10,000 data records,
32 columns and 2,048 characters per field. Comma, semicolon and tab separators
are detected or selected explicitly. Date and amount formats are explicit; arbitrary
column names and order can be mapped. Currency/category defaults apply to empty or
unmapped optional fields. ISO timestamps from Finance exports retain their time.

An account holds at most `MAX_EXPENSES_PER_USER` expenses (50,000 by default). An
import that does not fit is refused as a whole with HTTP 409 and stays available as
a preview; nothing is truncated. Accounts already above a lowered limit keep every
row and can still view, edit, export and delete them.

Choose whether positive or negative values represent expenses. Zero and the opposite
direction are ignored; credit/income rows are never silently converted to expenses.
Grouping must be well formed; decimal comma/dot, grouped spaces, up to eight fractional
digits and bounded positive expense amounts are supported. Scientific notation and
ambiguous grouping are rejected. The original direct CSV API remains compatible but
does not provide this review/undo workflow.

## API and lifecycle

- POST `/api/imports/inspect`: multipart `file`, optional `delimiter` (`auto`, `,`, `;`, tab).
  Returns headers, five bounded sample records, delimiter and total count. Writes no data.
- POST `/api/imports/preview`: multipart `file` and JSON `options`. `columns` contains
  zero-based date/amount/currency/category/merchant/description indices; `-1` means an
  optional column is unmapped. Date and amount are required and indices cannot repeat.
  Options also require delimiter, dateFormat (`iso`, `dd/MM/yyyy`, `MM/dd/yyyy`, `dd.MM.yyyy`),
  decimalSeparator, expenseSign (`positive`/`negative`), defaultCurrency and defaultCategory.
- GET `/api/imports/{id}`: re-open an owned, unexpired preview. Returns the first 100
  record assessments and totals for the entire file, separately per currency.
- The chosen columns and formats are remembered per account for files with the same headers, and offered at the next import.
- POST `/api/imports/{id}/commit`: JSON `{ "skipDuplicates": true }`. Skip is required
  explicitly. The entire valid selection is committed atomically; an identical retry
  returns its receipt and never inserts it again. Invalid/ignored records are not imported.
- POST `/api/imports/{id}/undo`: removes only untouched expenses from the owned batch,
  plus their anomalies, atomically. Edited transactions are preserved, including an edit
  later changed back. Repeated undo returns the stored receipt. Manual expenses and other
  batches remain unaffected. An undone batch cannot be committed again.
- GET `/api/imports`: the latest 20 owned batch receipts/current preview.
- DELETE `/api/imports/{id}`: immediately discards only an owned pending preview and
  its staging rows. It cannot remove a committed batch or actual expenses.

Duplicate candidates match calendar day, exact decimal amount, currency, merchant
(case insensitive) and description. Category is excluded. Same-day/time-different
legitimate charges can match, so the UI allows an explicit decision to keep duplicates.
Matching includes existing expenses and earlier records in the file; it is repeated inside
the commit transaction to account for expenses added since review. Currency totals are
never added together. Uploaded records do not touch the read-only C# subscription plans.

## Data and trust boundaries

All routes require an authenticated session; writes require the existing exact-origin CSRF
guard. All responses are no-store/noindex. Invalid cross-account IDs return 404. Options,
text and indices are validated on the server. Parser exceptions suppress raw CSV content.
Sensitive payloads are not logged and raw uploads are not saved as application files.
Normalized preview records and generic row errors are temporarily stored in private SQLite.
One preview per user, 15-minute expiry, a one-minute cleanup worker and a 100,000-row global
staging quota bound retained data. Two simultaneous preview/commit operations and the
existing per-user heavy-route limit bound CPU/memory pressure. Backups can retain a copy
of temporary records according to their separate retention; expiry is not backup erasure.

The main risks are wrong financial interpretation, accidental repeated imports, cross-account
access and deletion of subsequently edited data. Explicit formats, atomic/idempotent
transitions, scoped SQL and the edit marker address these risks. A preview is not a bank
connection and does not verify the authenticity of a statement. Batch receipts remain
with the account; staging rows are deleted after commit/expiry. Any future expense-writing
path must clear `ImportUnedited` when changing an existing expense.

Verification: 136 F#/SQLite tests; 48 baseline HTTP checks and 27 additional real multipart
HTTP checks on disposable state. Includes concurrent commit, replay, deduplication against
newly inserted expenses, expiry cleanup, foreign-account/CSRF rejection and undo after edits.
The browser workflow adds file mapping, duplicate selection, refresh/resume, expiry,
escaped source text and accessible confirmation at 1440, 390 and 320 px.
The database also marks edits through a trigger, so an older rollback binary cannot
leave a changed imported expense eligible for deletion by a later undo.
Legacy null descriptions are treated as empty and currency code casing is normalized
for candidate matching, without changing the original recorded expense.
