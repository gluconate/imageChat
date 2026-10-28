#!/usr/bin/env bash
set -euo pipefail
if [[ $EUID -ne 0 || $# -ne 3 ]]; then echo 'Usage: sudo install.sh HOSTNAME KEYVAULT_SECRET_URI RELEASE_ARCHIVE' >&2; exit 1; fi
hostname=$1
secret_uri=$2
archive=$3
[[ $hostname =~ ^[a-z0-9.-]+$ && $hostname == *.cloudapp.azure.com ]] || { echo 'Invalid hostname'; exit 1; }
[[ $secret_uri =~ ^https://[a-z0-9-]+\.vault\.azure\.net/secrets/[A-Za-z0-9-]+/[a-f0-9]{32}$ ]] || { echo 'Invalid Key Vault reference'; exit 1; }
export DEBIAN_FRONTEND=noninteractive
apt-get update
apt-get install -y ca-certificates curl gnupg unzip python3 openjdk-17-jdk-headless nodejs npm caddy sudo sqlite3 unattended-upgrades
if ! command -v dotnet >/dev/null; then
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o /tmp/frame-dotnet-install.sh
  bash /tmp/frame-dotnet-install.sh --channel 10.0 --runtime aspnetcore --install-dir /opt/dotnet
  ln -sf /opt/dotnet/dotnet /usr/local/bin/dotnet
  rm -f /tmp/frame-dotnet-install.sh
fi
id frameportal >/dev/null 2>&1 || useradd --system --home-dir /var/lib/frame-vm --shell /usr/sbin/nologin frameportal
id framebuild >/dev/null 2>&1 || useradd --system --no-create-home --shell /usr/sbin/nologin framebuild
mkdir -p /var/lib/frame-vm
disk=/dev/disk/azure/scsi1/lun0
if ! mountpoint -q /var/lib/frame-vm; then
  [[ -b $disk ]] || { echo 'Expected independent data disk is missing'; exit 1; }
  if ! blkid "$disk" >/dev/null 2>&1; then mkfs.ext4 -L frame-vm-data "$disk"; fi
  uuid=$(blkid -s UUID -o value "$disk")
  grep -q "UUID=$uuid " /etc/fstab || printf 'UUID=%s /var/lib/frame-vm ext4 defaults,nofail 0 2\n' "$uuid" >> /etc/fstab
  mount /var/lib/frame-vm
fi
chown frameportal:frameportal /var/lib/frame-vm
chmod 700 /var/lib/frame-vm
mkdir -p /opt/frame-vm/releases /opt/frame-vm/ops /opt/frame-tools /etc/frame-vm /var/cache/frame-builds
chmod 700 /etc/frame-vm /var/cache/frame-builds
release=$(date -u +%Y%m%d%H%M%S)
mkdir "/opt/frame-vm/releases/$release"
tar -xzf "$archive" -C "/opt/frame-vm/releases/$release"
chown -R root:root "/opt/frame-vm/releases/$release"
chmod -R go-w "/opt/frame-vm/releases/$release"
cp "/opt/frame-vm/releases/$release/ops/build.py" /opt/frame-vm/ops/build.py
sed -i 's/\r$//' /opt/frame-vm/ops/build.py
chmod 755 /opt/frame-vm/ops/build.py
cp -a "/opt/frame-vm/releases/$release/builder/templates" /opt/frame-tools/
if [[ ! -x /opt/frame-tools/gradle/bin/gradle ]]; then
  curl -fsSL https://services.gradle.org/distributions/gradle-8.11.1-bin.zip -o /tmp/frame-gradle.zip
  expected=$(curl -fsSL https://services.gradle.org/distributions/gradle-8.11.1-bin.zip.sha256)
  printf '%s  /tmp/frame-gradle.zip\n' "$expected" | sha256sum -c -
  unzip -q /tmp/frame-gradle.zip -d /opt/frame-tools
  ln -s /opt/frame-tools/gradle-8.11.1 /opt/frame-tools/gradle
  rm -f /tmp/frame-gradle.zip
fi
if [[ ! -d /opt/frame-tools/android/platforms/android-35 ]]; then
  mkdir -p /opt/frame-tools/android/cmdline-tools
  curl -fsSL https://dl.google.com/android/repository/commandlinetools-linux-11076708_latest.zip -o /tmp/frame-android.zip
  unzip -q /tmp/frame-android.zip -d /opt/frame-tools/android/cmdline-tools
  mv /opt/frame-tools/android/cmdline-tools/cmdline-tools /opt/frame-tools/android/cmdline-tools/latest
  set +o pipefail
  yes | /opt/frame-tools/android/cmdline-tools/latest/bin/sdkmanager --sdk_root=/opt/frame-tools/android --licenses >/dev/null
  set -o pipefail
  /opt/frame-tools/android/cmdline-tools/latest/bin/sdkmanager --sdk_root=/opt/frame-tools/android 'platforms;android-35' 'build-tools;35.0.0' 'platform-tools'
  rm -f /tmp/frame-android.zip
fi
mkdir -p /opt/frame-tools/web
npm install --prefix /opt/frame-tools/web --save-exact vite@6.4.1 --no-audit --no-fund
if [[ ! -f /opt/frame-tools/gradle-cache/.frame-ready ]]; then
  warm=$(mktemp -d)
  cp -a /opt/frame-tools/templates/android/. "$warm/"
  mkdir -p "$warm/app/src/main/java/com/frame/generated"
  printf 'package com.frame.generated; public class MainActivity extends android.app.Activity {}\n' > "$warm/app/src/main/java/com/frame/generated/MainActivity.java"
  (cd "$warm"; ANDROID_HOME=/opt/frame-tools/android JAVA_HOME=/usr/lib/jvm/java-17-openjdk-amd64 GRADLE_USER_HOME=/opt/frame-tools/gradle-cache /opt/frame-tools/gradle/bin/gradle --no-daemon --max-workers=1 -Dorg.gradle.jvmargs=-Xmx1536m :app:assembleDebug)
  touch /opt/frame-tools/gradle-cache/.frame-ready
  rm -rf "$warm"
fi
bash "/opt/frame-vm/releases/$release/ops/install-windows.sh" /opt/frame-tools/templates/windows
bash "/opt/frame-vm/releases/$release/ops/install-xposed.sh"
chmod -R a+rX,go-w /opt/frame-tools
printf 'frameportal ALL=(root) NOPASSWD: /opt/frame-vm/ops/build.py *\n' > /etc/sudoers.d/frame-vm-build
chmod 440 /etc/sudoers.d/frame-vm-build
visudo -cf /etc/sudoers.d/frame-vm-build
cat > /etc/frame-vm/portal.env <<EOF
Storage__Provider=Local
Storage__Directory=/var/lib/frame-vm
IMAGECHAT_KEYVAULT_SECRET_URI=$secret_uri
AZURE_TOKEN_CREDENTIALS=ManagedIdentityCredential
Urls=http://127.0.0.1:5080
AllowedHosts=$hostname;localhost;127.0.0.1
Security__RequireHttps=true
ReverseProxy__Enabled=true
ReverseProxy__KnownProxies__0=127.0.0.1
ReverseProxy__KnownProxies__1=::1
AppBuild__RunnerPath=/opt/frame-vm/ops/build.py
DOTNET_CLI_TELEMETRY_OPTOUT=1
EOF
chmod 600 /etc/frame-vm/portal.env
cat > /etc/systemd/system/frame-vm.service <<'EOF'
[Unit]
Description=Independent Frame VM portal
After=network-online.target
Wants=network-online.target
RequiresMountsFor=/var/lib/frame-vm
ConditionPathIsMountPoint=/var/lib/frame-vm
[Service]
User=frameportal
Group=frameportal
WorkingDirectory=/opt/frame-vm/current
EnvironmentFile=/etc/frame-vm/portal.env
ExecStart=/usr/local/bin/dotnet /opt/frame-vm/current/VmPortal.dll
Restart=on-failure
RestartSec=5
TimeoutStopSec=40
UMask=0077
PrivateTmp=true
ProtectSystem=strict
ProtectHome=true
ReadWritePaths=/var/lib/frame-vm /var/cache/frame-builds
MemoryMax=3G
TasksMax=512
[Install]
WantedBy=multi-user.target
EOF
cat > /etc/caddy/Caddyfile <<EOF
$hostname {
  encode zstd gzip
  reverse_proxy 127.0.0.1:5080 {
    flush_interval -1
  }
  header Strict-Transport-Security "max-age=31536000"
}
EOF
caddy validate --config /etc/caddy/Caddyfile
if [[ -L /opt/frame-vm/current ]]; then readlink /opt/frame-vm/current > /etc/frame-vm/previous-release; fi
ln -s "/opt/frame-vm/releases/$release" /opt/frame-vm/current-next
mv -Tf /opt/frame-vm/current-next /opt/frame-vm/current
systemctl daemon-reload
systemctl enable --now frame-vm caddy
systemctl restart frame-vm
systemctl reload caddy
echo "Native portal deployed: https://$hostname"
echo 'Create the first administrator interactively using the documented administrator command.'