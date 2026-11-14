#!/usr/bin/env python3
"""Bounded Finance recovery bundles. Never extract untrusted tar member paths."""
from datetime import datetime, timezone
from contextlib import closing
import fcntl
import gzip
import hashlib
import io
import json
import os
from pathlib import Path
import re
import sqlite3
import tarfile
import tempfile
import xml.etree.ElementTree as ET

DB_LIMIT = 512 * 1024 * 1024
PACKED_LIMIT = 64 * 1024 * 1024
KEY_LIMIT = 64 * 1024
KEY_NAME = re.compile(r'key-[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}\.xml')
SNAPSHOT_NAME = re.compile(r'finance_(\d{8}T\d{12}Z)\.db\.gz')
ARCHIVE_NAME = re.compile(r'finance-recovery_\d{8}T\d{12}Z\.tar\.gz')


def digest(path):
    with Path(path).open('rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()


def copy_bounded(source, target, limit):
    count = 0
    while block := source.read(min(1024 * 1024, limit - count + 1)):
        count += len(block)
        if count > limit:
            raise ValueError('Recovery input exceeds its size limit')
        target.write(block)
    return count


def check_database(path):
    with closing(sqlite3.connect(Path(path).absolute().as_uri() + '?mode=ro&immutable=1', uri=True)) as db:
        db.execute('PRAGMA trusted_schema=OFF')
        if db.execute('PRAGMA integrity_check').fetchall() != [('ok',)] or db.execute('PRAGMA foreign_key_check').fetchone():
            raise ValueError('Recovery database integrity failed')


def check_key(name, contents):
    if not KEY_NAME.fullmatch(name) or len(contents) > KEY_LIMIT or b'<!DOCTYPE' in contents or b'<!ENTITY' in contents:
        raise ValueError('Invalid recovery key')
    root = ET.fromstring(contents)
    if root.tag != 'key' or name != 'key-' + root.attrib.get('id', '') + '.xml':
        raise ValueError('Key identity mismatch')


def open_regular(directory_fd, name, limit):
    fd = os.open(name, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK, dir_fd=directory_fd)
    import stat
    info = os.fstat(fd)
    if not stat.S_ISREG(info.st_mode) or info.st_size > limit:
        os.close(fd)
        raise ValueError('Recovery source must be a bounded regular file')
    return os.fdopen(fd, 'rb')


def make_archive(backups, keys, output, group_id):
    """Root-only local phase; network worker receives only this frozen bundle."""
    os.umask(0o077)
    output = Path(output)
    output.mkdir(mode=0o750, parents=True, exist_ok=True)
    os.chown(output, 0, group_id)
    os.chmod(output, 0o750)
    directory_fd = os.open(backups, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    key_fd = os.open(keys, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW)
    try:
        with open_regular(directory_fd, '.backup.lock', 1024) as lock:
            fcntl.flock(lock, fcntl.LOCK_EX)
            names = sorted(n for n in os.listdir(directory_fd) if SNAPSHOT_NAME.fullmatch(n))
            if not names:
                raise ValueError('No verified local snapshot')
            latest = names[-1]
            snapshot_time = datetime.strptime(SNAPSHOT_NAME.fullmatch(latest)[1], '%Y%m%dT%H%M%S%fZ').replace(tzinfo=timezone.utc)
            age = (datetime.now(timezone.utc) - snapshot_time).total_seconds()
            if not -300 <= age <= 36 * 3600:
                raise ValueError('Local snapshot is stale or future-dated')
            stamp = datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')
            name = f'finance-recovery_{stamp}.tar.gz'
            with tempfile.TemporaryDirectory(prefix='.recovery-', dir=output) as directory:
                work = Path(directory)
                database = work / 'finance.db'
                with open_regular(directory_fd, latest, PACKED_LIMIT) as source, gzip.GzipFile(fileobj=source) as packed, database.open('wb') as dest:
                    copy_bounded(packed, dest, DB_LIMIT)
                check_database(database)
                key_files = {}
                for filename in os.listdir(key_fd):
                    if not KEY_NAME.fullmatch(filename):
                        raise ValueError('Unexpected file in DataProtection key directory')
                    if len(key_files) >= 128:
                        raise ValueError('Too many recovery keys')
                    with open_regular(key_fd, filename, KEY_LIMIT) as source:
                        contents = source.read(KEY_LIMIT + 1)
                    check_key(filename, contents)
                    key_files['keys/' + filename] = contents
                if not key_files:
                    raise ValueError('DataProtection keys are missing')
                manifest = {'version': 1, 'created_at': datetime.now(timezone.utc).isoformat(),
                            'database_snapshot': latest, 'files': {'finance.db': digest(database)}}
                manifest['files'].update({n: hashlib.sha256(v).hexdigest() for n, v in key_files.items()})
                partial = work / 'bundle.tar.gz'
                with tarfile.open(partial, 'w:gz', format=tarfile.USTAR_FORMAT) as archive:
                    def add_bytes(filename, contents):
                        member = tarfile.TarInfo(filename)
                        member.size, member.mode = len(contents), 0o600
                        archive.addfile(member, io.BytesIO(contents))
                    member = tarfile.TarInfo('finance.db')
                    member.size, member.mode = database.stat().st_size, 0o600
                    with database.open('rb') as source:
                        archive.addfile(member, source)
                    for filename, contents in key_files.items():
                        add_bytes(filename, contents)
                    add_bytes('manifest.json', json.dumps(manifest, sort_keys=True).encode())
                if partial.stat().st_size > PACKED_LIMIT:
                    raise ValueError('Packed recovery bundle is too large')
                verify_archive(partial)
                os.chown(partial, 0, group_id)
                os.chmod(partial, 0o640)
                with partial.open('rb') as stream:
                    os.fsync(stream.fileno())
                partial.replace(output / name)
                for old in sorted(n for n in os.listdir(output) if ARCHIVE_NAME.fullmatch(n))[:-14]:
                    (output / old).unlink()
                return name
    finally:
        os.close(directory_fd)
        os.close(key_fd)


def verify_archive(path):
    """Validate all hashes, key names and SQLite in a fresh private directory."""
    if Path(path).stat().st_size > PACKED_LIMIT:
        raise ValueError('Packed recovery bundle is too large')
    with tempfile.TemporaryDirectory(prefix='finance-restore-') as directory:
        os.chmod(directory, 0o700)
        database = Path(directory) / 'finance.db'
        seen, hashes, manifest = set(), {}, None
        with tarfile.open(path, 'r|gz') as archive:
            for member in archive:
                name = member.name
                if name in seen or not member.isreg() or len(seen) >= 130:
                    raise ValueError('Duplicate, nonregular or excess archive members')
                seen.add(name)
                if name == 'finance.db':
                    if not 0 < member.size <= DB_LIMIT:
                        raise ValueError('Invalid database size')
                    with archive.extractfile(member) as source, database.open('wb') as target:
                        copy_bounded(source, target, DB_LIMIT)
                    hashes[name] = digest(database)
                elif name == 'manifest.json' or (name.startswith('keys/') and KEY_NAME.fullmatch(name[5:])):
                    if not 0 < member.size <= KEY_LIMIT:
                        raise ValueError('Invalid metadata/key size')
                    with archive.extractfile(member) as source:
                        contents = source.read(KEY_LIMIT + 1)
                    if name == 'manifest.json':
                        manifest = json.loads(contents)
                    else:
                        check_key(name[5:], contents)
                        hashes[name] = hashlib.sha256(contents).hexdigest()
                else:
                    raise ValueError('Unexpected archive member')
        if not isinstance(manifest, dict) or manifest.get('version') != 1 or manifest.get('files') != hashes:
            raise ValueError('Recovery manifest or checksum mismatch')
        if 'finance.db' not in hashes or len(hashes) < 2:
            raise ValueError('Recovery database and keys are required')
        check_database(database)
        return {'files': len(hashes), 'database_integrity': 'ok', 'sha256': digest(path)}


if __name__ == '__main__':
    import argparse
    import grp
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--verify', type=Path)
    args = parser.parse_args()
    if args.verify:
        print(json.dumps(verify_archive(args.verify)))
    else:
        if os.geteuid() != 0:
            raise SystemExit('Local recovery staging requires root')
        print('Verified recovery bundle:', make_archive('/var/backups/finance-anomaly-detector',
              '/var/lib/finance-anomaly-detector/keys', '/var/backups/finance-recovery', grp.getgrnam('finance-offsite').gr_gid))
