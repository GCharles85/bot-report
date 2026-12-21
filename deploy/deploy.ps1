<#
.SYNOPSIS
  Builds the API for Linux and deploys it to the Lightsail server (docs/05-hosting.md).

.EXAMPLE
  # First time: set up the server (Caddy, service, folders), then deploy.
  .\deploy\deploy.ps1 -Server 3.91.22.140 -KeyFile $HOME\.ssh\lightsail-botreport.pem -Setup -Domain api.example.com

.EXAMPLE
  # Every update after that.
  .\deploy\deploy.ps1 -Server 3.91.22.140 -KeyFile $HOME\.ssh\lightsail-botreport.pem
#>
param(
    [Parameter(Mandatory)] [string] $Server,
    [Parameter(Mandatory)] [string] $KeyFile,
    [string] $User = 'ubuntu',
    [switch] $Setup,
    [string] $Domain
)
$ErrorActionPreference = 'Stop'
if ($Setup -and -not $Domain) { throw '-Setup needs -Domain, e.g. -Domain api.example.com' }

$repo = Split-Path $PSScriptRoot -Parent
$work = Join-Path ([IO.Path]::GetTempPath()) "botreport-deploy"
$publish = Join-Path $work 'publish'
$archive = Join-Path $work 'botreport.tgz'
$target = "$User@$Server"
$sshArgs = @('-i', $KeyFile, '-o', 'StrictHostKeyChecking=accept-new')

function Invoke-Native([string] $exe, [string[]] $arguments) {
    & $exe @arguments
    if ($LASTEXITCODE -ne 0) { throw "$exe failed (exit code $LASTEXITCODE)." }
}

# Runs commands on the server as one line (avoids Windows line endings reaching bash).
function Invoke-Remote([string[]] $commands) {
    Invoke-Native 'ssh' ($sshArgs + @($target, ('set -e; ' + ($commands -join '; '))))
}

if ($Setup) {
    Write-Host '==> Setting up the server' -ForegroundColor Cyan
    Invoke-Remote @('mkdir -p ~/botreport-setup')
    $files = 'setup-server.sh', 'Caddyfile', 'botreport.service', 'secrets.env.example' | ForEach-Object { Join-Path $PSScriptRoot $_ }
    Invoke-Native 'scp' ($sshArgs + $files + @("${target}:botreport-setup/"))
    Invoke-Remote @("sudo bash ~/botreport-setup/setup-server.sh $Domain")
}

Write-Host '==> Building for Linux' -ForegroundColor Cyan
Remove-Item -Recurse -Force $work -ErrorAction SilentlyContinue
Invoke-Native 'dotnet' @('publish', (Join-Path $repo 'backend\BotReport.Api'), '-c', 'Release', '-r', 'linux-x64',
    '--self-contained', '-o', $publish, '-p:DebugType=none', '--nologo', '-v', 'q')
Remove-Item (Join-Path $publish 'appsettings.Development.json') -ErrorAction SilentlyContinue
Invoke-Native 'tar' @('-czf', $archive, '-C', $publish, '.')

Write-Host '==> Uploading' -ForegroundColor Cyan
Invoke-Native 'scp' ($sshArgs + @($archive, "${target}:/tmp/botreport.tgz"))

Write-Host '==> Installing and restarting' -ForegroundColor Cyan
Invoke-Remote @(
    'sudo rm -rf /opt/botreport.new',
    'sudo mkdir -p /opt/botreport.new',
    'sudo tar -xzf /tmp/botreport.tgz -C /opt/botreport.new',
    'sudo chmod +x /opt/botreport.new/BotReport.Api',
    'sudo systemctl stop botreport || true',
    'sudo rm -rf /opt/botreport.old',
    'if [ -d /opt/botreport ]; then sudo mv /opt/botreport /opt/botreport.old; fi',
    'sudo mv /opt/botreport.new /opt/botreport',
    'sudo systemctl start botreport',
    'rm -f /tmp/botreport.tgz'
)

Write-Host '==> Checking it started' -ForegroundColor Cyan
try {
    Invoke-Remote @('for i in $(seq 1 20); do curl -fsS http://127.0.0.1:5080/ && exit 0; sleep 1; done; exit 1')
    Write-Host "`nDeployed. Logs:  ssh -i $KeyFile $target 'journalctl -u botreport -n 50'" -ForegroundColor Green
}
catch {
    Write-Host "`nThe API didn't come up. Last log lines:" -ForegroundColor Red
    Invoke-Remote @('sudo journalctl -u botreport -n 40 --no-pager')
    Write-Host "Roll back to the previous version with:" -ForegroundColor Yellow
    Write-Host "  ssh -i $KeyFile $target 'sudo systemctl stop botreport; sudo rm -rf /opt/botreport; sudo mv /opt/botreport.old /opt/botreport; sudo systemctl start botreport'"
    exit 1
}
