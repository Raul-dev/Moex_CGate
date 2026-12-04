# Reproducible benchmark: RabbitMQ -> MQ -> SQL buffer -> ETL

This directory contains the benchmark harness used to investigate and fix the 2026
performance regression of `MQ.exe GetMsg`. It measures the real production path
(RabbitMQ subscription, batch buffer insert, parallel ETL), not a synthetic copy.

Quick entry point from the repository root:

```powershell
.\start_benchmark.ps1
```

It creates `CGatePerf`/the test queue if needed, runs three full E runs and exits with
code 0 only when the median is at least 7 291 msg/s (see the verdict JSON in `results/`).

## 1. Safety rules

- Never run it against the production `CGate` database or the production queue.
- The target database must be a **copy** (`CGatePerf` by default).
- The queue name must contain `TEST`; the scripts refuse other names.
- The harness purges the test queue and truncates `crs.OrdersLog`,
  `crs.OrdersLogBuffer`, and the session tables in the copy only.
- `setup-benchmark-db.ps1` backs up the source with `COPY_ONLY`; it never writes to it.

## 2. Prerequisites

- SQL Server 2022 with a restored copy of `CGate` (or enough rights to create it).
- RabbitMQ 4.x with management plugin (`http://localhost:15672`), test queue created.
- .NET SDK 10+; Release build of the console app:

```powershell
dotnet build .\src\services\mq\MQ\MQ.csproj -c Release
```

## 3. Prepare the isolated stand

```powershell
# one-time (backup + restore + truncate + apply repository ETL procedure + create queue)
.\benchmarks\setup-benchmark-db.ps1 -Recreate

# afterwards, just reset the benchmark tables
.\benchmarks\setup-benchmark-db.ps1 -SkipCreate
```

The dataset is the fixed `mq.MessageQueue` content of the copied database
(currently **239,315 messages**, **1,722,255,452 payload bytes**, average **7,196 B**).
It is published to the test queue before every run by `MQ.exe SendMsg`.

## 4. Benchmark modes

| ID | Command | What it isolates |
|---|---|---|
| A | `.\benchmark.ps1 -Mode A -Repeat 1` | RabbitMQ transport + decode + ACK, **no SQL** (`--diagnostic-no-sql`) |
| C | `.\benchmark.ps1 -Mode C -Repeat 1` | Buffer load + commits, ETL stopped (`-g bufferonly`) |
| E | `.\benchmark.ps1 -Mode E -Repeat 3` | Full mode: RabbitMQ -> buffer -> parallel ETL (acceptance) |

The main acceptance command (production defaults: batch mode, Information logging,
500 ms flush, 20k ETL batches, synchronous SQL on the dedicated threads):

```powershell
.\benchmark.ps1 -Mode E -Repeat 3 -Database CGatePerf -Queue Cgate_FORTS_TRADE_REPL_TEST -RunLabel final
```

Useful A/B switches (all are explicit CLI options, no source edits):

| Option | Meaning |
|---|---|
| `--multiple-messages true/false` (`-m`) | Batch buffer insert vs one INSERT per message |
| `--bulk-flush-ms N` | Buffer flush interval (default 500) |
| `--prefetch N` | RabbitMQ prefetch/QoS (default 20000) |
| `--etl-pause-ms N` | Pause between ETL calls (default 1000) |
| `--diagnostic-no-sql` | Diagnostic only: consume + ACK without SQL |

To compare an old build, pass `-LegacyCli` and `-MqExePath <path to old MQ.exe>`.

## 5. What is measured

The harness starts `MQ.exe GetMsg` as a child process, publishes the dataset, samples the
RabbitMQ management API and SQL every second, and writes:

- `results/<run>-samples.csv` — raw queue depth, unacked, committed messages, ETL backlog;
- `results/<run>.json` — summary (run id, git SHA, commit rate, payload MB/s, drain time);
- `results/logs/<run>-*.log` — child stdout/stderr.

Formulas:

```
ingest_elapsed_sec = process start .. last observed commit (includes start-up)
committed_msg_s    = committed unique messages / ingest_elapsed_sec
payload_MB_s       = committed payload bytes  / ingest_elapsed_sec / 1_000_000   (decimal MB)
end_to_end_sec     = ingest_elapsed_sec + ETL drain time
```

`payload bytes` are UTF-8 bytes of `MessageBody` (the historical README also counts bytes,
not UTF-16 characters). Run at least 3 times and report the median, min and max.

## 6. Dataset caveat

The historical 28.11.2024 test used 517,728 messages of average 6,607 B (README). The
available local dataset is a snapshot of `mq.MessageQueue`: 238-239k messages of 7,196 B.
It is not identical to the 2024 dataset, so **message/s numbers are comparable but not
formally identical**; payload MB/s is the more stable comparison. The historical exact
build is not in Git (the first commit is 2024-12-06); the closest revision with the batch
path is `1284fb5` (2024-12-15), but it targets .NET 9 and the old schema (`msgqueue`) and
does not run against the current database.

## 7. Stability test

```powershell
dotnet build .\benchmarks\LoadGenerator\LoadGenerator.csproj -c Release
.\benchmarks\stability-test.ps1 -DurationSec 600 -Rate 7000 -RunLabel stability-10min
```

`LoadGenerator` republishes the dataset continuously at a target rate with fresh
`MessageId`s while the consumer runs; the script reports sustained rate, maximum queue
depth, maximum ETL backlog, first/second half backlog and consumer memory.

## 8. Reference results (this stand)

| Configuration | Median msg/s | MB/s | ETL drain, s | Runs |
|---|---:|---:|---:|---|
| Original build (batch off, Debug logging) | 1,558 | 11.2 | 166 | 1 |
| Final defaults (batch on, Information, 500 ms, 20k ETL, sync SQL) | 8,189 | 58.9 | 53 | 3 |

See `docs/performance-regression-report.md` for the full hypothesis table and A/B data.
