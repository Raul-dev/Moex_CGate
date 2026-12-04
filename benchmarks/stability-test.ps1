<#
.SYNOPSIS
    10+ minute stability / sustained-load test for the MQ ingestion path.

.DESCRIPTION
    Starts the real GetMsg consumer and a continuous publisher (benchmarks/LoadGenerator)
    that republishes the fixed mq.MessageQueue dataset at a target rate with fresh message
    ids. Samples queue depth, committed rows, ETL backlog and process memory, then waits for
    a full drain. Writes raw samples and a summary JSON under benchmarks/results/.

.EXAMPLE
    .\stability-test.ps1 -DurationSec 600 -Rate 7000 -RunLabel stability-10min
#>
[CmdletBinding()]
param(
    [string]$Server = 'localhost',
    [string]$Database = 'CGatePerf',
    [string]$Queue = 'Cgate_FORTS_TRADE_REPL_TEST',
    [string]$SqlUser = 'CGateUser',
    [string]$SqlPassword = 'MyPassword321!',
    [int]$Rate = 7000,
    [int]$DurationSec = 600,
    [int]$DrainTimeoutSec = 600,
    [string]$RunLabel = 'stability'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$mqExe = Join-Path $repoRoot 'src\services\mq\MQ\bin\Release\net10.0\MQ.exe'
$generatorExe = Join-Path $PSScriptRoot 'LoadGenerator\bin\Release\net10.0\LoadGenerator.exe'
$resultsDir = Join-Path $PSScriptRoot 'results'
$logsDir = Join-Path $resultsDir 'logs'
New-Item -ItemType Directory -Force -Path $resultsDir, $logsDir | Out-Null
foreach ($exe in @($mqExe, $generatorExe)) {
    if (-not (Test-Path $exe)) { throw "Executable not found: $exe. Build the benchmark projects first." }
}
if ($Queue -notmatch 'TEST') { throw "Refusing to use non-test queue '$Queue'." }
if ($Database -eq 'CGate') { throw "Refusing to run against the production CGate database." }

Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=true;Encrypt=false;MultipleActiveResultSets=true"
function Invoke-Sql([string]$sql, [int]$timeout = 300) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try {
        $conn.Open(); $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = $timeout
        return $cmd.ExecuteScalar()
    } finally { $conn.Dispose() }
}
$rabbitAuth = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes('admin:admin')) }
$queueEncoded = [uri]::EscapeDataString('/') + '/' + [uri]::EscapeDataString($Queue)
$queueUri = "http://localhost:15672/api/queues/$queueEncoded"

Invoke-RestMethod -Method Delete -Uri "$queueUri/contents" -Headers $rabbitAuth -TimeoutSec 30 | Out-Null
Invoke-Sql "TRUNCATE TABLE crs.OrdersLogBuffer; TRUNCATE TABLE crs.OrdersLog;" | Out-Null

$runId = "$RunLabel-" + (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
$consumerLog = Join-Path $logsDir "$runId-consumer.log"
$generatorLog = Join-Path $logsDir "$runId-generator.log"

$env:RabbitMQSettings__DefaultQueue = $Queue
$env:Serilog__MinimumLevel__Default = 'Information'
$env:Serilog__MinimumLevel__Override__Microsoft = 'Warning'
$env:Serilog__MinimumLevel__Override__System = 'Warning'

$initialMaxSession = [long](Invoke-Sql "SELECT ISNULL(MAX(SessionId),0) FROM mq.Session")
$consumerArgs = @('GetMsg', '-s', $Server, '-d', $Database, '-t', 'mssql', '-u', $SqlUser, '-w', $SqlPassword,
    '--multiple-messages', 'true', '-r', 'true')
$sw = [Diagnostics.Stopwatch]::StartNew()
$consumer = Start-Process -FilePath $mqExe -ArgumentList $consumerArgs -WorkingDirectory (Split-Path $mqExe) `
    -RedirectStandardOutput $consumerLog -RedirectStandardError "$consumerLog.err" -PassThru -NoNewWindow

$sessionId = 0
for ($i = 0; $i -lt 30 -and $sessionId -eq 0; $i++) {
    Start-Sleep -Milliseconds 500
    $candidate = [long](Invoke-Sql "SELECT ISNULL(MAX(SessionId),0) FROM mq.Session")
    if ($candidate -gt $initialMaxSession) { $sessionId = $candidate }
}
if ($sessionId -eq 0) { Stop-Process -Id $consumer.Id -Force; throw "Consumer did not create a session." }

$generatorConnection = "Server=$Server;Database=$Database;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=true;Encrypt=false"
$generatorArgs = @('--connection', "`"$generatorConnection`"",
    '--queue', $Queue, '--rate', $Rate, '--duration', $DurationSec)
