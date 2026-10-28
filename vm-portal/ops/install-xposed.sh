#!/usr/bin/env bash
set -euo pipefail
[[ $EUID -eq 0 ]] || { echo 'Run with sudo.' >&2; exit 1; }
directory=/opt/frame-tools/xposed
mkdir -p "$directory"
base=https://raw.githubusercontent.com/rovo89/XposedBridge/79f70cf567fdb42f83313f6cad97a6ffc878f3ac/de/robv/android/xposed/api/82
fetch() {
  local name=$1 url=$2 checksum=$3
  if [[ -f $directory/$name ]] && printf '%s  %s\n' "$checksum" "$directory/$name" | sha256sum -c - >/dev/null 2>&1; then return; fi
  local temporary
  temporary=$(mktemp)
  curl --connect-timeout 15 --max-time 120 -fsSL "$url" -o "$temporary"
  printf '%s  %s\n' "$checksum" "$temporary" | sha256sum -c -
  install -m 644 -o root -g root "$temporary" "$directory/$name"
  rm -f "$temporary"
}
fetch api-82.jar "$base/api-82.jar" f48c635f1c7469fdec0e00ad2ea0b7a6b2f5b55065784a35b7ca3a84615e8e25
fetch api-82.pom "$base/api-82.pom" 0e0daea8a0f99e385d9027bfe000528ec28a88008867f8e27b6baef2d3184bf4
fetch APACHE-2.0.txt https://www.apache.org/licenses/LICENSE-2.0.txt cfc7749b96f63bd31c3c42b5c471bf756814053e847c10f3eb003417bc523d30