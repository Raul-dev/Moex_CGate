<#
.SYNOPSIS
    Reproducible throughput benchmark for the Moex_CGate MQ ingestion path.

.DESCRIPTION
    Runs the real MQ.exe GetMsg path (RabbitMQ -> .NET -> SQL buffer -> ETL) against an
    isolated database and an isolated RabbitMQ queue, samples queue depth / committed rows,
    and writes raw samples + a summary JSON/CSV file under benchmarks/results/.

    The benchmark is intentionally non-destructive for the production database: the target
    database must be a separate copy (see setup-benchmark-db.ps1). The queue is purged before
    every run, which is only allowed for a dedicated *_TEST queue.

.PARAMETER BatchMode
    Value passed to GetMsg --multiple-messages. $true is the historical batch path.

.PARAMETER LogLevel
    Serilog minimum level for the child process (Debug = legacy per-message logging, Information = production default).

.PARAMETER NoPublish
    Reuse the messages already in the queue instead of publishing the database dataset.

.EXAMPLE
    .\benchmark.ps1 -Mode E -BatchMode:$true -LogLevel Information -Repeat 3
#>
[CmdletBinding()]
param(
    [ValidateSet('A', 'C', 'E')]
    [string]$Mode = 'E',
    [bool]$BatchMode = $true,
    [ValidateSet('Verbose', 'Debug', 'Information', 'Warning', 'Error')]
    [string]$LogLevel = 'Information',
    [string]$Server = 'localhost',
    [string]$Database = 'CGatePerf',
    [string]$Queue = 'Cgate_FORTS_TRADE_REPL_TEST',
    [string]$RabbitUser = 'admin',
    [string]$RabbitPassword = 'admin',
    [string]$SqlUser = 'CGateUser',
    [string]$SqlPassword = 'MyPassword321!',
    [int]$Repeat = 1,
    [int]$PublishIterations = 1,
    [int]$Prefetch = 0,
    [int]$EtlPauseMs = 0,
    [int]$BulkFlushMs = 0,
    [int]$TimeoutSec = 900,
    [int]$DrainTimeoutSec = 600,
    [switch]$NoPublish,
    [switch]$NoReset,
    [string]$RunLabel = '',
    [string]$MqExePath = '',
    [switch]$LegacyCli
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$mqExe = if ($MqExePath) { (Resolve-Path $MqExePath).Path } else { Join-Path $repoRoot 'src\services\mq\MQ\bin\Release\net10.0\MQ.exe' }
$resultsDir = Join-Path $PSScriptRoot 'results'
$logsDir = Join-Path $PSScriptRoot 'results\logs'
New-Item -ItemType Directory -Force -Path $resultsDir, $logsDir | Out-Null
if (-not (Test-Path $mqExe)) { throw "MQ.exe not found: $mqExe. Build it first: dotnet build src/services/mq/MQ/MQ.csproj -c Release" }

Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=true;Encrypt=false;MultipleActiveResultSets=true"

function Invoke-Sql([string]$sql, [int]$timeout = 120) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = $sql
        $cmd.CommandTimeout = $timeout
        return $cmd.ExecuteScalar()
    }
    finally { $conn.Dispose() }
}

function Get-SqlTable([string]$sql, [int]$timeout = 300) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try {
        $conn.Open()
        $cmd = $conn.CreateCommand()
        $cmd.CommandText = $sql
        $cmd.CommandTimeout = $timeout
        $da = New-Object System.Data.SqlClient.SqlDataAdapter $cmd
        $dt = New-Object System.Data.DataTable
        [void]$da.Fill($dt)
        return ,$dt
    }
    finally { $conn.Dispose() }
}

$rabbitAuth = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("${RabbitUser}:${RabbitPassword}")) }
$queueUriHost = 'http://localhost:15672'
$queueEncoded = [uri]::EscapeDataString('/') + '/' + [uri]::EscapeDataString($Queue)
$queueUri = "$queueUriHost/api/queues/$queueEncoded"

