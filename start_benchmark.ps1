<#
.SYNOPSIS
    One-command performance check for Moex_CGate.

.DESCRIPTION
    Creates/refreshes the isolated benchmark database and test queue (using the existing
    benchmarks/setup-benchmark-db.ps1), builds the Release console, runs the full E benchmark
    (RabbitMQ -> buffer -> parallel ETL) and verifies the median result against the historical
    7 291 msg/s target.

    Exit code 0 = target reached and all runs are clean; exit code 1 = target missed or a run
    failed. Raw measurements and the verdict are written under benchmarks/results/.

.PARAMETER Recreate
    Recreate CGatePerf from a fresh COPY_ONLY backup of the source database.

.PARAMETER SkipSetup
    Do not call setup-benchmark-db.ps1 (the database and queue must already exist).

.PARAMETER SkipRabbitStart
    Do not try to start the RabbitMQ docker compose service if the management API is down.

.EXAMPLE
    .\start_benchmark.ps1

.EXAMPLE
    .\start_benchmark.ps1 -Repeat 5 -TargetRate 7000
#>
[CmdletBinding()]
param(
    [string]$Server = 'localhost',
    [string]$SourceDatabase = 'CGate',
    [string]$Database = 'CGatePerf',
    [string]$Queue = 'Cgate_FORTS_TRADE_REPL_TEST',
    [int]$Repeat = 3,
    [double]$TargetRate = 7291,
    [string]$SqlUser = 'CGateUser',
    [string]$SqlPassword = 'MyPassword321!',
    [string]$RabbitUser = 'admin',
    [string]$RabbitPassword = 'admin',
    [bool]$IntegratedSecurity = $true,
    [switch]$Recreate,
    [switch]$SkipSetup,
    [switch]$SkipRabbitStart,
    [switch]$NoBuild
)

$ErrorActionPreference = 'Stop'
$repoRoot = $PSScriptRoot
$benchDir = Join-Path $repoRoot 'benchmarks'
$setupScript = Join-Path $benchDir 'setup-benchmark-db.ps1'
$benchScript = Join-Path $benchDir 'benchmark.ps1'
$resultsDir = Join-Path $benchDir 'results'

if ($Database -eq $SourceDatabase) { throw "Benchmark database must differ from the source database." }
if ($Queue -notmatch 'TEST') { throw "Benchmark queue name must contain TEST." }
if (-not (Test-Path $setupScript) -or -not (Test-Path $benchScript)) {
    throw "Benchmark scripts not found under $benchDir."
}
New-Item -ItemType Directory -Force -Path $resultsDir | Out-Null
if ($Repeat -lt 1) { $Repeat = 1 }

Write-Host "=== Moex_CGate benchmark ===" -ForegroundColor Cyan
Write-Host "Repository: $repoRoot"
Write-Host "Target: $TargetRate msg/s, runs: $Repeat, database: $Database, queue: $Queue"

# ---------------------------------------------------------------------------
# 1. RabbitMQ management API (start the existing compose service if needed)
# ---------------------------------------------------------------------------
$rabbitAuth = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("${RabbitUser}:${RabbitPassword}")) }
$rabbitUri = 'http://localhost:15672/api/overview'
$rabbitReady = $false
try {
    Invoke-RestMethod -Uri $rabbitUri -Headers $rabbitAuth -TimeoutSec 3 | Out-Null
    $rabbitReady = $true
} catch {
    Write-Warning "RabbitMQ management API is not available at http://localhost:15672."
}

