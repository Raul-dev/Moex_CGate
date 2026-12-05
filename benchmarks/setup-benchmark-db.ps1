<#
.SYNOPSIS
    Creates/prepares the isolated benchmark database and RabbitMQ test queue.

.DESCRIPTION
    The benchmark must never run against the production CGate database or queue.
    This script:
      1. optionally restores a copy of CGate into CGatePerf (COPY_ONLY backup),
      2. truncates only the benchmark tables in that copy,
      3. applies the repository version of crs.load_OrdersLog (20k ETL batches),
      4. ensures the dedicated *_TEST RabbitMQ queue exists.

    The source database is only read (BACKUP WITH COPY_ONLY); it is never modified.

.EXAMPLE
    .\setup-benchmark-db.ps1 -Recreate
    .\setup-benchmark-db.ps1 -SkipCreate
#>
[CmdletBinding()]
param(
    [string]$Server = 'localhost',
    [string]$SourceDatabase = 'CGate',
    [string]$BenchmarkDatabase = 'CGatePerf',
    [string]$Queue = 'Cgate_FORTS_TRADE_REPL_TEST',
    [string]$SqlUser = 'CGateUser',
    [string]$SqlPassword = 'MyPassword321!',
    [string]$RabbitUser = 'admin',
    [string]$RabbitPassword = 'admin',
    [bool]$IntegratedSecurity = $true,
    [string]$BackupFile = '',
    [switch]$Recreate,
    [switch]$SkipCreate
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
if ($BenchmarkDatabase -eq $SourceDatabase) { throw "Benchmark database must differ from the source database." }
if ($Queue -notmatch 'TEST') { throw "Benchmark queue name must contain TEST." }

Add-Type -AssemblyName System.Data
function New-Connection([string]$database) {
    $cs = if ($IntegratedSecurity) {
        "Server=$Server;Database=$database;Integrated Security=true;TrustServerCertificate=true;Encrypt=false;MultipleActiveResultSets=true"
    } else {
        "Server=$Server;Database=$database;User Id=$SqlUser;Password=$SqlPassword;TrustServerCertificate=true;Encrypt=false;MultipleActiveResultSets=true"
    }
    return New-Object System.Data.SqlClient.SqlConnection $cs
}
function Invoke-Sql([string]$database, [string]$sql, [int]$timeout = 1800) {
    $conn = New-Connection $database
    try {
        $conn.Open(); $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = $timeout
        return $cmd.ExecuteScalar()
    } finally { $conn.Dispose() }
}
function Get-Table([string]$database, [string]$sql, [int]$timeout = 1800) {
    $conn = New-Connection $database
    try {
        $conn.Open(); $cmd = $conn.CreateCommand(); $cmd.CommandText = $sql; $cmd.CommandTimeout = $timeout
        $da = New-Object System.Data.SqlClient.SqlDataAdapter $cmd
        $dt = New-Object System.Data.DataTable
        [void]$da.Fill($dt)
        return ,$dt
    } finally { $conn.Dispose() }
}

$exists = [int](Invoke-Sql 'master' "SELECT COUNT(*) FROM sys.databases WHERE name = N'$BenchmarkDatabase'")
if ($Recreate -or ($exists -eq 0 -and -not $SkipCreate)) {
    if ($exists -eq 1) {
        Write-Host "Dropping existing $BenchmarkDatabase ..."
        Invoke-Sql 'master' "ALTER DATABASE [$BenchmarkDatabase] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [$BenchmarkDatabase];"
    }

    $backupDir = [string](Invoke-Sql 'master' "SELECT CAST(SERVERPROPERTY('InstanceDefaultBackupPath') AS nvarchar(400))").Trim()
    if (-not $BackupFile) { $BackupFile = Join-Path $backupDir "$($SourceDatabase)_benchmark_base.bak" }
    Write-Host "Backing up $SourceDatabase to $BackupFile (COPY_ONLY) ..."
    Invoke-Sql 'master' "BACKUP DATABASE [$SourceDatabase] TO DISK = N'$BackupFile' WITH COPY_ONLY, COMPRESSION, INIT, STATS = 10;"

    $files = Get-Table 'master' "RESTORE FILELISTONLY FROM DISK = N'$BackupFile'"
    $dataDir = [string](Invoke-Sql 'master' "SELECT CAST(SERVERPROPERTY('InstanceDefaultDataPath') AS nvarchar(400))").Trim()
    $moves = New-Object System.Collections.Generic.List[string]
    $suffix = @{ 'D' = '.mdf'; 'L' = '_log.ldf'; 'S' = '_filestream.mdf' }
    $i = 0
    foreach ($row in $files.Rows) {
        $logical = [string]$row.LogicalName
        $type = [string]$row.Type
        $ext = if ($suffix.ContainsKey($type)) { $suffix[$type] } else { "_$i.dat" }
        $target = Join-Path $dataDir ("{0}_{1}{2}" -f $BenchmarkDatabase, $i, $ext)
        $moves.Add("MOVE N'$logical' TO N'$target'")
        $i++
    }
    Write-Host "Restoring $BenchmarkDatabase ..."
    Invoke-Sql 'master' "RESTORE DATABASE [$BenchmarkDatabase] FROM DISK = N'$BackupFile' WITH REPLACE, STATS = 10, $($moves -join ', ');"
}

Write-Host "Preparing benchmark tables in $BenchmarkDatabase ..."
Invoke-Sql $BenchmarkDatabase "TRUNCATE TABLE crs.OrdersLogBuffer; TRUNCATE TABLE crs.OrdersLog; DELETE FROM mq.SessionLog; DELETE FROM mq.Session;"

Write-Host "Applying crs.load_OrdersLog (20k ETL batches) from the repository source ..."
$procFile = Join-Path $repoRoot 'src\dbprojects\dbmssql\CGate\crs\Stored Procedures\load_OrdersLog.sql'
$procSql = (Get-Content $procFile -Raw) -replace '(?i)CREATE(\s+)PROCEDURE', 'ALTER$1PROCEDURE'
$conn = New-Connection $BenchmarkDatabase
try {
    $conn.Open()
    $cmd = $conn.CreateCommand(); $cmd.CommandText = $procSql; $cmd.CommandTimeout = 300
    [void]$cmd.ExecuteNonQuery()
} finally { $conn.Dispose() }

Write-Host "Ensuring RabbitMQ test queue $Queue ..."
$auth = @{ Authorization = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::ASCII.GetBytes("${RabbitUser}:${RabbitPassword}")) }
$queueUri = 'http://localhost:15672/api/queues/%2F/' + [uri]::EscapeDataString($Queue)
try {
    Invoke-RestMethod -Uri $queueUri -Headers $auth -TimeoutSec 10 | Out-Null
} catch {
    $body = @{ durable = $true; auto_delete = $false; arguments = @{} } | ConvertTo-Json
    Invoke-RestMethod -Method Put -Uri $queueUri -Headers $auth -ContentType 'application/json' -Body $body | Out-Null
}

$rows = [int](Invoke-Sql $BenchmarkDatabase "SELECT COUNT(*) FROM mq.MessageQueue")
Write-Host "Ready: database=$BenchmarkDatabase, queue=$Queue, dataset=$rows messages."
Write-Host "Run the benchmark:"
Write-Host "  .\benchmark.ps1 -Mode E -Repeat 3 -Database $BenchmarkDatabase -Queue $Queue"