$generator = Start-Process -FilePath $generatorExe -ArgumentList $generatorArgs -WorkingDirectory (Split-Path $generatorExe) `
    -RedirectStandardOutput $generatorLog -RedirectStandardError "$generatorLog.err" -PassThru -NoNewWindow

$samples = New-Object System.Collections.Generic.List[object]
$maxQueue = 0
$maxPending = 0
$maxMemoryMb = 0
$queryPending = "SELECT COUNT(*) FROM crs.OrdersLogBuffer WHERE [UpdatedAt] = '19000101'"
$queryRows = @"
SELECT SUM([rows]) FROM sys.partitions
WHERE object_id = OBJECT_ID('crs.OrdersLogBuffer') AND index_id IN (0,1)
"@
$queryOrderRows = @"
SELECT SUM([rows]) FROM sys.partitions
WHERE object_id = OBJECT_ID('crs.OrdersLog') AND index_id IN (0,1)
"@
$querySessionRows = @"
SELECT SUM([rows]) FROM sys.partitions
WHERE object_id = OBJECT_ID('crs.OrdersLogBuffer') AND index_id IN (0,1)
"@
$lastQueue = [pscustomobject]@{ messages = 0; messages_unacknowledged = 0 }
$lastPending = 0
$sampleIndex = 0
$SampleSec = 5

function Get-QueueInfoSafe {
    try {
        return Invoke-RestMethod -Uri $queueUri -Headers $rabbitAuth -TimeoutSec 4
    } catch {
        return $lastQueue
    }
}

while (-not $generator.HasExited) {
    $qi = Get-QueueInfoSafe
    $lastQueue = $qi
    # Row counts from partition statistics avoid a 4M-row scan on every sample.
    $committed = [long](Invoke-Sql $queryRows)
    $orders = [long](Invoke-Sql $queryOrderRows)
    if ($sampleIndex % 6 -eq 0) {
        $lastPending = [long](Invoke-Sql $queryPending)
    }
    $pending = $lastPending
    $consumer.Refresh()
    $memMb = [math]::Round($consumer.WorkingSet64 / 1MB, 1)
    $maxQueue = [math]::Max($maxQueue, [int]$qi.messages)
    $maxPending = [math]::Max($maxPending, $pending)
    $maxMemoryMb = [math]::Max($maxMemoryMb, $memMb)
    $samples.Add([pscustomobject]@{
        t_sec = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        queue_messages = [int]$qi.messages
        queue_unacked = [int]$qi.messages_unacknowledged
        committed_messages = $committed
        etl_pending = $pending
        orders_log = $orders
        consumer_memory_mb = $memMb
    })
    $sampleIndex++
    Start-Sleep -Seconds $SampleSec
}

# Input finished: let the consumer drain the queue and the ETL drain the buffer.
$drainSw = [Diagnostics.Stopwatch]::StartNew()
$stable = 0
$prevPending = -1
while ($drainSw.Elapsed.TotalSeconds -lt $DrainTimeoutSec) {
    $qi = Get-QueueInfoSafe
    $lastQueue = $qi
    $pending = [long](Invoke-Sql $queryPending)
    $committed = [long](Invoke-Sql $queryRows)
    $orders = [long](Invoke-Sql $queryOrderRows)
    $consumer.Refresh()
    $memMb = [math]::Round($consumer.WorkingSet64 / 1MB, 1)
    $maxQueue = [math]::Max($maxQueue, [int]$qi.messages)
    $maxMemoryMb = [math]::Max($maxMemoryMb, $memMb)
    $samples.Add([pscustomobject]@{
        t_sec = [math]::Round($sw.Elapsed.TotalSeconds, 1)
        queue_messages = [int]$qi.messages
        queue_unacked = [int]$qi.messages_unacknowledged
        committed_messages = $committed
        etl_pending = $pending
        orders_log = $orders
        consumer_memory_mb = $memMb
    })
    if ($qi.messages -eq 0 -and $pending -eq 0 -and $pending -eq $prevPending) { $stable++ } else { $stable = 0 }
    $prevPending = $pending
    if ($stable -ge 3) { break }
    Start-Sleep -Seconds 5
}

if (-not $consumer.HasExited) { Stop-Process -Id $consumer.Id -Force }
$totalElapsed = $sw.Elapsed.TotalSeconds
$finalCommitted = [long](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLogBuffer WHERE SessionId = $sessionId")
$finalPending = [long](Invoke-Sql $queryPending)
$finalOrders = [long](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLog")

# Throughput over the sustained window: first and last commit timestamps.
$window = Invoke-Sql "SELECT DATEDIFF_BIG(millisecond, MIN(CreatedAt), MAX(CreatedAt)) / 1000.0 FROM crs.OrdersLogBuffer WHERE SessionId = $sessionId"
$sustainedRate = if ($window -and $window -isnot [DBNull] -and [double]$window -gt 0) { $finalCommitted / [double]$window } else { 0 }
$backlogSamples = $samples | Where-Object { $_.committed_messages -gt 0 }
$half = [int]($backlogSamples.Count / 2)
$firstHalfMaxQueue = if ($half -gt 0) { ($backlogSamples[0..($half - 1)] | Measure-Object queue_messages -Maximum).Maximum } else { 0 }
$secondHalfMaxQueue = if ($half -gt 0) { ($backlogSamples[$half..($backlogSamples.Count - 1)] | Measure-Object queue_messages -Maximum).Maximum } else { 0 }

$result = [pscustomobject]@{
    run_id = $runId
    utc_timestamp = (Get-Date).ToUniversalTime().ToString('o')
    git_sha = (git -C $repoRoot rev-parse HEAD)
    mode = 'E-stability'
    target_rate = $Rate
    duration_sec = $DurationSec
    total_elapsed_sec = [math]::Round($totalElapsed, 1)
    committed_messages = $finalCommitted
    etl_pending_final = $finalPending
    orders_log_final = $finalOrders
    sustained_msg_per_sec = [math]::Round($sustainedRate, 1)
    max_queue_depth = $maxQueue
    max_etl_pending = $maxPending
    first_half_max_queue = $firstHalfMaxQueue
    second_half_max_queue = $secondHalfMaxQueue
    max_consumer_memory_mb = $maxMemoryMb
    errors = 0
    samples_csv = (Join-Path $resultsDir "$runId-samples.csv")
    consumer_log = $consumerLog
    generator_log = $generatorLog
}
$samples | Export-Csv -Path $result.samples_csv -NoTypeInformation -Encoding UTF8
$result | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $resultsDir "$runId.json") -Encoding UTF8
$result | Format-List