function Get-QueueInfo {
    return Invoke-RestMethod -Uri $queueUri -Headers $rabbitAuth -TimeoutSec 10
}
function Clear-Queue {
    Invoke-RestMethod -Method Delete -Uri "$queueUri/contents" -Headers $rabbitAuth -TimeoutSec 30 | Out-Null
}

# ---- validate isolation -----------------------------------------------------
if ($Queue -notmatch 'TEST') { throw "Refusing to purge queue '$Queue': the benchmark queue name must contain TEST." }
if ($Database -eq 'CGate') { throw "Refusing to run against the production CGate database. Use the isolated CGatePerf copy." }
$dbCount = Invoke-Sql "SELECT COUNT(*) FROM sys.databases WHERE name = N'$Database'"
if ($dbCount -ne 1) { throw "Database '$Database' not found." }

$queueInfo = Get-QueueInfo
Write-Host ("Queue {0}: {1} messages, {2} consumers" -f $Queue, $queueInfo.messages, $queueInfo.consumers)
for ($i = 0; $i -lt 20 -and $queueInfo.consumers -gt 0; $i++) {
    Start-Sleep -Seconds 1
    $queueInfo = Get-QueueInfo
}
if ($queueInfo.consumers -gt 0) { throw "Queue '$Queue' already has consumers. Stop them before benchmarking." }

$dataset = Get-SqlTable @"
SELECT COUNT(*) AS MsgCount,
       SUM(CAST(DATALENGTH(CAST(MessageBody AS varchar(max))) AS bigint)) AS PayloadBytes,
       AVG(CAST(DATALENGTH(CAST(MessageBody AS varchar(max))) AS bigint)) AS AvgBytes
FROM mq.MessageQueue
"@
$datasetCount = [int]$dataset.Rows[0].MsgCount
$datasetBytes = [long]$dataset.Rows[0].PayloadBytes
$datasetAvg = [double]$dataset.Rows[0].AvgBytes
Write-Host ("Dataset: {0} messages, {1:N0} payload bytes, avg {2:N0} B" -f $datasetCount, $datasetBytes, $datasetAvg)

