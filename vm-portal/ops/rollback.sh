#!/usr/bin/env bash
set -euo pipefail
[[ $EUID -eq 0 && -f /etc/frame-vm/previous-release ]] || exit 1
previous=$(cat /etc/frame-vm/previous-release)
[[ $previous == /opt/frame-vm/releases/* && -f $previous/VmPortal.dll ]] || exit 1
systemctl stop frame-vm
ln -s "$previous" /opt/frame-vm/rollback-next
mv -Tf /opt/frame-vm/rollback-next /opt/frame-vm/current
systemctl start frame-vm
echo 'Application release rolled back. Database/data were not reverted.'