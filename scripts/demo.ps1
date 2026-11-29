<#
.SYNOPSIS
Runs the whole CheapHours system with simulated devices: the local stack and the api, gateway and worker roles from
the published image (the compose profile "app"). Needs Docker with Compose v2. The PowerShell twin of scripts/demo.sh.

.DESCRIPTION
  scripts/demo.ps1         fill .env with local secrets (only values that are missing), start everything, wait until
                           the API lists the wallbox, the car and the heat pump, and print where to go
  scripts/demo.ps1 down    stop and remove the containers; the data volumes stay
  scripts/demo.ps1 reset   the same, and delete the data volumes; .env stays
  scripts/demo.ps1 env     only create or complete .env (for running the roles from source: docs/development.md)

Exit codes: 0 done, 1 the system did not become usable in time, 2 a prerequisite is missing or bad usage.
$env:CHEAPHOURS_IMAGE runs another image (for example cheaphours:local); $env:PRICES_IMPORT_ENABLED = 'false' keeps
the worker off the real price API; $env:DEMO_WAIT_SECONDS (default 120) bounds each wait. Works in PowerShell 7 and
Windows PowerShell 5.1 (.NET Framework crypto only).
#>
param([string] $Command = 'up')

Set-StrictMode -Version 3.0
$ErrorActionPreference = 'Stop'

$Api = 'http://localhost:5080'
$WaitSeconds = if ($env:DEMO_WAIT_SECONDS) { [int] $env:DEMO_WAIT_SECONDS } else { 120 }
$Project = if ($env:COMPOSE_PROJECT_NAME) { $env:COMPOSE_PROJECT_NAME } else { 'cheaphours' }
$Root = Split-Path -Parent $PSScriptRoot
$EnvFile = Join-Path $Root '.env'
$ExampleFile = Join-Path $Root '.env.example'

function Write-Fail([string] $Message, [int] $Code = 1) {
    [Console]::Error.WriteLine("demo: $Message")
    exit $Code
}

function Show-Usage {
    'Usage: scripts/demo.ps1 [up|down|reset|env]'
    '  up     (default) create .env if needed, start everything and wait until it is usable'
    '  down   stop the system and keep its data'
    '  reset  stop the system and delete its data (.env is kept)'
    '  env    only create or complete .env'
}

# Native commands run with the error preference relaxed: Windows PowerShell 5.1 turns a native command's stderr
# into errors under 'Stop'.

# Runs a native command quietly and returns its exit code.
function Invoke-Quiet([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Block 2>$null | Out-Null; return $LASTEXITCODE } catch { return 1 } finally { $ErrorActionPreference = $previous }
}

# Runs a native command and returns its standard output as one trimmed string ('' on failure).
function Get-NativeOutput([scriptblock] $Block) {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { return ((& $Block 2>$null) -join "`n").Trim() } catch { return '' } finally { $ErrorActionPreference = $previous }
}

# Runs docker compose with the app profile, its output shown to the user, and returns only its exit code.
function Invoke-Compose {
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & docker compose --profile app @args | Out-Host; return $LASTEXITCODE } finally { $ErrorActionPreference = $previous }
}

function Test-Docker {
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) { Write-Fail 'Docker is not installed: https://docs.docker.com/get-docker/' 2 }
    if ((Invoke-Quiet { docker compose version }) -ne 0) { Write-Fail "Docker Compose v2 is needed ('docker compose version' failed)." 2 }
    if ((Invoke-Quiet { docker info }) -ne 0) { Write-Fail 'the Docker engine is not reachable. Start Docker Desktop (or the Docker service) and try again.' 2 }
}

# --- .env ------------------------------------------------------------------------------------------------------------

function New-Secret([int] $Bytes) {
    $buffer = New-Object byte[] $Bytes
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($buffer) } finally { $rng.Dispose() }
    return -join ($buffer | ForEach-Object { $_.ToString('x2') })
}

function Get-Sha256([string] $Value) {
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $hash = $sha.ComputeHash([Text.Encoding]::UTF8.GetBytes($Value)) } finally { $sha.Dispose() }
    return -join ($hash | ForEach-Object { $_.ToString('x2') })
}

