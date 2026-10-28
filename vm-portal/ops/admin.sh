#!/usr/bin/env bash
set -euo pipefail
if [[ $EUID -ne 0 ]]; then echo 'Run with sudo in an interactive SSH terminal.' >&2; exit 1; fi
case ${1:-create} in
  create) action=--create-admin ;;
  reset) action=--reset-admin-password ;;
  *) echo 'Usage: sudo admin.sh [create|reset]' >&2; exit 1 ;;
esac
cd /opt/frame-vm/current
exec sudo -u frameportal env Storage__Provider=Local Storage__Directory=/var/lib/frame-vm /usr/local/bin/dotnet VmPortal.dll "$action"