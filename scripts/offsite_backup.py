#!/usr/bin/env python3
"""Upload only Finance recovery bundles to the VPS's existing encrypted remote."""
import configparser
from datetime import datetime, timezone
import fcntl
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

from recovery_archive import ARCHIVE_NAME, PACKED_LIMIT, digest, open_regular, verify_archive

REMOTE = 'gdrive-vps-crypt:apps/f.micutu.com'
STATE = Path('/var/lib/finance-offsite')
SOURCE = Path('/var/backups/finance-recovery')


def save_status(value):
    old = {}
    try:
        old = json.loads((STATE / 'status.json').read_text())
    except (OSError, ValueError):
        pass
    now = datetime.now(timezone.utc).isoformat()
    value.update(version=1, checked_at=now,
                 last_verified_at=now if value['status'] == 'ok' else old.get('last_verified_at'))
    tmp = STATE / '.status-next.json'
    with tmp.open('w') as stream:
        json.dump(value, stream)
        stream.flush()
        os.fsync(stream.fileno())
    tmp.replace(STATE / 'status.json')


def main():
    os.umask(0o077)
    STATE.mkdir(mode=0o700, exist_ok=True)
    phase = 'credentials'
    with (STATE / '.lock').open('a') as lock:
        fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        try:
            seed = Path(os.environ['CREDENTIALS_DIRECTORY']) / 'rclone.conf'
            config = configparser.RawConfigParser()
            config.read(seed)
            if config.get('gdrive-vps-crypt', 'type') != 'crypt' or config.get('gdrive-vps-crypt', 'remote') != 'gdrive:VPS-Backups-Encrypted':
                raise ValueError('Expected the existing encrypted VPS backup remote')
            fingerprint = hashlib.sha256(seed.read_bytes()).hexdigest()
            active, marker = STATE / 'rclone.conf', STATE / 'credential.sha256'
            if not active.exists() or not marker.exists() or marker.read_text() != fingerprint:
                shutil.copyfile(seed, active)
                os.chmod(active, 0o600)
                marker.write_text(fingerprint)
            log = STATE / 'rclone.log'
            log.write_text('')

            def remote(*args):
                with log.open('ab') as errors:
                    result = subprocess.run(['/usr/bin/rclone', '--config', str(active),
                        '--cache-dir', str(STATE / 'cache'), '--log-file', str(log), '--log-level', 'ERROR',
                        '--contimeout', '10s', '--timeout', '30s', '--retries', '2', '--low-level-retries', '2',
                        '--max-duration', '3m', '--cutoff-mode', 'hard', '--transfers', '1', '--checkers', '1',
                        '--bwlimit', '4M', *args], stdout=subprocess.DEVNULL, stderr=errors, timeout=200)
                if result.returncode:
                    raise RuntimeError('Encrypted remote operation failed; inspect private rclone.log')

            phase = 'local_bundle'
            fd = os.open(SOURCE, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
            try:
                names = sorted(n for n in os.listdir(fd) if ARCHIVE_NAME.fullmatch(n))
                if not names:
                    raise ValueError('No recovery bundle available')
                name = names[-1]
                created = datetime.strptime(name.removeprefix('finance-recovery_').removesuffix('.tar.gz'), '%Y%m%dT%H%M%S%fZ').replace(tzinfo=timezone.utc)
                if not -300 <= (datetime.now(timezone.utc) - created).total_seconds() <= 36 * 3600:
                    raise ValueError('Recovery bundle is stale or future-dated')
                with tempfile.TemporaryDirectory(prefix='.upload-', dir=STATE) as directory:
                    local, restored = Path(directory) / name, Path(directory) / 'download.tar.gz'
                    with open_regular(fd, name, PACKED_LIMIT) as source, local.open('wb') as target:
                        shutil.copyfileobj(source, target)
                    verify_archive(local)
                    phase = 'upload'
                    remote('copyto', str(local), REMOTE + '/' + name, '--immutable')
                    phase = 'download_verify'
                    remote('copyto', REMOTE + '/' + name, str(restored))
                    if digest(local) != digest(restored):
                        raise ValueError('Downloaded backup checksum mismatch')
                    verified = verify_archive(restored)
                    # Never publish success from an upload response alone.
                    save_status({'status': 'ok', 'phase': 'complete', 'archive': name,
                                 'sha256': verified['sha256'], 'bytes': local.stat().st_size,
                                 'download_verified': True, 'restore_verified': True})
                    print('Encrypted off-host backup downloaded and restored successfully:', name)
            finally:
                os.close(fd)
        except BaseException:
            save_status({'status': 'error', 'phase': phase})
            raise


if __name__ == '__main__':
    main()
