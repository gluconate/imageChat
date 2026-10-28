#!/usr/bin/env bash
set -euo pipefail
[[ $EUID -eq 0 ]] || { echo 'Run with sudo.' >&2; exit 1; }
temporary=$(mktemp)
trap 'rm -f "$temporary"' EXIT
curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$temporary"
bash "$temporary" --channel 10.0 --runtime aspnetcore --install-dir /opt/dotnet
systemctl restart frame-vm
echo 'Latest .NET 10 runtime installed. Check HTTPS health and logs.'