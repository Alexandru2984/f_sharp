#!/usr/bin/env python3
"""Install root-owned recovery runners and a dedicated encrypted remote credential.

Uses the VPS's existing encrypted Google Drive backup destination. Does not print
credentials, start transfers, alter the original rclone config or restart the app.
"""
import configparser
import grp
import os
from pathlib import Path
import pwd
import subprocess

ROOT = Path(__file__).resolve().parents[1]


def install(source, destination, mode='644'):
    subprocess.run(['install', '-D', '-o', 'root', '-g', 'root', '-m', mode,
                    str(ROOT / source), str(destination)], check=True)


def main():
    if os.geteuid() != 0:
        raise SystemExit('Run as root')
    os.umask(0o077)
    config = configparser.RawConfigParser()
    config.read('/home/micu/.config/rclone/rclone.conf')
    if config.get('gdrive-vps-crypt', 'type') != 'crypt' or config.get('gdrive-vps-crypt', 'remote') != 'gdrive:VPS-Backups-Encrypted':
        raise SystemExit('The expected encrypted VPS backup remote is unavailable')
    # Do not give the worker unrelated R2 credentials or other remote sections.
    scoped = configparser.RawConfigParser()
    for section in ('gdrive', 'gdrive-vps-crypt'):
        scoped[section] = dict(config[section])
    try:
        pwd.getpwnam('finance-offsite')
    except KeyError:
        subprocess.run(['useradd', '--system', '--home-dir', '/var/lib/finance-offsite',
                        '--no-create-home', '--shell', '/usr/sbin/nologin', 'finance-offsite'], check=True)
    group = grp.getgrnam('finance-offsite').gr_gid
    recovery = Path('/var/backups/finance-recovery')
    recovery.mkdir(mode=0o750, exist_ok=True)
    os.chown(recovery, 0, group)
    os.chmod(recovery, 0o750)
    credential = Path('/etc/finance-anomaly-detector/offsite-rclone.conf')
    if not credential.exists():
        with credential.open('x') as stream:
            scoped.write(stream)
        os.chmod(credential, 0o600)
    runners = Path('/usr/local/libexec/finance-ops')
    runners.mkdir(mode=0o755, exist_ok=True)
    os.chmod(runners, 0o755)
    for name in ('recovery_archive.py', 'offsite_backup.py', 'operations_health.py'):
        install('scripts/' + name, '/usr/local/libexec/finance-ops/' + name)
    for name in ('finance-recovery-snapshot.service', 'finance-offsite.service', 'finance-offsite.timer',
                 'finance-operations-health.service', 'finance-operations-health.timer'):
        install('ops/' + name, '/etc/systemd/system/' + name)
    subprocess.run(['systemctl', 'daemon-reload'], check=True)
    print('Installed recovery and monitoring services. Verify their first runs before enabling their timers.')


if __name__ == '__main__':
    main()