# How many random bytes a secret gets (written as hex); 0 for entries that are not generated.
function Get-SecretBytes([string] $Key) {
    switch ($Key) {
        'CP_PASSWORD' { return 20 }
        { $_ -in 'RABBITMQ_PASSWORD', 'CARCLOUD_CLIENT_SECRET', 'CARCLOUD_SEED_REFRESH_TOKEN', 'HEATPUMP_SIGNING_SECRET', 'DEMO_API_KEY' } { return 32 }
        default { return 0 }
    }
}

# .env as an ordered list of lines (comments kept, CR dropped), edited in place and written back as UTF-8 with LF.
$script:Lines = New-Object System.Collections.Generic.List[string]

function Read-EnvFile {
    $script:Lines.Clear()
    foreach ($line in [IO.File]::ReadAllLines($EnvFile)) { $script:Lines.Add($line.TrimEnd("`r")) }
}

function Save-EnvFile {
    $text = ($script:Lines -join "`n") + "`n"
    [IO.File]::WriteAllText($EnvFile, $text, (New-Object Text.UTF8Encoding $false))
}

function Get-EnvValue([string] $Key) {
    foreach ($line in $script:Lines) {
        if ($line.StartsWith("$Key=")) { return $line.Substring($Key.Length + 1) }
    }
    return $null
}

# Sets KEY to VALUE when KEY is missing or empty; never replaces a value.
function Set-EnvValueIfEmpty([string] $Key, [string] $Value) {
    for ($i = 0; $i -lt $script:Lines.Count; $i++) {
        if ($script:Lines[$i] -eq "$Key=") { $script:Lines[$i] = "$Key=$Value"; return }
        if ($script:Lines[$i].StartsWith("$Key=")) { return }
    }
    $script:Lines.Add("$Key=$Value")
}

function Set-HashIfEmpty([string] $HashKey, [string] $SourceKey) {
    $source = Get-EnvValue $SourceKey
    if (-not $source) { return }
    $hash = Get-EnvValue $HashKey
    if (-not $hash) {
        Set-EnvValueIfEmpty $HashKey (Get-Sha256 $source)
    } elseif ($hash -ne (Get-Sha256 $source)) {
        [Console]::Error.WriteLine("demo: warning: $HashKey in .env is not the SHA-256 of $SourceKey; left unchanged.")
    }
}

function Initialize-EnvFile {
    $created = $false
    if (-not (Test-Path -LiteralPath $EnvFile)) {
        Copy-Item -LiteralPath $ExampleFile -Destination $EnvFile
        $created = $true
    }
    Read-EnvFile

    # Every entry of .env.example: a missing one gets the example's default, an empty secret a fresh random value.
    foreach ($line in [IO.File]::ReadAllLines($ExampleFile)) {
        $line = $line.TrimEnd("`r")
        if ($line -eq '' -or $line.StartsWith('#') -or -not $line.Contains('=')) { continue }
        $key = $line.Substring(0, $line.IndexOf('='))
        $default = $line.Substring($line.IndexOf('=') + 1)
        if (Get-EnvValue $key) { continue }
        $bytes = Get-SecretBytes $key
        if ($bytes -gt 0) { Set-EnvValueIfEmpty $key (New-Secret $bytes) }
        elseif ($default) { Set-EnvValueIfEmpty $key $default }
    }

    # The hashes the roles are configured with: derived when empty, reported (never changed) when they disagree.
    Set-HashIfEmpty 'CP_PASSWORD_HASH' 'CP_PASSWORD'
    Set-HashIfEmpty 'DEMO_API_KEY_HASH' 'DEMO_API_KEY'
    Save-EnvFile

    if ($created) { 'Created .env with fresh local secrets (git-ignored).' }
}

# --- waiting ---------------------------------------------------------------------------------------------------------

function Stop-WithLogsHint([string] $Message) {
    [Console]::Error.WriteLine("demo: $Message")
    [Console]::Error.WriteLine('demo: see what the roles logged: docker compose --profile app logs api gateway worker')
    exit 1
}

# Runs the check every 2 s until it returns true or $Seconds pass; $What names the check for the failure message.
function Wait-Until([string] $What, [scriptblock] $Check, [int] $Seconds = $WaitSeconds) {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while (-not (& $Check)) {
        if ($clock.Elapsed.TotalSeconds -ge $Seconds) { Stop-WithLogsHint "$What did not happen within $Seconds s." }
        Start-Sleep -Seconds 2
    }
}

