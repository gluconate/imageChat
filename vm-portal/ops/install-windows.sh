#!/usr/bin/env bash
set -euo pipefail
[[ $EUID -eq 0 && $# -eq 1 && -f $1/Software.csproj ]] || { echo 'Usage: sudo install-windows.sh WINDOWS_TEMPLATE_DIRECTORY' >&2; exit 1; }
source_directory=$(realpath "$1")
destination=/opt/frame-tools/templates/windows
mkdir -p "$destination"
if [[ $source_directory != "$destination" ]]; then cp -a "$source_directory/." "$destination/"; fi
if [[ ! -x /opt/frame-tools/dotnet/dotnet ]]; then
  sdk_install=$(mktemp)
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$sdk_install"
  bash "$sdk_install" --channel 10.0 --install-dir /opt/frame-tools/dotnet
  rm -f "$sdk_install"
fi
windows_stamp="$(/opt/frame-tools/dotnet/dotnet --version)-$(sha256sum "$destination/Software.csproj" | cut -d ' ' -f 1)"
if [[ ! -f /opt/frame-tools/windows-packages/.frame-ready || $(cat /opt/frame-tools/windows-packages/.frame-ready) != "$windows_stamp" ]]; then
  warm=$(mktemp -d)
  trap 'rm -rf "$warm"' EXIT
  cp -a "$destination/." "$warm/"
  mkdir -p "$warm/src"
  printf 'using System; using System.Windows.Forms; namespace GeneratedSoftware; static class Program { [STAThread] static void Main() { ApplicationConfiguration.Initialize(); Application.Run(new Form { Text = "Toolchain check" }); } }\n' > "$warm/src/Program.cs"
  (cd "$warm"; export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 NUGET_PACKAGES=/opt/frame-tools/windows-packages; /opt/frame-tools/dotnet/dotnet restore Software.csproj --source https://api.nuget.org/v3/index.json; /opt/frame-tools/dotnet/dotnet publish Software.csproj -c Release --no-restore --disable-build-servers -m:1 -p:UseSharedCompilation=false -o "$warm/publish")
  printf '%s\n' "$windows_stamp" > /opt/frame-tools/windows-packages/.frame-ready
fi
chmod -R a+rX,go-w /opt/frame-tools/dotnet /opt/frame-tools/windows-packages "$destination"