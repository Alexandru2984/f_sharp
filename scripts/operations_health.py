#!/usr/bin/env python3
"""Persistent local health/backup/TLS incident detection; no external messages."""
from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import re
import socket
import ssl
import subprocess


def timestamp(value):
    parsed = datetime.fromisoformat(value.replace('Z', '+00:00'))
    if parsed.tzinfo is None:
        raise ValueError('Timezone is required')
    return parsed.astimezone(timezone.utc)


def offsite_issues(status, now):
    if not isinstance(status, dict):
        return ['OFFSITE_STATUS_INVALID']
    problems = []
    if status.get('status') != 'ok':
        problems.append('OFFSITE_FAILED')
    try:
        age = (now - timestamp(status['last_verified_at'])).total_seconds()
        if not -300 <= age <= 36 * 3600:
            problems.append('OFFSITE_STALE')
    except (KeyError, TypeError, ValueError):
        problems.append('OFFSITE_STALE')
    if status.get('download_verified') is not True or status.get('restore_verified') is not True:
        problems.append('OFFSITE_UNVERIFIED')
    return problems


def http_check(item):
    code, url = item
    try:
        result = subprocess.run(['/usr/bin/curl', '--silent', '--show-error', '--max-time', '6',
            '--output', '/dev/null', '--write-out', '%{http_code}', url], capture_output=True, timeout=8)
        return [] if result.returncode == 0 and result.stdout == b'200' else [code]
    except (OSError, subprocess.TimeoutExpired):
        return [code]


def certificate_issues(host, now):
    try:
        with socket.create_connection(('127.0.0.1', 443), timeout=4) as sock:
            with ssl.create_default_context().wrap_socket(sock, server_hostname=host) as tls:
                expiry = datetime.fromtimestamp(ssl.cert_time_to_seconds(tls.getpeercert()['notAfter']), timezone.utc)
        return [f'TLS_EXPIRING:{host}'] if (expiry - now).total_seconds() < 14 * 86400 else []
    except (OSError, ValueError, KeyError):
        return [f'TLS_INVALID:{host}']


def collect():
    now = datetime.now(timezone.utc)
    checks = [('FSHARP_ORIGIN_DOWN', 'http://127.0.0.1:5000/health'),
              ('CSHARP_ORIGIN_DOWN', 'http://127.0.0.1:8098/health'),
              ('FSHARP_PUBLIC_DOWN', 'https://f.micutu.com/health'),
              ('CSHARP_PUBLIC_DOWN', 'https://expenses.micutu.com/health')]
    with ThreadPoolExecutor(max_workers=4) as pool:
        problems = [code for result in pool.map(http_check, checks) for code in result]
    for host in ('f.micutu.com', 'expenses.micutu.com'):
        problems.extend(certificate_issues(host, now))
    try:
        source = Path('/var/backups/finance-anomaly-detector')
        names = sorted(p for p in source.iterdir() if re.fullmatch(r'finance_\d{8}T\d{12}Z\.db\.gz', p.name) and not p.is_symlink() and p.is_file())
        if not names or names[-1].stat().st_size == 0:
            raise ValueError('Missing snapshot')
        created = datetime.strptime(names[-1].name[8:-6], '%Y%m%dT%H%M%S%fZ').replace(tzinfo=timezone.utc)
        if not -300 <= (now - created).total_seconds() <= 36 * 3600:
            problems.append('LOCAL_BACKUP_STALE')
    except (OSError, ValueError):
        problems.append('LOCAL_BACKUP_MISSING')
    for unit in ('finance-backup.service', 'finance-recovery-snapshot.service', 'finance-offsite.service'):
        result = subprocess.run(['systemctl', 'show', unit, '--property=Result', '--value'], capture_output=True, timeout=5)
        if result.returncode or result.stdout.strip() != b'success':
            problems.append('JOB_FAILED:' + unit)
    for timer in ('finance-backup.timer', 'finance-offsite.timer'):
        result = subprocess.run(['systemctl', 'is-active', timer], capture_output=True, timeout=5)
        if result.returncode:
            problems.append('TIMER_INACTIVE:' + timer)
    try:
        path = Path('/var/lib/finance-offsite/status.json')
        if path.stat().st_size > 16384:
            raise ValueError('Oversized status')
        problems.extend(offsite_issues(json.loads(path.read_text()), now))
    except (OSError, ValueError, TypeError):
        problems.append('OFFSITE_STATUS_MISSING')
    return now, sorted(set(problems))


def publish(directory, now, problems):
    directory.mkdir(mode=0o700, parents=True, exist_ok=True)
    old = {}
    try:
        old = json.loads((directory / 'status.json').read_text())
        if not isinstance(old, dict):
            old = {}
    except (OSError, ValueError):
        pass
    changed = old.get('issues') != problems
    status = {'version': 1, 'status': 'error' if problems else 'ok', 'checked_at': now.isoformat(),
              'issues': problems, 'external_alerting_enabled': False,
              'changed_at': now.isoformat() if changed else old.get('changed_at'),
              'last_healthy_at': old.get('last_healthy_at') if problems else now.isoformat()}
    partial = directory / '.status-next.json'
    with partial.open('w') as stream:
        json.dump(status, stream, indent=2)
        stream.flush()
        os.fsync(stream.fileno())
    partial.replace(directory / 'status.json')
    if changed:
        events = directory / 'incidents.jsonl'
        if events.exists() and events.stat().st_size > 1024 * 1024:
            events.replace(directory / 'incidents.previous.jsonl')
        with events.open('a') as stream:
            stream.write(json.dumps(status) + '\n')
    return status


if __name__ == '__main__':
    os.umask(0o077)
    current, issues = collect()
    result = publish(Path('/var/lib/finance-operations'), current, issues)
    print(json.dumps(result))
    raise SystemExit(1 if issues else 0)