function Get-Http([string] $Path, [hashtable] $Headers = @{}) {
    try {
        return Invoke-WebRequest -Uri "$Api$Path" -Headers $Headers -UseBasicParsing -TimeoutSec 5
    } catch {
        return $null
    }
}

function Test-ApiReady {
    $response = Get-Http '/health/ready'
    return ($null -ne $response -and $response.StatusCode -eq 200)
}

function Test-DevicesListed {
    $response = Get-Http '/v1/devices?limit=200' @{ 'X-Api-Key' = (Get-EnvValue 'DEMO_API_KEY') }
    if ($null -eq $response) { return $false }
    $body = [string] $response.Content
    return ($body.Contains('"type":"Charger"') -and $body.Contains('"type":"Vehicle"') -and $body.Contains('"type":"HeatPump"'))
}

function Get-CarAccountMark {
    # No double quotes in a native argument: Windows PowerShell 5.1 does not escape them.
    $eval = 'const a = db.providerAccounts.findOne({ providerId: ''carcloud'' }); print(a ? String(a.reconnectNeeded) : ''none'')'
    return Get-NativeOutput { docker compose --profile app exec -T mongo mongosh cheaphours --quiet --eval $eval }
}

# The car-cloud simulator keeps tokens in memory. Started again over stored data, it no longer knows the token the
# worker kept, so the worker's first poll marks the account reconnect-needed; a worker restart links it again with
# the configured seed (docs/walkthrough.md "Re-link the car-cloud account").
function Restore-CarAccountLink {
    $clock = [Diagnostics.Stopwatch]::StartNew()
    while ((Get-CarAccountMark) -ne 'true') {
        if ($clock.Elapsed.TotalSeconds -ge 60) { return }
        Start-Sleep -Seconds 2
    }
    'Linking the simulated car-cloud account again (its simulator restarted)...'
    $null = Invoke-Compose restart worker
    Wait-Until 'the car-cloud account being linked again' { (Get-CarAccountMark) -eq 'false' }
}

# --- commands --------------------------------------------------------------------------------------------------------

function Start-Demo {
    Test-Docker
    Initialize-EnvFile

    $volumes = Get-NativeOutput { docker volume ls -q --filter "label=com.docker.compose.project=$Project" --filter 'label=com.docker.compose.volume=mongo-data' }
    $hadData = [bool] $volumes
    $carCloudRunning = [bool] (Get-NativeOutput { docker compose --profile app ps -q --status running car-cloud })

    'Starting CheapHours (the first run downloads and builds images, a few minutes)...'
    if ((Invoke-Compose up -d --wait --pull missing) -ne 0) {
        Stop-WithLogsHint 'docker compose could not start every service (see its output above).'
    }

    'Waiting for the API...'
    Wait-Until 'the API answering /health/ready' { Test-ApiReady }
    if ($hadData -and -not $carCloudRunning) { Restore-CarAccountLink }
    'Waiting for the wallbox, the car and the heat pump...'
    Wait-Until 'the API listing a Charger, a Vehicle and a HeatPump' { Test-DevicesListed }

    Show-Summary
}

function Show-Summary {
    $key = Get-EnvValue 'DEMO_API_KEY'
    $user = Get-EnvValue 'RABBITMQ_USER'
    @"

CheapHours is running.

  Owner dashboard      http://localhost:5070     paste the demo key
  API                  $Api/v1
  Telemetry (Aspire)   http://localhost:18888
  RabbitMQ             http://localhost:15672    user $user, password in .env

  Demo API key         $key
                       (DEMO_API_KEY in .env; read and execute scopes)

  Try it               curl.exe -H "X-Api-Key: $key" $Api/v1/devices
  Walkthrough          docs/walkthrough.md

  Stop                 scripts/demo.ps1 down     (keeps the data)
  Reset                scripts/demo.ps1 reset    (deletes the data, keeps .env)
"@
}

Push-Location $Root
try {
    switch ($Command) {
        'up' { Start-Demo }
        'down' { Test-Docker; $null = Invoke-Compose down }
        'reset' { Test-Docker; $null = Invoke-Compose down -v --remove-orphans }
        'env' { Initialize-EnvFile; '.env is complete.' }
        { $_ -in '-h', '--help', 'help' } { Show-Usage }
        default { Show-Usage | ForEach-Object { [Console]::Error.WriteLine($_) }; exit 2 }
    }
} finally {
    Pop-Location
}
