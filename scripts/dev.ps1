param([ValidateSet('run', 'test', 'build', 'publish', 'create-admin', 'reset-admin-password', 'check-keyvault')][string]$Action = 'run')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
Set-Location $repo
$localSdk = Join-Path $repo '.cache/sdk'
if (Test-Path (Join-Path $localSdk 'dotnet.exe')) {
    $env:DOTNET_ROOT = $localSdk
    $env:PATH = "$localSdk;$env:PATH"
}
# Process-local only: no user/machine environment or package cache changes.
$env:DOTNET_CLI_HOME = Join-Path $repo '.cache/dotnet'
$env:NUGET_PACKAGES = Join-Path $repo '.cache/nuget'
$env:NUGET_HTTP_CACHE_PATH = Join-Path $repo '.cache/nuget-http'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
$env:TEMP = Join-Path $repo '.cache/tmp'
$env:TMP = $env:TEMP
New-Item -ItemType Directory -Force $env:TEMP | Out-Null
if ($Action -in 'run', 'check-keyvault' -and (Test-Path (Join-Path $repo '.cache/azure-cli/bin/az.cmd'))) {
    $env:PATH = (Join-Path $repo '.cache/azure-cli/bin') + ";" + $env:PATH
    if (-not $env:AZURE_CONFIG_DIR) { $env:AZURE_CONFIG_DIR = Join-Path $repo '.cache/azure-config' }
}
switch ($Action) {
    'create-admin' { dotnet run --project ImageChat.csproj -c Release --no-launch-profile -- --create-admin }
    'reset-admin-password' { dotnet run --project ImageChat.csproj -c Release --no-launch-profile -- --reset-admin-password }
    'run' { dotnet run --project ImageChat.csproj --no-launch-profile -- --keyvault }
    'check-keyvault' { dotnet run --project ImageChat.csproj -c Release --no-launch-profile -- --check-keyvault }
    # Keep tests separate from the running Debug server's locked Windows apphost.
    'test' { dotnet test tests/ImageChat.Tests.csproj -c Release }
    'build' { dotnet build ImageChat.csproj }
    'publish' { dotnet publish ImageChat.csproj -c Release -o .cache/publish }
}
exit $LASTEXITCODE