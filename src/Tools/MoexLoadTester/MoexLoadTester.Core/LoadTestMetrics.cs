using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading;

namespace MoexLoadTester.Core;

/// <summary>Потокобезопасные счётчики прогона.</summary>
public sealed class LoadTestMetrics
{
    private long _sent;
    private long _acked;
    private long _nacked;
    private long _failed;
    private long _bytes;
    private long _startedAt = Stopwatch.GetTimestamp();
    private long _stoppedAt;
    private long _ackedWatermark;
    private readonly ConcurrentDictionary<ulong, long> _pendingSamples = new();
    private readonly ConcurrentQueue<double> _latenciesMs = new();

    public long Sent => Interlocked.Read(ref _sent);
    public long Acked => Interlocked.Read(ref _acked);
    public long Nacked => Interlocked.Read(ref _nacked);
    public long Failed => Interlocked.Read(ref _failed);
    public long Bytes => Interlocked.Read(ref _bytes);

    public void Start()
    {
        _startedAt = Stopwatch.GetTimestamp();
        _stoppedAt = 0;
    }

    public void Stop() => _stoppedAt = Stopwatch.GetTimestamp();

    public double ElapsedSeconds
    {
        get
        {
            var end = _stoppedAt == 0 ? Stopwatch.GetTimestamp() : _stoppedAt;
            return (end - _startedAt) / (double)Stopwatch.Frequency;
        }
    }

    public void OnSent(int size)
    {
        Interlocked.Increment(ref _sent);
        Interlocked.Add(ref _bytes, size);
    }

    public void OnAck() => Interlocked.Increment(ref _acked);
    public void OnNack() => Interlocked.Increment(ref _nacked);
    public void OnFailed() => Interlocked.Increment(ref _failed);

    public void TrackSample(ulong tag) => _pendingSamples[tag] = Stopwatch.GetTimestamp();

    public void OnAcks(ulong deliveryTag, bool multiple)
    {
        if (multiple)
        {
            var prev = Interlocked.Read(ref _ackedWatermark);
            if ((long)deliveryTag > prev)
            {
                Interlocked.Add(ref _acked, (long)deliveryTag - prev);
                Interlocked.Exchange(ref _ackedWatermark, (long)deliveryTag);
            }
        }
        else
        {
            Interlocked.Increment(ref _acked);
            if ((long)deliveryTag > Interlocked.Read(ref _ackedWatermark))
                Interlocked.Exchange(ref _ackedWatermark, (long)deliveryTag);
        }

        if (_pendingSamples.IsEmpty) return;

        var now = Stopwatch.GetTimestamp();
        var tags = multiple
            ? _pendingSamples.Keys.Where(k => k <= deliveryTag).ToArray()
            : new[] { deliveryTag };

        foreach (var tag in tags)
        {
            if (!_pendingSamples.TryRemove(tag, out var published)) continue;
            var ms = (now - published) * 1000.0 / Stopwatch.Frequency;
            _latenciesMs.Enqueue(ms);
            while (_latenciesMs.Count > 4096 && _latenciesMs.TryDequeue(out _)) { }
        }
    }

    public void ClearSamples()
    {
        _pendingSamples.Clear();
        while (_latenciesMs.TryDequeue(out _)) { }
    }

    public LoadTestSnapshot Snapshot(string state)
    {
        var arr = _latenciesMs.ToArray();
        Array.Sort(arr);

        return new LoadTestSnapshot
        {
            State = state,
            ElapsedSeconds = ElapsedSeconds,
            Sent = Sent,
            Acked = Acked,
            Nacked = Nacked,
            Failed = Failed,
            Bytes = Bytes,
            MessagesPerSecond = ElapsedSeconds > 0 ? Sent / ElapsedSeconds : 0,
            LatencySamples = arr.Length,
            LatencyP50Ms = arr.Length == 0 ? 0 : Percentile(arr, 0.50),
            LatencyP95Ms = arr.Length == 0 ? 0 : Percentile(arr, 0.95),
            LatencyMaxMs = arr.Length == 0 ? 0 : arr[^1],
        };
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 0) return 0;
        var idx = (int)Math.Clamp(Math.Ceiling(p * sorted.Length) - 1, 0, sorted.Length - 1);
        return sorted[idx];
    }
}

public sealed class LoadTestSnapshot
{
    public string State { get; init; } = "idle";
    public double ElapsedSeconds { get; init; }
    public long Sent { get; init; }
    public long Acked { get; init; }
    public long Nacked { get; init; }
    public long Failed { get; init; }
    public long Bytes { get; init; }
    public double MessagesPerSecond { get; init; }
    public int LatencySamples { get; init; }
    public double LatencyP50Ms { get; init; }
    public double LatencyP95Ms { get; init; }
    public double LatencyMaxMs { get; init; }

    public override string ToString() =>
        $"state={State} t={ElapsedSeconds:F1}s sent={Sent} acked={Acked} nacked={Nacked} failed={Failed} " +
        $"rate={MessagesPerSecond:F1}/s p50={LatencyP50Ms:F1}ms p95={LatencyP95Ms:F1}ms";
}
