#!/usr/bin/env bash
# Build as the checkout owner; install an immutable release; automatically roll back on failure.
set -euo pipefail
umask 022
TASK_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$TASK_ROOT"
FINANCE_DOTNET="${DOTNET_BIN:-dotnet}"
# The release names a commit, so it must contain exactly that commit.
[ -z "$(git status --porcelain)" ] || { echo "Commit or remove local changes first." >&2; exit 1; }
RELEASE_TAG="$(date -u +%Y%m%dT%H%M%SZ)-$(git rev-parse --short HEAD)"
STAGE_DIR="$TASK_ROOT/.artifacts/release-$RELEASE_TAG"
RELEASE_DIR="/opt/finance-anomaly-detector/releases/$RELEASE_TAG"
"$FINANCE_DOTNET" publish src/FinanceAnomalyDetector/FinanceAnomalyDetector.fsproj -c Release -r linux-x64 --self-contained true -o "$STAGE_DIR" --nologo
cp -a public "$STAGE_DIR/public"
printf '%s\n' "$(git rev-parse HEAD)" > "$STAGE_DIR/revision.txt"
# Only the matching, freshly built binary is validated.
checks=()
for suite in http import limits security; do
  DOTNET_BIN="$FINANCE_DOTNET" python3 "scripts/${suite}_smoke.py" "$STAGE_DIR/FinanceAnomalyDetector.dll" &
  checks+=($!)
done
for check in "${checks[@]}"; do wait "$check"; done
sudo -n install -D -o root -g root -m 755 scripts/backup_db.sh /usr/local/libexec/finance-backup.sh
sudo -n install -m 644 ops/finance-backup.service ops/finance-backup.timer /etc/systemd/system/
sudo -n systemctl daemon-reload
sudo -n systemctl enable --now finance-backup.timer
sudo -n systemctl start finance-backup.service
sudo -n install -d -m 755 /opt/finance-anomaly-detector/releases
sudo -n cp -a "$STAGE_DIR" "$RELEASE_DIR"
sudo -n chown -R root:root "$RELEASE_DIR"
sudo -n chmod -R go-w "$RELEASE_DIR"
# Activation/rollback operates only on this application.
sudo -n python3 - "$RELEASE_DIR" "$TASK_ROOT/ops/finance-anomaly-detector.service" <<'PY'
import os
from pathlib import Path
import subprocess
import sys
import time
import urllib.request

release=Path(sys.argv[1])
unit=Path('/etc/systemd/system/finance-anomaly-detector.service')
env=Path('/etc/finance-anomaly-detector/app.env')
link=Path('/opt/finance-anomaly-detector/current')
old_unit=unit.read_bytes()
old_env=env.read_bytes()
old_target=os.readlink(link) if link.is_symlink() else None

def point(target):
    temporary=link.with_name('.current-next')
    temporary.unlink(missing_ok=True)
    temporary.symlink_to(target)
    temporary.replace(link)

def restart():
    subprocess.run(['systemctl','daemon-reload'],check=True)
    subprocess.run(['systemctl','restart','finance-anomaly-detector'],check=True)

try:
    # PUBLIC_DIR now resolves inside the release; editing the checkout cannot change production.
    lines=old_env.decode().splitlines()
    lines=[line for line in lines if not line.startswith('PUBLIC_DIR=')]
    env.write_text('\n'.join(lines)+'\nPUBLIC_DIR=/opt/finance-anomaly-detector/current/public\n')
    unit.write_bytes(Path(sys.argv[2]).read_bytes())
    point(release)
    restart()
    for _ in range(40):
        try:
            with urllib.request.urlopen('http://127.0.0.1:5000/health',timeout=1) as response:
                if response.status==200: break
        except OSError: time.sleep(.5)
    else: raise RuntimeError('Health probe failed')
    for path,file in (('/','index.html'),('/app','app.html'),('/js/app.js','js/app.js')):
        with urllib.request.urlopen('http://127.0.0.1:5000'+path,timeout=3) as response:
            assert response.status==200 and response.read()==(release/'public'/file).read_bytes(), path
    print('Active immutable release:',release.name)
except BaseException:
    unit.write_bytes(old_unit); env.write_bytes(old_env)
    if old_target: point(old_target)
    else: link.unlink(missing_ok=True)
    restart()
    raise
PY
