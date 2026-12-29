# Operations and recovery

Live state: `/var/lib/finance-anomaly-detector/finance.db`, private owner `financeapp`.
`data/finance.db` is an old development copy, not the production database.
Keys: `/var/lib/finance-anomaly-detector/keys`. Keep these private and backed up separately
in encrypted storage; losing them signs out users, disclosing them permits forged sessions.

## Backup and restore

`finance-backup.timer` runs the tracked service daily. The executable copy is installed
root-owned in `/usr/local/libexec/finance-backup.sh`; the service never executes a script
from the writable checkout. Deploys refresh that copy explicitly. Inspect:

```sh
sudo systemctl status finance-backup.timer finance-backup.service
sudo journalctl -u finance-backup.service --since '2 days ago'
sudo -u financeapp scripts/backup_db.sh
```

Snapshots are checked with SQLite integrity/foreign-key checks, compressed and atomically
published; fourteen snapshots retained in `/var/backups/finance-anomaly-detector` (0700/0600).
A nonexistent source is an error. SQLite may need to create WAL/SHM sidecars even with a
read-only connection when a cleanly closed WAL database has no sidecars. The backup unit
therefore permits writing the state directory while mounting the main DB and key ring
read-only; this cold-WAL case was tested in a disposable systemd sandbox.
Encrypted off-host recovery is configured below. The database-only daily snapshots remain
useful for small local rollbacks; they are not the complete disaster recovery package.

## Encrypted off-host disaster recovery

`finance-offsite.timer` runs daily at 04:05 with up to ten minutes of jitter. Its
dependencies take a fresh verified SQLite snapshot and bundle it with the DataProtection
key ring. The local-only staging service runs without network access. The upload service
uses the dedicated `finance-offsite` UID, cannot read live application state, and receives
only frozen, root-owned bundles plus a private systemd credential. Runners are installed
root-owned under `/usr/local/libexec/finance-ops`; no scheduled root code runs from Git.

The destination is the VPS's existing encrypted Google Drive remote, in the separate prefix
`gdrive-vps-crypt:apps/f.micutu.com`. Only the Drive and crypt sections are copied to
`/etc/finance-anomaly-detector/offsite-rclone.conf` (root 0600); unrelated R2 credentials
are excluded. Crypt encrypts file contents and names before upload. The Drive credential
itself has existing account-level permissions, not a provider-enforced Finance-only scope;
the worker sandbox and fixed destination constrain normal execution, but credential theft
could affect other data accessible to that Drive credential.

Success requires download of the remote file, byte-level SHA-256 agreement, bounded safe
archive validation, SQLite integrity/foreign keys and validation of every key file/hash.
There is no `tar.extractall`, symlink following or arbitrary archive path extraction.
Failures do not replace the last verified timestamp with a false success. Current status:

```sh
sudo systemctl status finance-offsite.timer finance-offsite.service
sudo cat /var/lib/finance-offsite/status.json
sudo systemctl start finance-offsite.service
```

Fourteen complete local recovery bundles are retained in `/var/backups/finance-recovery`
(root:finance-offsite 0750, files 0640). Remote uploads use unique names and `--immutable`;
there is no remote deletion or sync. Review remote retention as usage grows. The first
production bundle was uploaded, downloaded and verified on 2026-11-14; it contained the
database and two matching key files. Temporary restore files are private and removed.

Installation/update (no automatic transfer or application restart):

```sh
sudo python3 scripts/install_recovery_ops.py
sudo systemctl start finance-offsite.service
sudo systemctl enable --now finance-offsite.timer
```

For total VPS loss, recover the existing rclone Drive+crypt configuration from a separate
private operator copy/password manager. **The encrypted remote is not recoverable without
its crypt passwords and Drive access.** Do not upload that decryption configuration into
the same backup or commit it. Keeping an operator-controlled copy away from this VPS is
an operator custody step; automation cannot prove that an independent copy exists.

On a replacement host, download the chosen bundle with that config to a new 0700 working
directory, verify it using `python3 scripts/recovery_archive.py --verify /private/bundle.tar.gz`,
then restore only `finance.db` and the validated `keys/key-UUID.xml` members into private
staging paths. Apply the stop/preserve/restore procedure above, and set financeapp ownership
with 0600 files and a 0700 key directory. Recreate nonsecret service settings separately.
Never overwrite live state as part of a verification drill. For existing connections, the
original key ring is required to decrypt their saved C# tokens.