$runs = @()
for ($iteration = 1; $iteration -le $Repeat; $iteration++) {
    $timestamp = (Get-Date).ToUniversalTime()
    $runId = if ($RunLabel) { "$RunLabel-$iteration" } else { "{0}-{1}-{2}" -f $timestamp.ToString('yyyyMMddTHHmmssZ'), $Mode, ($(if ($BatchMode) { 'batch' } else { 'single' })) }

    Write-Host "`n=== Run $runId (mode $Mode, batch=$BatchMode, log=$LogLevel) ===" -ForegroundColor Cyan
    if (-not $NoReset) {
        # Reset only benchmark tables in the isolated copy.
        Invoke-Sql "TRUNCATE TABLE crs.OrdersLogBuffer; TRUNCATE TABLE crs.OrdersLog;" | Out-Null
    }
    if (-not $NoPublish) {
        Clear-Queue
        $env:RabbitMQSettings__DefaultQueue = $Queue
        $publishSw = [Diagnostics.Stopwatch]::StartNew()
        $publishLog = Join-Path $logsDir "$runId-publish.log"
        $publishArgs = @('SendMsg', '-s', $Server, '-d', $Database, '-t', 'mssql', '-u', $SqlUser, '-w', $SqlPassword, '-i', $PublishIterations)
        $pub = Start-Process -FilePath $mqExe -ArgumentList $publishArgs -WorkingDirectory (Split-Path $mqExe) -RedirectStandardOutput $publishLog -RedirectStandardError "$publishLog.err" -PassThru -NoNewWindow -Wait
        $publishSw.Stop()
        if ($pub.ExitCode -ne 0) { throw "SendMsg failed, see $publishLog" }
        # The management API is refreshed every ~5 s; wait for the visible depth to settle.
        $published = 0
        $target = $datasetCount * $PublishIterations
        for ($i = 0; $i -lt 30; $i++) {
            $qi = Get-QueueInfo
            $published = [int]$qi.messages
            if ($published -eq $target -and $qi.messages_ready -eq $target) { break }
            Start-Sleep -Seconds 1
        }
        $expected = [int]$published
        if ($expected -ne $target) { Write-Warning "Queue depth $expected differs from expected dataset count $target (concurrent data generation?)" }
        Write-Host ("Published {0} messages in {1:N1}s ({2:N0} msg/s)" -f $published, $publishSw.Elapsed.TotalSeconds, ($published / $publishSw.Elapsed.TotalSeconds))
    } else {
        $expected = [int](Get-QueueInfo).messages
    }
    if ($expected -le 0) { throw "Queue is empty; nothing to consume." }

    # Fresh child environment: one explicit batch-mode value and one log level.
    $env:RabbitMQSettings__DefaultQueue = $Queue
    $env:Serilog__MinimumLevel__Default = $LogLevel
    $env:Serilog__MinimumLevel__Override__Microsoft = $LogLevel
    $env:Serilog__MinimumLevel__Override__System = $LogLevel

    $runLog = Join-Path $logsDir "$runId-getmsg.log"
    $childArgs = @('GetMsg', '-s', $Server, '-d', $Database, '-t', 'mssql', '-u', $SqlUser, '-w', $SqlPassword, '-r', 'true')
    if (-not $LegacyCli) {
        $childArgs += @('--multiple-messages', $BatchMode.ToString().ToLowerInvariant())
        if ($Mode -eq 'A') { $childArgs += '--diagnostic-no-sql' }
        if ($Mode -eq 'C') { $childArgs += @('-g', 'bufferonly') }
        if ($Prefetch -gt 0) { $childArgs += @('--prefetch', $Prefetch) }
        if ($EtlPauseMs -gt 0) { $childArgs += @('--etl-pause-ms', $EtlPauseMs) }
        if ($BulkFlushMs -gt 0) { $childArgs += @('--bulk-flush-ms', $BulkFlushMs) }
    } else {
        $childArgs += @('-g', 'true')
    }
    $initialMaxSession = [long](Invoke-Sql "SELECT ISNULL(MAX(SessionId),0) FROM mq.Session")
    $runStartLocal = Get-Date
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $mqExe -ArgumentList $childArgs -WorkingDirectory (Split-Path $mqExe) -RedirectStandardOutput $runLog -RedirectStandardError "$runLog.err" -PassThru -NoNewWindow
    $procCpu0 = $proc.TotalProcessorTime
    $sqlProc = Get-Process -Name sqlservr -ErrorAction SilentlyContinue | Select-Object -First 1
    $sqlCpu0 = if ($sqlProc) { $sqlProc.TotalProcessorTime } else { [TimeSpan]::Zero }
    $samples = New-Object System.Collections.Generic.List[object]
    $sessionId = 0
    $firstCommitAt = $null
    $lastCommitAt = $null
    $lastCommitted = 0
    $stable = 0
    $ingestDone = $false
    $acceptedTotal = 0

    while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
        if ($proc.HasExited) {
            $proc.Refresh()
            throw "MQ.exe exited unexpectedly (code $($proc.ExitCode)); see $runLog"
        }
        if ($sessionId -eq 0) {
            $candidate = [long](Invoke-Sql "SELECT ISNULL(MAX(SessionId),0) FROM mq.Session")
            # Wait for the session row created by this very process, not a leftover one.
            if ($candidate -gt $initialMaxSession) { $sessionId = $candidate }
        }
        $queueMessages = 0
        $unacked = 0
        try { $qi = Get-QueueInfo; $queueMessages = [int]$qi.messages; $unacked = [int]$qi.messages_unacknowledged } catch { }
        if ($sessionId -gt 0) {
            $committed = [int](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLogBuffer WHERE SessionId = $sessionId")
        } else { $committed = 0 }
        if ($Mode -eq 'A') {
            # No SQL writes: progress is visible only through the broker (acked = queue drained).
            $committed = $expected - $queueMessages
        }
        if ($committed -gt 0 -and $null -eq $firstCommitAt) { $firstCommitAt = $sw.Elapsed.TotalSeconds }
        if ($committed -gt $lastCommitted) { $lastCommitAt = $sw.Elapsed.TotalSeconds }
        $lastCommitted = $committed
        $samples.Add([pscustomobject]@{
            t_sec = [math]::Round($sw.Elapsed.TotalSeconds, 2)
            queue_messages = $queueMessages
            queue_unacked = $unacked
            committed_messages = $committed
        })
        # Ingestion is done when every queue message was committed and the queue is empty
        # for several consecutive samples (the management API is sampled every ~5 s).
        if (-not $ingestDone -and $committed -ge $expected -and $queueMessages -eq 0) { $stable++ } else { $stable = 0 }
        if ($stable -ge 3) { $ingestDone = $true; break }
        if ($samples.Count % 10 -eq 0) {
            Write-Host ("  t={0,5:N0}s queue={1,7} committed={2,7}/{3}" -f $sw.Elapsed.TotalSeconds, $queueMessages, $committed, $expected)
        }
        Start-Sleep -Milliseconds 1000
    }
    if (-not $ingestDone) {
        Write-Warning "Ingestion did not finish within $TimeoutSec s (committed=$lastCommitted/$expected, queue=$queueMessages)"
    }
    # committed_msg_s is measured from process launch to the last observed commit (includes
    # process start-up and the final batch flush). The CreatedAt span is reported separately
    # as the pure consumption window.
    $ingestElapsed = $lastCommitAt
    $activeElapsed = $null
    if ($sessionId -gt 0) {
        $ts = Get-SqlTable "SELECT MIN(CreatedAt) AS FirstAt, MAX(CreatedAt) AS LastAt FROM crs.OrdersLogBuffer WHERE SessionId = $sessionId"
        if ($ts.Rows.Count -gt 0 -and $ts.Rows[0].FirstAt -isnot [DBNull]) {
            $activeElapsed = ([datetime]$ts.Rows[0].LastAt - [datetime]$ts.Rows[0].FirstAt).TotalSeconds
        }
    }
    if ($null -eq $ingestElapsed -or $ingestElapsed -le 0) { $ingestElapsed = $sw.Elapsed.TotalSeconds }
    $ingestCpu = $proc.TotalProcessorTime - $procCpu0
    $sqlCpu = if ($sqlProc) { $sqlProc.TotalProcessorTime - $sqlCpu0 } else { [TimeSpan]::Zero }

    # ETL drain: wait until the buffer has no unprocessed rows and OrdersLog stops growing.
    $drainElapsed = $null
    $ordersFinal = 0
    if ($Mode -eq 'E' -and $ingestDone) {
        $drainSw = [Diagnostics.Stopwatch]::StartNew()
        $prevOrders = -1
        $stableDrain = 0
        while ($drainSw.Elapsed.TotalSeconds -lt $DrainTimeoutSec) {
            $pending = [int](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLogBuffer WHERE [UpdatedAt] = '19000101'")
            $orders = [int](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLog")
            if ($pending -eq 0 -and $orders -eq $prevOrders) { $stableDrain++ } else { $stableDrain = 0 }
            $prevOrders = $orders
            $samples.Add([pscustomobject]@{ t_sec = [math]::Round($sw.Elapsed.TotalSeconds, 2); queue_messages = 0; queue_unacked = 0; committed_messages = $lastCommitted; etl_pending = $pending; orders_log = $orders })
            if ($stableDrain -ge 3) { $drainElapsed = $sw.Elapsed.TotalSeconds; $ordersFinal = $orders; break }
            Start-Sleep -Milliseconds 1000
        }
        if ($null -eq $drainElapsed) { $ordersFinal = [int](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLog") }
    }
    if (-not $proc.HasExited) { Stop-Process -Id $proc.Id -Force }
    $totalElapsed = $sw.Elapsed.TotalSeconds

    $bytesCommitted = 0
    $ordersUnique = 0
    if ($Mode -eq 'A') {
        $bytesCommitted = $datasetBytes * $PublishIterations
    } elseif ($sessionId -gt 0) {
        $bytesCommitted = [long](Invoke-Sql "SELECT ISNULL(SUM(CAST(DATALENGTH(CAST(MessageBody AS varchar(max))) AS bigint)),0) FROM crs.OrdersLogBuffer WHERE SessionId = $sessionId")
        $ordersUnique = [int](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLog")
    }
    $rate = if ($ingestElapsed -gt 0) { $lastCommitted / $ingestElapsed } else { 0 }
    $mbps = if ($ingestElapsed -gt 0) { $bytesCommitted / $ingestElapsed / 1e6 } else { 0 }

    $result = [pscustomobject]@{
        run_id = $runId
        utc_timestamp = $timestamp.ToString('o')
        git_sha = (git -C $repoRoot rev-parse HEAD)
        mode = $Mode
        batch_mode = $BatchMode
        log_level = $LogLevel
        dataset_id = "mq.MessageQueue@$Database"
        dataset_messages = $datasetCount
        dataset_payload_bytes = $datasetBytes
        dataset_avg_message_bytes = [math]::Round($datasetAvg, 1)
        expected_messages = $expected
        committed_messages = $lastCommitted
        committed_payload_bytes = $bytesCommitted
        orders_log_rows = $ordersUnique
        ingest_elapsed_sec = [math]::Round($ingestElapsed, 3)
        first_commit_sec = if ($null -ne $firstCommitAt) { [math]::Round($firstCommitAt, 3) } else { $null }
        consumption_span_sec = if ($null -ne $activeElapsed) { [math]::Round($activeElapsed, 3) } else { $null }
        committed_msg_per_sec = [math]::Round($rate, 1)
        payload_mb_per_sec = [math]::Round($mbps, 2)
        total_elapsed_sec = [math]::Round($totalElapsed, 3)
        etl_drain_sec = if ($null -ne $drainElapsed) { [math]::Round($drainElapsed, 3) } else { $null }
        end_to_end_sec = if ($null -ne $drainElapsed) { [math]::Round($ingestElapsed + $drainElapsed, 3) } else { $null }
        orders_log_final = $ordersFinal
        child_cpu_sec = [math]::Round($ingestCpu.TotalSeconds, 1)
        sql_cpu_sec = [math]::Round($sqlCpu.TotalSeconds, 1)
        sql_cpu_cores_avg = [math]::Round($sqlCpu.TotalSeconds / [math]::Max($ingestElapsed, 0.001), 2)
        child_cpu_cores_avg = [math]::Round($ingestCpu.TotalSeconds / [math]::Max($ingestElapsed, 0.001), 2)
        errors = if ($ingestDone -and ($lastCommitted -ge $expected)) { 0 } else { $expected - $lastCommitted }
        log_file = $runLog
        samples_csv = (Join-Path $resultsDir "$runId-samples.csv")
    }
    $samples | Export-Csv -Path $result.samples_csv -NoTypeInformation -Encoding UTF8
    $result | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $resultsDir "$runId.json") -Encoding UTF8
    Write-Host ("Committed {0}/{1} in {2:N1}s => {3:N0} msg/s, {4:N2} MB/s, ETL drain {5}" -f `
        $lastCommitted, $expected, $ingestElapsed, $rate, $mbps, $(if ($null -ne $drainElapsed) { "$([math]::Round($drainElapsed,1))s" } else { 'n/a' })) -ForegroundColor Green
    $runs += $result
}

$runs | Export-Csv -Path (Join-Path $resultsDir ("summary-{0}.csv" -f (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ'))) -NoTypeInformation -Encoding UTF8
$runs | Format-Table run_id, mode, batch_mode, log_level, committed_messages, ingest_elapsed_sec, committed_msg_per_sec, payload_mb_per_sec, etl_drain_sec -AutoSize
