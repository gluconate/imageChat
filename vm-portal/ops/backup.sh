#!/usr/bin/env bash
set -euo pipefail
if [[ $EUID -ne 0 || $# -ne 1 ]]; then echo 'Usage: sudo backup.sh /absolute/offline-backup.tar.gz' >&2; exit 1; fi
destination=$1
[[ $destination == /* && $destination != /var/lib/frame-vm/* && ! -e $destination ]] || { echo 'Choose a new absolute path outside live data.' >&2; exit 1; }
umask 077
systemctl stop frame-vm
trap 'systemctl start frame-vm' EXIT
tar -czf "$destination" -C /var/lib frame-vm
echo 'Backup complete. Transfer it off the VM securely; it includes account hashes and encryption keys.'