References: [rclone crypt](https://rclone.org/crypt/),
[download-based checking](https://rclone.org/commands/rclone_check/).

For a restore drill, decompress an archive into a NEW private temporary directory, run
`sqlite3 /temporary/restore.db 'PRAGMA integrity_check; PRAGMA foreign_key_check;'`, then
compare table counts. Never run tests on the live DB. Drill performed 2026-11-14 locally.

For an actual restore: stop only `finance-anomaly-detector`, preserve current DB + WAL + SHM,
restore the verified snapshot with owner financeapp and mode 0600, move the old WAL/SHM
along with the old DB, restart, check `/health`, authentication and tenant isolation.
A binary rollback must preserve the latest DB: schema migrations are additive unless noted.

## Incident response

1. Restrict ingress for this vhost if active exploitation is established; preserve nginx and
   service logs privately, timestamps in UTC. Do not print credentials or financial records.
2. Identify affected accounts, entry point, exposed backup/keys, and the time range. A deleted
   Git file can still exist in history, remotes and clones.
3. Rotate session stamps for affected users; if signing keys leaked, replace the key ring and
   revoke all sessions. If password hashes leaked, coordinate password resets for affected users.
4. Patch in isolation, run security/integration tests, take a verified snapshot, deploy and
   verify the public endpoint. Restore service restrictions once checks pass.
5. The operator assesses notification duties with legal advice and sends any communications.
   Template: incident time; affected information; containment; recommended user action;
   contact and next update. Do not state unverified scope or claim no exposure without evidence.

Local tabletop: wrong-backup scenario → detect source mismatch → verified live snapshot →
restore to isolated temporary DB → compare counts → no production data overwritten.
`finance-operations-health.timer` now checks every five minutes: local/public health of both
apps, local certificate validation/expiry (14-day warning), backup job failures, disabled
backup timers and local/offsite snapshot freshness (36-hour maximum). Offsite health also
requires successful download and restore verification. The monitor records current status
in `/var/lib/finance-operations/status.json` and incident/resolution transitions in bounded
`incidents.jsonl` files, private to root. A failed probe exits nonzero, making its systemd
unit visibly failed; identical failures do not append repeated incident records.

```sh
sudo systemctl status finance-operations-health.timer finance-operations-health.service
sudo cat /var/lib/finance-operations/status.json
sudo systemctl start finance-operations-health.service
```

Detection target: five minutes plus probe time while the VPS/timer is operational. A failed
VPS cannot monitor itself; an independent external monitor is still needed for that case.
Owner/on-call and external alert transport remain unconfigured. No messages are sent without
a designated recipient/channel. The status explicitly reports `external_alerting_enabled=false`;
persistent local detection is not presented as delivered email/Telegram notification.
Real disposable HTTP 200/302/401/503 checks and incident/recovery state transitions are tested.
HTTP 5xx/429 burst analysis is not implemented by these liveness probes.

## Immutable releases and rollback

Production runs a self-contained .NET 10 executable under
`/opt/finance-anomaly-detector/current`, a symlink to a root-owned release directory.
The release contains its own `public/`; editing this checkout no longer changes the live UI.
The state directory and encryption key ring remain separate and keep their dedicated owner.

```sh
DOTNET_BIN=/path/to/dotnet-10 scripts/deploy.sh
```

The deploy script publishes into `.artifacts/`, runs isolated HTTP checks on that exact
binary, takes a verified live backup, installs a root-owned release, atomically switches
the symlink and restarts only this application. Failed local health/asset probes restore
the previous unit, environment and release link automatically. Check the external domain
separately (Cloudflare bot rules may treat automated clients differently).

For an operator-requested rollback, switch `current` to the previous retained release and
restart `finance-anomaly-detector`. Keep the live DB when switching between the new .NET 10
releases with the same schema. The currency-aware budget migration rebuilds the old Budgets
table and associates each legacy limit with the account's dominant currency (USD if empty).
An old binary without currency-aware budgets is not a supported full rollback target after
this migration. Such a rollback needs a reviewed compatibility migration or a database
restore after assessing transactions recorded since the snapshot. Never restore data automatically.

The reviewed CSV release adds only ImportBatches/ImportRows, two Expenses columns and
the MarkImportedExpenseEdited trigger. Rolling back to the preceding .NET 10/C# bridge
release can keep this additive schema. Do not remove the trigger: it clears the undo
eligibility marker for expense edits made by either binary. Pending previews still expire
by their stored timestamps; cleanup resumes when the newer worker is running. Rollback
does not undo committed CSV expenses. Batch undo is a separate, authenticated user action
that preserves edited rows, not an automatic deployment rollback.

The release with two-step sign-in and planning only adds tables and columns. The same database was run in turn by
the release of 2026-12-28, the new one and the older one again: sign-in, expenses, budgets, detection and imports kept
working and the integrity check passed. Two things to know:

- Sessions are now stored on the server, so everybody signs in once more after the update.
- The older release does not know the second step. While it is active after a rollback, a password alone is enough,
  also for accounts that turned two-step sign-in on.

The unit filters system calls (`@system-service` without `@privileged`). The .NET runtime needs `@resources`; without it
the process stops with `Failed to create CoreCLR`. Memory peaked at 77 MB with four visitors walking through every page
at once under the limits of this unit.

`ops/nginx-finance.conf` records the applied TLS vhost; `finance_nginx.conf` remains a
portable example. Per-client rate limits use the verified remote address, and nginx
replaces X-Forwarded-For. Changing a limit-zone key requires a NEW zone name for a graceful
reload; `nginx -t` alone does not catch a shared-memory key mismatch in the running master.
Verify effective headers after reload, not just the signal command's exit status.

The shared Cloudflare Tunnel now has dedicated ingress rules for `f.micutu.com` and
`expenses.micutu.com`, with the matching `originServerName`, fixed Host header and
`noTLSVerify=false`. The ACME rule still takes precedence; unrelated apps retain their
existing configuration. `ops/cloudflared-finance-ingress.yml` records only our fragment.
`scripts/harden_tunnel.py` performs a one-time guarded rollout (root, python3-yaml):
validates the candidate, verifies origin certificates, starts a temporary replica with
four ready connections, restarts the main tunnel and checks five public routes before
removing the replica. On activation failure it restores the original configuration.
Private originals are under `/var/backups/finance-operations/`; never add them to Git.
Rollout verified 2026-11-14: both Finance health endpoints 200; PCEP, PCEP runner and
PriceMatch retained their prior public status; main tunnel four connections, no replica left.
Future Finance certificate failures must be fixed at the certificate/SNI layer; do not
disable verification to conceal a renewal failure.
Loopback is explicitly trusted in nginx for cloudflared; an untrusted process on this VPS
can therefore spoof proxy metadata. Separate OS users prevent reading Finance state, but
loopback trust is still a host-level boundary, not cryptographic proof of the proxy.
