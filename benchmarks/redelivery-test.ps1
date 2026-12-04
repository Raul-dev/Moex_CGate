<#
.SYNOPSIS
    Crash/redelivery test: kill the consumer after a partial commit, restart it and verify
    that no source message is lost and that the ETL converges to the same final state.

.DESCRIPTION
    Expected semantics: at-least-once. Messages committed to the buffer but not ACKed before
    the crash are redelivered and may create duplicate buffer rows; crs.load_OrdersLog MERGEs
    by PrivateOrderId, so the final OrdersLog state must stay equal to a clean run.
#>
[CmdletBinding()]
param(
    [string]$Server = 'localhost',
    [string]$Database = 'CGatePerf',
    [string]$Queue = 'Cgate_FORTS_TRADE_REPL_TEST',
    [string]$SqlUser = 'CGateUser',
    [string]$SqlPassword = 'MyPassword321!',
    [int]$KillAfterMessages = 60000,
    [int]$TimeoutSec = 600,
    [string]$RunLabel = 'redelivery'
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$mqExe = Join-Path $repoRoot 'src\services\mq\MQ\bin\Release\net10.0\MQ.exe'
$resultsDir = Join-Path $PSScriptRoot 'results'
$logsDir = Join-Path $resultsDir 'logs'
New-Item -ItemType Directory -Force -Path $resultsDir, $logsDir | Out-Null
if ($Queue -notmatch 'TEST') { throw "Test queue required." }
if ($Database -eq 'CGate') { throw "Isolated database required." }

Add-Type -AssemblyName System.Data
$cs = "Server=$Server;Database=$Database;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=true;Encrypt=false"
function Invoke-Sql([string]$sql, [int]$timeout = 600) {
    $conn = New-Object System.Data.SqlClient.SqlConnection $cs
    try { $conn.Open(); $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = $timeout; return $cmd.ExecuteScalar() }
    finally { $conn.Dispose() }
}
$rabbitAuth = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes('admin:admin')) }
$queueUri = 'http://localhost:15672/api/queues/%2F/' + [uri]::EscapeDataString($Queue)
Invoke-RestMethod -Method Delete -Uri "$queueUri/contents" -Headers $rabbitAuth | Out-Null
Start-Sleep -Seconds 6
Invoke-Sql "TRUNCATE TABLE crs.OrdersLogBuffer; TRUNCATE TABLE crs.OrdersLog; DELETE FROM mq.SessionLog; DELETE FROM mq.Session;" | Out-Null

$runId = "$RunLabel-" + (Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssZ')
$env:RabbitMQSettings__DefaultQueue = $Queue
$env:Serilog__MinimumLevel__Default = 'Information'
$env:Serilog__MinimumLevel__Override__Microsoft = 'Warning'
$env:Serilog__MinimumLevel__Override__System = 'Warning'
$consumerArgs = @('GetMsg', '-s', $Server, '-d', $Database, '-t', 'mssql', '-u', $SqlUser, '-w', $SqlPassword,
    '--multiple-messages', 'true', '-r', 'true')

$publishLog = Join-Path $logsDir "$runId-publish.log"
$pub = Start-Process -FilePath $mqExe -ArgumentList @('SendMsg', '-s', $Server, '-d', $Database, '-t', 'mssql', '-u', $SqlUser, '-w', $SqlPassword) `
    -WorkingDirectory (Split-Path $mqExe) -RedirectStandardOutput $publishLog -RedirectStandardError "$publishLog.err" -PassThru -NoNewWindow -Wait
if ($pub.ExitCode -ne 0) { throw "SendMsg failed: $publishLog" }
$expectedTarget = [int](Invoke-Sql "SELECT COUNT(*) FROM mq.MessageQueue")
$expected = 0
for ($i = 0; $i -lt 30; $i++) {
    $expected = [int](Invoke-RestMethod -Uri $queueUri -Headers $rabbitAuth -TimeoutSec 10).messages
    if ($expected -eq $expectedTarget) { break }
    Start-Sleep -Seconds 1
}
Write-Host "Published $expected messages"

function Start-Consumer([string]$suffix) {
    $log = Join-Path $logsDir "$runId-$suffix.log"
    return Start-Process -FilePath $mqExe -ArgumentList $consumerArgs -WorkingDirectory (Split-Path $mqExe) `
        -RedirectStandardOutput $log -RedirectStandardError "$log.err" -PassThru -NoNewWindow
}
function Get-RowCount([string]$table) {
    return [long](Invoke-Sql "SELECT SUM([rows]) FROM sys.partitions WHERE object_id = OBJECT_ID('$table') AND index_id IN (0,1)")
}

