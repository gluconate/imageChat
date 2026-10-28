#!/usr/bin/env bash
set -euo pipefail
if [[ $EUID -ne 0 || $# -ne 1 ]]; then echo 'Usage: sudo restore.sh /absolute/trusted-backup.tar.gz' >&2; exit 1; fi
[[ $1 == /* && -f $1 ]] || exit 1
echo 'Restoring replaces live VM data. Type RESTORE to continue:'
read -r confirmation
[[ $confirmation == RESTORE ]] || exit 1
umask 077
systemctl stop frame-vm
previous=/var/backups/frame-vm-before-restore-$(date -u +%Y%m%d%H%M%S).tar.gz
tar -czf "$previous" -C /var/lib frame-vm
staging=$(mktemp -d)
trap 'rm -rf "$staging"' EXIT
python3 - "$1" "$staging" <<'PY'
import sys, tarfile
with tarfile.open(sys.argv[1]) as archive:
    archive.extractall(sys.argv[2], filter='data')
PY
[[ -f $staging/frame-vm/projects.db || -f $staging/frame-vm/users.json ]] || { echo 'Invalid backup; service remains stopped.'; exit 1; }
find /var/lib/frame-vm -mindepth 1 -maxdepth 1 -exec rm -rf -- {} +
cp -a "$staging/frame-vm/." /var/lib/frame-vm/
chown -R frameportal:frameportal /var/lib/frame-vm
chmod 700 /var/lib/frame-vm
if [[ -d /var/lib/frame-vm/.android-signing ]]; then
    chown -R root:root /var/lib/frame-vm/.android-signing
    find /var/lib/frame-vm/.android-signing -type d -exec chmod 700 {} +
    find /var/lib/frame-vm/.android-signing -type f -exec chmod 600 {} +
fi
systemctl start frame-vm
echo "Restore finished. Previous data saved to $previous"