if (-not $rabbitReady -and -not $SkipRabbitStart) {
    $compose = Join-Path $repoRoot 'src\docker-compose.rabbit.yml'
    if (Test-Path $compose) {
        Write-Host "Starting RabbitMQ with docker compose ..."
        try {
            Push-Location (Join-Path $repoRoot 'src')
            docker compose -f 'docker-compose.rabbit.yml' up -d 2>&1 | Out-Host
            Pop-Location
        } catch {
            if ((Get-Location).Path -eq (Join-Path $repoRoot 'src')) { Pop-Location }
            Write-Warning "docker compose failed: $($_.Exception.Message)"
        }
        for ($i = 0; $i -lt 30 -and -not $rabbitReady; $i++) {
            Start-Sleep -Seconds 2
            try {
                Invoke-RestMethod -Uri $rabbitUri -Headers $rabbitAuth -TimeoutSec 3 | Out-Null
                $rabbitReady = $true
            } catch { }
        }
    }
}
if (-not $rabbitReady) {
    throw "RabbitMQ management API is unavailable. Start RabbitMQ (src/docker-compose.rabbit.yml) or pass -SkipRabbitStart after starting it manually."
}
Write-Host "RabbitMQ: OK" -ForegroundColor Green

# ---------------------------------------------------------------------------
# 2. Release build
# ---------------------------------------------------------------------------
if (-not $NoBuild) {
    Write-Host "Building MQ.exe (Release) ..."
    $mqProject = Join-Path $repoRoot 'src\services\mq\MQ\MQ.csproj'
    & dotnet build $mqProject -c Release --nologo 2>&1 | Select-String 'error|Build succeeded' | Select-Object -Last 3 | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "dotnet build failed with exit code $LASTEXITCODE." }
}
$mqExe = Join-Path $repoRoot 'src\services\mq\MQ\bin\Release\net10.0\MQ.exe'
if (-not (Test-Path $mqExe)) { throw "MQ.exe not found: $mqExe. Run without -NoBuild." }

# ---------------------------------------------------------------------------
# 3. Isolated database / queue (existing setup script)
# ---------------------------------------------------------------------------
function Test-BenchmarkDatabaseExists {
    Add-Type -AssemblyName System.Data
    $master = if ($IntegratedSecurity) {
        "Server=$Server;Database=master;Integrated Security=true;TrustServerCertificate=true;Encrypt=false"
    } else {
        "Server=$Server;Database=master;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=true;Encrypt=false"
    }
    $conn = New-Object System.Data.SqlClient.SqlConnection $master
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = "SELECT COUNT(*) FROM sys.databases WHERE name = N'$Database'"
        return ([int]$cmd.ExecuteScalar() -eq 1)
    } catch {
        throw "Cannot connect to SQL Server '$Server': $($_.Exception.Message)"
    } finally {
        $conn.Dispose()
    }
}

if (-not $SkipSetup) {
    $setupArgs = @{
        Server = $Server
        SourceDatabase = $SourceDatabase
        BenchmarkDatabase = $Database
        Queue = $Queue
        SqlUser = $SqlUser
        SqlPassword = $SqlPassword
        RabbitUser = $RabbitUser
        RabbitPassword = $RabbitPassword
        IntegratedSecurity = $IntegratedSecurity
    }
    $dbExists = Test-BenchmarkDatabaseExists
    if ($Recreate -or -not $dbExists) {
        if (-not $dbExists) { Write-Host "Database $Database does not exist; creating it from $SourceDatabase ..." }
        $setupArgs.Recreate = $true
    } else {
        $setupArgs.SkipCreate = $true
    }
    & $setupScript @setupArgs
    if (-not $?) { throw "setup-benchmark-db.ps1 failed." }
}