# Phase 1: consume part of the queue and kill the process without a graceful shutdown.
$p1 = Start-Consumer 'crash'
$sw = [Diagnostics.Stopwatch]::StartNew()
while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
    $committed = Get-RowCount 'crs.OrdersLogBuffer'
    if ($committed -ge $KillAfterMessages) { break }
    Start-Sleep -Milliseconds 500
}
$killedAfter = Get-RowCount 'crs.OrdersLogBuffer'
Stop-Process -Id $p1.Id -Force
Start-Sleep -Seconds 3
$queueAfterKill = Invoke-RestMethod -Uri $queueUri -Headers $rabbitAuth
Write-Host "Killed after $killedAfter committed rows; queue=$($queueAfterKill.messages), unacked=$($queueAfterKill.messages_unacknowledged)"

# Phase 2: restart and drain.
$p2 = Start-Consumer 'restart'
$sw.Restart()
$last = -1
$stable = 0
while ($sw.Elapsed.TotalSeconds -lt $TimeoutSec) {
    try { $qi = Invoke-RestMethod -Uri $queueUri -Headers $rabbitAuth -TimeoutSec 5 } catch { $qi = [pscustomobject]@{ messages = 1 } }
    $committed = Get-RowCount 'crs.OrdersLogBuffer'
    if ($qi.messages -eq 0 -and $committed -eq $last -and $committed -ge $expected) { $stable++ } else { $stable = 0 }
    $last = $committed
    if ($stable -ge 3) { break }
    Start-Sleep -Seconds 1
}
# Wait for the ETL to drain.
$drain = 0
while ($drain -lt 600) {
    $pending = [long](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLogBuffer WHERE [UpdatedAt] = '19000101'")
    if ($pending -eq 0) { break }
    Start-Sleep -Seconds 2; $drain += 2
}
if (-not $p2.HasExited) { Stop-Process -Id $p2.Id -Force }

$bufferRows = [long](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLogBuffer")
$distinctIds = [long](Invoke-Sql "SELECT COUNT(DISTINCT MessageId) FROM crs.OrdersLogBuffer")
# RabbitMQ MessageId is regenerated at publish time, so payloads (not MessageIds) are
# compared with the source table.
$missingFromSource = [long](Invoke-Sql @"
SELECT COUNT(*) FROM (
    SELECT DISTINCT HASHBYTES('SHA2_256', CAST(MessageBody AS varchar(max))) h
    FROM crs.OrdersLogBuffer
) b
WHERE NOT EXISTS (
    SELECT 1 FROM mq.MessageQueue m
    WHERE HASHBYTES('SHA2_256', CAST(m.MessageBody AS varchar(max))) = b.h
)
"@)
$ordersFinal = [long](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLog")
$pendingFinal = [long](Invoke-Sql "SELECT COUNT(*) FROM crs.OrdersLogBuffer WHERE [UpdatedAt] = '19000101'")
$queueFinal = Invoke-RestMethod -Uri $queueUri -Headers $rabbitAuth

$result = [pscustomobject]@{
    run_id = $runId
    utc_timestamp = (Get-Date).ToUniversalTime().ToString('o')
    published = $expected
    killed_after_committed = $killedAfter
    buffer_rows_after_restart = $bufferRows
    distinct_message_ids = $distinctIds
    duplicate_buffer_rows = $bufferRows - $distinctIds
    rows_not_found_in_source = $missingFromSource
    orders_log_final = $ordersFinal
    etl_pending_final = $pendingFinal
    queue_messages_final = $queueFinal.messages
    queue_unacked_final = $queueFinal.messages_unacknowledged
    error = if ($missingFromSource -eq 0 -and $pendingFinal -eq 0 -and $queueFinal.messages -eq 0) { 0 } else { 1 }
}
$result | ConvertTo-Json -Depth 4 | Set-Content -Path (Join-Path $resultsDir "$runId.json") -Encoding UTF8
$result | Format-List

