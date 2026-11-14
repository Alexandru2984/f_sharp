#!/usr/bin/env python3
"""Apply only Finance ingress rules, using a healthy replica during main restart.

Requires root, python3-yaml, cloudflared, curl, and the existing local tunnel.
Never prints or copies credentials to the repository. Default: validation only.
"""
import argparse
from datetime import datetime, timezone
import json
import os
from pathlib import Path
import socket
import subprocess
import time
import urllib.request

import yaml

ROOT = Path(__file__).resolve().parents[1]
CONFIG = Path('/etc/cloudflared/config.yml')
REPLICA = 'finance-cloudflared-rollout.service'


def run(*args):
    result = subprocess.run(args, capture_output=True, timeout=60)
    if result.returncode:
        raise RuntimeError(f'{args[0]} failed; inspect the private service/configuration logs')
    return result.stdout


def candidate_config(original, fragment):
    config = yaml.safe_load(original)
    extra = yaml.safe_load(fragment)
    rules = config['ingress']
    for rule in extra:
        if any(r.get('hostname') == rule['hostname'] for r in rules):
            raise RuntimeError('Finance ingress already exists; inspect it instead of replacing it')
    if rules[-1].get('hostname') or rules[-1].get('path'):
        raise RuntimeError('Expected a final shared catch-all')
    # Keep comments and every existing rule byte-for-byte. Only insert a fragment.
    lines = original.splitlines(keepends=True)
    locations = [i for i, line in enumerate(lines) if line.startswith('  - service:')]
    if len(locations) != 1:
        raise RuntimeError('Cannot identify the unique shared catch-all safely')
    insertion = '  # Finance: strict origin certificate verification.\n'
    insertion += ''.join('  ' + line + '\n' for line in fragment.splitlines() if not line.startswith('#'))
    result = ''.join(lines[:locations[0]]) + insertion + ''.join(lines[locations[0]:])
    expected = rules[:-1] + extra + rules[-1:]
    if yaml.safe_load(result) != dict(config, ingress=expected):
        raise RuntimeError('Candidate changed unrelated tunnel configuration')
    return result


def wait_ready(port):
    for _ in range(40):
        try:
            with urllib.request.urlopen(f'http://127.0.0.1:{port}/ready', timeout=1) as response:
                if json.load(response).get('readyConnections', 0) >= 4:
                    return
        except (OSError, ValueError):
            pass
        time.sleep(.5)
    raise RuntimeError('Tunnel did not establish four ready connections')


def public_probe(host, path):
    return run('curl', '--silent', '--show-error', '--max-time', '12', '--output',
               '/dev/null', '--write-out', '%{http_code}', f'https://{host}{path}').decode()


def apply():
    if os.geteuid() != 0:
        raise RuntimeError('Run as root to inspect and apply the existing tunnel configuration')
    fragment = (ROOT / 'ops/cloudflared-finance-ingress.yml').read_text()
    original = CONFIG.read_text()
    candidate = candidate_config(original, fragment)
    stamp = datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ')
    temp = CONFIG.with_name(f'.finance-candidate-{stamp}.yml')
    os.umask(0o077)
    temp.write_text(candidate)
    replica_started = False
    changed = False
    try:
        run('cloudflared', 'tunnel', '--config', str(temp), 'ingress', 'validate')
        for host in ('f.micutu.com', 'expenses.micutu.com'):
            # Normal system CA verification, correct SNI; no --insecure.
            run('curl', '--fail', '--silent', '--show-error', '--max-time', '10',
                '--resolve', f'{host}:443:127.0.0.1', f'https://{host}/health', '--output', '/dev/null')
            matched = run('cloudflared', 'tunnel', '--config', str(temp), 'ingress', 'rule', f'https://{host}/health')
            if f'hostname: {host}'.encode() not in matched or b'service: https://127.0.0.1:443' not in matched:
                raise RuntimeError('Finance route is not using strict origin TLS')
            acme = run('cloudflared', 'tunnel', '--config', str(temp), 'ingress', 'rule', f'https://{host}/.well-known/acme-challenge/finance-probe')
            if b'service: http://127.0.0.1:80' not in acme:
                raise RuntimeError('ACME precedence changed')
        print('Candidate validated: strict Finance TLS, unchanged ACME and other rules.', flush=True)
        if not args.apply:
            return
        routes = [('f.micutu.com', '/health'), ('expenses.micutu.com', '/health'),
                  ('pcep.micutu.com', '/'), ('pcep-runner.micutu.com', '/'), ('preturi.micutu.com', '/')]
        before = [public_probe(*route) for route in routes]
        if before[:2] != ['200', '200']:
            raise RuntimeError('Finance public health must be healthy before rollout')
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 20242))
        run('systemd-run', '--quiet', '--unit=' + REPLICA,
            '--property=Type=notify', '--property=TimeoutStartSec=45', '--property=TimeoutStopSec=45',
            '/usr/bin/cloudflared', '--no-autoupdate', '--config', str(temp),
            '--metrics', '127.0.0.1:20242', 'tunnel', 'run')
        replica_started = True
        wait_ready(20242)
        if [public_probe(*route) for route in routes] != before:
            raise RuntimeError('Public probes changed with replica running')
        backup_dir = Path('/var/backups/finance-operations') / stamp
        backup_dir.mkdir(parents=True, mode=0o700)
        backup = backup_dir / 'cloudflared.yml'
        backup.write_text(original)
        os.chmod(backup, 0o600)
        replacement = CONFIG.with_name('.finance-next.yml')
        replacement.write_text(candidate)
        os.chmod(replacement, 0o600)
        replacement.replace(CONFIG)
        changed = True
        run('systemctl', 'restart', 'cloudflared.service')
        wait_ready(20241)
        if [public_probe(*route) for route in routes] != before:
            raise RuntimeError('Public probes changed after main restart')
        print('Main tunnel ready with four connections; all five public probes unchanged.', flush=True)
    except BaseException:
        if changed:
            CONFIG.write_text(original)
            os.chmod(CONFIG, 0o600)
            run('systemctl', 'restart', 'cloudflared.service')
            wait_ready(20241)
            print('Original tunnel configuration restored.', flush=True)
        raise
    finally:
        # A failed systemd-run can still leave a starting/failed unit.
        if replica_started or args.apply:
            subprocess.run(['systemctl', 'stop', REPLICA], capture_output=True, timeout=60)
            subprocess.run(['systemctl', 'reset-failed', REPLICA], capture_output=True, timeout=10)
        temp.unlink(missing_ok=True)
    wait_ready(20241)
    print('Temporary replica removed. Dedicated Finance TLS rules are active.')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--apply', action='store_true')
    args = parser.parse_args()
    apply()
