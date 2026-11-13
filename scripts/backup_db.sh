#!/usr/bin/env bash
# Consistent, verified snapshots of the LIVE SQLite database. Never creates a source DB.
set -euo pipefail
umask 077
exec python3 - "$@" <<'PY'
import fcntl
import gzip
import os
from pathlib import Path
import re
import shutil
import sqlite3
import sys
import tempfile
from datetime import datetime, timezone

source = Path(sys.argv[1] if len(sys.argv) > 1 else '/var/lib/finance-anomaly-detector/finance.db').resolve(strict=True)
target = Path(sys.argv[2] if len(sys.argv) > 2 else '/var/backups/finance-anomaly-detector')
keep = int(sys.argv[3]) if len(sys.argv) > 3 else 14
if not 1 <= keep <= 3650:
    raise SystemExit('Retention must be between 1 and 3650 snapshots')
if not source.is_file():
    raise SystemExit('Source must be an existing database file')
target.mkdir(parents=True, exist_ok=True, mode=0o700)
os.chmod(target, 0o700)
with (target / '.backup.lock').open('a') as lock:
    fcntl.flock(lock, fcntl.LOCK_EX)
    stamp = datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')
    archive = target / f'finance_{stamp}.db.gz'
    with tempfile.TemporaryDirectory(prefix='.snapshot-', dir=target) as temp:
        snapshot = Path(temp) / 'snapshot.db'
        with sqlite3.connect(source.as_uri() + '?mode=ro', uri=True, timeout=30) as live:
            with sqlite3.connect(snapshot) as dest:
                live.backup(dest, pages=256, sleep=0.1)
                if dest.execute('PRAGMA integrity_check').fetchall() != [('ok',)]:
                    raise SystemExit('Snapshot integrity check failed')
                if dest.execute('PRAGMA foreign_key_check').fetchone():
                    raise SystemExit('Snapshot foreign key check failed')
        packed = Path(temp) / 'snapshot.db.gz'
        with snapshot.open('rb') as src, gzip.open(packed, 'wb') as dst:
            shutil.copyfileobj(src, dst)
        os.chmod(packed, 0o600)
        with packed.open('rb') as saved:
            os.fsync(saved.fileno())
        os.replace(packed, archive)
        directory_fd = os.open(target, os.O_RDONLY | os.O_DIRECTORY)
        try:
            os.fsync(directory_fd)
        finally:
            os.close(directory_fd)
    # Only files created by this script are eligible for deletion.
    snapshots = sorted((p for p in target.iterdir() if p.is_file() and re.fullmatch(r'finance_\d{8}T\d{12}Z\.db\.gz', p.name)), reverse=True)
    for old in snapshots[keep:]:
        old.unlink()
    print(f'Verified backup: {archive.name}; retained {min(len(snapshots), keep)} snapshots')
PY
