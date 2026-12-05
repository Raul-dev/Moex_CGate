using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using RabbitMQ.Client;

namespace MoexLoadTester.Core;

/// <summary>
/// Один прогон публикации: загрузка фиксированного набора сообщений из CGate,
/// планировщик темпа, пул публикаторов и метрики. Единица темпа — сообщение.
/// </summary>
public sealed class LoadTestSession : IDisposable
{
    private readonly LoadTestOptions _options;
    private readonly LoadTestMetrics _metrics = new();
    private readonly List<Task> _tasks = new();
    private IReadOnlyList<MqMessage> _messages = Array.Empty<MqMessage>();
    private CancellationTokenSource? _cts;
    private MqMessagePublisher? _publisher;
    private long _sequence;
    private volatile string _state = "idle";

    public LoadTestSession(LoadTestOptions options)
    {
        options.Validate();
        _options = options.Clone();
    }

    public LoadTestOptions Options => _options;
    public string State => _state;
    public bool IsRunning => _state == "running";
    public int LoadedMessages => _messages.Count;
    public event Action<string>? Log;

    public LoadTestSnapshot Snapshot() => _metrics.Snapshot(_state);

    public async Task StartAsync(CancellationToken external = default)
    {
        if (_state == "running") throw new InvalidOperationException("прогон уже идёт");

        Log?.Invoke($"Загрузка сообщений из {_options.SourceTable} ({_options.SqlDatabase}) ...");
        _messages = await Task.Run(() => MqMessageRepository.Load(_options), external);
        var bytes = 0L;
        foreach (var m in _messages) bytes += m.Length;
        Log?.Invoke($"Загружено {_messages.Count:N0} сообщений, {bytes / 1024.0 / 1024.0:N1} МБ");

        _cts = CancellationTokenSource.CreateLinkedTokenSource(external);
        _metrics.Start();
        _metrics.ClearSamples();
        _sequence = 0;
        _state = "running";

        if (!_options.DryRun) _publisher = new MqMessagePublisher(_options);

        Log?.Invoke(
            $"Старт: {_options.RatePerSecond:F0} msg/s, {_options.DescribeTarget()}" +
            (_options.DryRun ? ", DRY-RUN (без публикации)" : string.Empty));

        var queue = Channel.CreateUnbounded<long>(new UnboundedChannelOptions
        {
            SingleWriter = true,
            SingleReader = false,
        });

        _tasks.Add(Task.Run(() => ScheduleAsync(queue.Writer, _cts.Token)));
        for (var i = 0; i < _options.Publishers; i++)
            _tasks.Add(Task.Run(() => WorkerAsync(queue.Reader, _cts.Token)));

        if (_options.Duration > TimeSpan.Zero)
        {
            var duration = _options.Duration;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(duration, _cts.Token);
                    await StopAsync();
                }
                catch (OperationCanceledException) { }
            });
        }
    }

    public async Task StopAsync()
    {
        if (_state != "running") return;

        _state = "stopping";
        try { _cts?.Cancel(); } catch { }

        try { await Task.WhenAll(_tasks); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log?.Invoke($"stop: {ex.Message}"); }

        _tasks.Clear();
        try
        {
            // Дать брокеру дослать подтверждения, иначе sent > acked на остановке.
            _publisher?.Dispose();
        }
        catch { }
        _publisher = null;
        _metrics.Stop();
        _state = "stopped";

        Log?.Invoke($"Остановлен: {Snapshot()}");
    }

    private async Task ScheduleAsync(ChannelWriter<long> writer, CancellationToken ct)
    {
        var stepTicks = Stopwatch.Frequency / _options.RatePerSecond;
        double next = Stopwatch.GetTimestamp();

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = Stopwatch.GetTimestamp();
                var produced = 0;

                while (next <= now && produced < 10000)
                {
                    await writer.WriteAsync(_sequence++, ct);
                    next += stepTicks;
                    produced++;
                }

                var waitMs = (next - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency * 1000.0;
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(waitMs, 1, 50)), ct);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            writer.TryComplete();
        }
    }

    private async Task WorkerAsync(ChannelReader<long> reader, CancellationToken ct)
    {
        IModel? channel = null;
        try
        {
            if (_publisher is not null)
                channel = _publisher.CreatePublisherChannel(_metrics);

            while (await reader.WaitToReadAsync(ct))
            {
                while (reader.TryRead(out var sequence))
                {
                    ct.ThrowIfCancellationRequested();
                    var message = _messages[(int)(sequence % _messages.Count)];
                    var sampleLatency = _options.LatencySampleEvery > 0
                                        && sequence % _options.LatencySampleEvery == 0;

                    try
                    {
                        if (channel is null)
                            _metrics.OnSent(message.Length); // dry-run
                        else
                            _publisher!.Publish(channel, message, _metrics, sampleLatency);
                    }
                    catch (Exception ex)
                    {
                        _metrics.OnFailed();
                        Log?.Invoke($"publish error: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log?.Invoke($"worker error: {ex.Message}");
        }
        finally
        {
            if (channel is not null)
            {
                try { channel.WaitForConfirms(TimeSpan.FromSeconds(2)); } catch { }
                channel.Dispose();
            }
        }
    }

    public void Dispose()
    {
        try { _cts?.Cancel(); } catch { }
        try { _publisher?.Dispose(); } catch { }
        _cts?.Dispose();
    }
}
