# Operations and recovery

Live state: `/var/lib/finance-anomaly-detector/finance.db`, private owner `financeapp`.
`data/finance.db` is an old development copy, not the production database.
Keys: `/var/lib/finance-anomaly-detector/keys`. Keep these private and backed up separately
in encrypted storage; losing them signs out users, disclosing them permits forged sessions.

## Backup and restore

`finance-backup.timer` runs the tracked service daily. Inspect:

```sh
sudo systemctl status finance-backup.timer finance-backup.service
sudo journalctl -u finance-backup.service --since '2 days ago'
sudo -u financeapp scripts/backup_db.sh
```

Snapshots are checked with SQLite integrity/foreign-key checks, compressed and atomically
published; fourteen snapshots retained in `/var/backups/finance-anomaly-detector` (0700/0600).
A nonexistent source is an error. A backup only protects against local mistakes until an
**encrypted off-host copy** is configured. No external destination is configured by this repo.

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
Owner/on-call and alert transport remain unconfigured. Monitor failed backups, stale snapshots,
HTTP 5xx/429 bursts and health failures; logs by themselves do not provide notifications.
