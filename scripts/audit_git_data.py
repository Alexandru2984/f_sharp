#!/usr/bin/env python3
"""Inspect every reachable/reflog Git blob without displaying credential contents."""
import argparse
import gzip
import io
import json
from pathlib import Path
import re
import subprocess


def inspect_blob(path, prefix):
    reasons = []
    if re.search(r'(?i)(?:\.db(?:[.\-].*)?|\.sqlite3?(?:[.\-].*)?|\.dump(?:\..*)?)$', path):
        reasons.append('database filename')
    if prefix.startswith(b'SQLite format 3\x00'):
        reasons.append('SQLite content')
    if prefix.startswith(b'\x1f\x8b'):
        try:
            with gzip.GzipFile(fileobj=io.BytesIO(prefix)) as packed:
                if packed.read(16) == b'SQLite format 3\x00':
                    reasons.append('compressed SQLite content')
        except (OSError, EOFError):
            pass
    if re.search(rb'(?m)^-----BEGIN (?:[A-Z0-9]+ )*PRIVATE KEY-----\r?$', prefix):
        reasons.append('private key material')
    key_document = re.match(rb'\s*(?:<\?xml[^>]*\?>\s*)?(?:<!--.*?-->\s*)*<key\s+id=', prefix.removeprefix(b'\xef\xbb\xbf'), re.DOTALL)
    if key_document and b'<masterKey' in prefix and b'<descriptor' in prefix:
        reasons.append('DataProtection key material')
    return reasons


def audit(repository):
    def git(*args):
        return subprocess.check_output(['git', '-C', str(repository), *args])
    if git('rev-parse', '--is-shallow-repository').strip() != b'false':
        raise RuntimeError('Full Git history is required; fetch with --unshallow first')
    objects = {}
    for line in git('rev-list', '--objects', '--all', '--reflog').decode('utf-8', 'replace').splitlines():
        oid, _, path = line.partition(' ')
        objects.setdefault(oid, path)
    findings = []
    blobs = 0
    with subprocess.Popen(['git', '-C', str(repository), 'cat-file', '--batch'],
                          stdin=subprocess.PIPE, stdout=subprocess.PIPE) as proc:
        for oid, path in objects.items():
            proc.stdin.write((oid + '\n').encode())
            proc.stdin.flush()
            header = proc.stdout.readline().split()
            if len(header) != 3:
                raise RuntimeError('Cannot inspect Git object')
            size = int(header[2])
            prefix = proc.stdout.read(min(size, 1024 * 1024))
            remaining = size - len(prefix)
            while remaining:
                block = proc.stdout.read(min(remaining, 1024 * 1024))
                if not block:
                    raise RuntimeError('Truncated Git object')
                remaining -= len(block)
            if proc.stdout.read(1) != b'\n':
                raise RuntimeError('Invalid Git object framing')
            if header[1] == b'blob':
                blobs += 1
                reasons = inspect_blob(path, prefix)
                if reasons:
                    findings.append({'object': oid, 'path': path, 'reasons': reasons})
        proc.stdin.close()
        if proc.wait() != 0:
            raise RuntimeError('Git object inspection failed')
    return {'version': 1, 'objects': len(objects), 'blobs': blobs, 'findings': findings}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('repository', nargs='?', type=Path, default=Path.cwd())
    args = parser.parse_args()
    result = audit(args.repository)
    print(json.dumps(result, indent=2))
    raise SystemExit(1 if result['findings'] else 0)
