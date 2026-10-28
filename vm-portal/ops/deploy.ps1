param(
    [string]$Hostname = 'framevmaxgy6k6rw7lwe.eastus.cloudapp.azure.com',
    [string]$SshHost = 'azureuser@20.121.5.13',
    [string]$SecretUri = 'https://azkv63py4jpyygbgg.vault.azure.net/secrets/foundryconfig/81ebd79e934240d08c706bb9ce5290d7',
    [string]$Dotnet = 'dotnet',
    [string]$KnownHostsFile = "$HOME/.ssh/known_hosts"
)
$ErrorActionPreference = 'Stop'
if ($Hostname -cnotmatch '^[a-z0-9.-]+\.cloudapp\.azure\.com$' -or $SshHost -cnotmatch '^[a-z_][a-z0-9_-]*@[a-zA-Z0-9.-]+$' -or
    $SecretUri -cnotmatch '^https://[a-z0-9-]+\.vault\.azure\.net/secrets/[A-Za-z0-9-]+/[a-f0-9]{32}$') { throw 'Invalid deployment parameters.' }
$root = Split-Path $PSScriptRoot -Parent
$output = Join-Path $root '.cache/publish'
$archive = Join-Path $root '.cache/release.tar.gz'
if (Test-Path $output) { Remove-Item -Recurse -Force $output }
& $Dotnet publish (Join-Path $root 'VmPortal.csproj') -c Release -r linux-x64 --self-contained false -o $output
if ($LASTEXITCODE -ne 0) { throw 'Publish failed.' }
Copy-Item (Join-Path $root 'ops') $output -Recurse
Copy-Item (Join-Path $root 'builder') $output -Recurse
Get-ChildItem (Join-Path $output 'ops') -File | Where-Object Extension -in '.sh','.py' | ForEach-Object {
    $text = [IO.File]::ReadAllText($_.FullName).Replace("`r`n", "`n")
    [IO.File]::WriteAllText($_.FullName, $text, [Text.UTF8Encoding]::new($false))
}
& tar -czf $archive -C $output .
if ($LASTEXITCODE -ne 0) { throw 'Archive creation failed.' }
$sshOptions = @('-o', 'BatchMode=yes', '-o', 'StrictHostKeyChecking=yes', '-o', "UserKnownHostsFile=$KnownHostsFile")
$remoteHome = '/home/' + $SshHost.Split('@')[0]
& scp @sshOptions $archive (Join-Path $output 'ops/install.sh') "${SshHost}:${remoteHome}/"
if ($LASTEXITCODE -ne 0) { throw 'Transfer failed. Establish and verify SSH host trust first.' }
& ssh @sshOptions $SshHost "sudo bash $remoteHome/install.sh $Hostname $SecretUri $remoteHome/release.tar.gz"
if ($LASTEXITCODE -ne 0) { throw 'Installation failed. Inspect the VM before retrying.' }
& ssh @sshOptions $SshHost 'sudo python3 /opt/frame-vm/current/ops/verify.py'
if ($LASTEXITCODE -ne 0) { throw 'Native sandbox smoke tests failed.' }
$health = Invoke-RestMethod -Uri "https://$Hostname/healthz"
if ($health.status -ne 'ok') { throw 'HTTPS health check failed.' }
Write-Output "Verified deployment: https://$Hostname"