# ---------------------------------------------------------------------------
# 4. Benchmark runs
# ---------------------------------------------------------------------------
$label = 'start-' + (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
Write-Host "`nRunning $Repeat full-mode E benchmark run(s): $label" -ForegroundColor Cyan
$benchArgs = @{
    Mode = 'E'
    Repeat = $Repeat
    Server = $Server
    Database = $Database
    Queue = $Queue
    SqlUser = $SqlUser
    SqlPassword = $SqlPassword
    RabbitUser = $RabbitUser
    RabbitPassword = $RabbitPassword
    RunLabel = $label
}
& $benchScript @benchArgs
if (-not $?) { throw "benchmark.ps1 failed." }

$runFiles = Get-ChildItem $resultsDir -Filter "$label-*.json" |
    Where-Object { $_.Name -notmatch 'samples|verdict' } |
    Sort-Object Name
if (-not $runFiles) { throw "No benchmark result files found for label '$label'." }

$runs = foreach ($file in $runFiles) {
    $j = Get-Content $file.FullName -Encoding UTF8 | ConvertFrom-Json
    [pscustomobject]@{
        Run = $j.run_id
        MsgPerSec = [double]$j.committed_msg_per_sec
        MbPerSec = [double]$j.payload_mb_per_sec
        Committed = [long]$j.committed_messages
        Expected = [long]$j.expected_messages
        Errors = [int]$j.errors
        ETLDrain = $j.etl_drain_sec
    }
}

$runs | Format-Table Run, MsgPerSec, MbPerSec, Committed, Expected, Errors, ETLDrain -AutoSize | Out-Host

$rates = @($runs | ForEach-Object { $_.MsgPerSec } | Sort-Object)
$mbRates = @($runs | ForEach-Object { $_.MbPerSec } | Sort-Object)
$mid = [int][math]::Floor($rates.Count / 2)
$medianRate = if ($rates.Count % 2 -eq 1) { $rates[$mid] } else { ($rates[$mid - 1] + $rates[$mid]) / 2 }
$medianMb = if ($mbRates.Count % 2 -eq 1) { $mbRates[$mid] } else { ($mbRates[$mid - 1] + $mbRates[$mid]) / 2 }
$minRate = ($rates | Measure-Object -Minimum).Minimum
$maxRate = ($rates | Measure-Object -Maximum).Maximum

$failedRuns = @($runs | Where-Object { $_.Errors -ne 0 -or $_.Committed -ne $_.Expected -or $null -eq $_.ETLDrain })
$targetReached = $medianRate -ge $TargetRate
$passed = $targetReached -and $failedRuns.Count -eq 0

$verdict = [pscustomobject]@{
    timestamp_utc = (Get-Date).ToUniversalTime().ToString('o')
    git_sha = (git -C $repoRoot rev-parse HEAD)
    branch = (git -C $repoRoot rev-parse --abbrev-ref HEAD)
    database = $Database
    queue = $Queue
    runs = $runs.Count
    target_msg_per_sec = $TargetRate
    median_msg_per_sec = [math]::Round($medianRate, 1)
    min_msg_per_sec = [math]::Round($minRate, 1)
    max_msg_per_sec = [math]::Round($maxRate, 1)
    median_mb_per_sec = [math]::Round($medianMb, 2)
    failed_runs = $failedRuns.Count
    passed = $passed
    label = $label
    result_files = @($runFiles.FullName)
}
$verdictPath = Join-Path $resultsDir "$label-verdict.json"
$verdict | ConvertTo-Json -Depth 4 | Set-Content $verdictPath -Encoding UTF8

Write-Host ""
if ($passed) {
    Write-Host ("PASS: median {0:N0} msg/s >= target {1:N0} msg/s; payload {2:N2} MB/s; runs {3:N0}-{4:N0} msg/s." -f `
        $medianRate, $TargetRate, $medianMb, $minRate, $maxRate) -ForegroundColor Green
    Write-Host "Verdict: $verdictPath"
    exit 0
} else {
    if (-not $targetReached) {
        Write-Host ("FAIL: median {0:N0} msg/s < target {1:N0} msg/s (payload {2:N2} MB/s)." -f `
            $medianRate, $TargetRate, $medianMb) -ForegroundColor Red
    }
    if ($failedRuns.Count -gt 0) {
        Write-Host ("FAIL: {0} run(s) have errors or incomplete drain." -f $failedRuns.Count) -ForegroundColor Red
    }
    Write-Host "Verdict: $verdictPath"
    exit 1
}
