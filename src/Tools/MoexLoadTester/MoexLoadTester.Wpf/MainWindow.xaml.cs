using System;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using MoexLoadTester.Core;

namespace MoexLoadTester.Wpf;

/// <summary>
/// WPF-стенд публикации сообщений CGate. Источник — mq.MessageQueue,
/// формат сообщения не меняется: AMQP Type = MessageKey, тело = MessageBody.
/// </summary>
public partial class MainWindow : Window
{
    private readonly DispatcherTimer _timer;
    private LoadTestSession? _session;
    private LoadTestSnapshot? _previous;

    public MainWindow()
    {
        InitializeComponent();
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += (_, _) => UpdateMetrics();
    }

    private LoadTestOptions BuildOptions(bool dryRun = false)
    {
        var options = new LoadTestOptions
        {
            SqlServer = SqlServerBox.Text.Trim(),
            SqlPort = Int(SqlPortBox.Text, 1433),
            SqlDatabase = SqlDatabaseBox.Text.Trim(),
            SqlUser = SqlUserBox.Text.Trim(),
            SqlPassword = SqlPasswordBox.Password,
            SqlIntegratedSecurity = IntegratedBox.IsChecked == true,
            MaxMessages = Int(LimitBox.Text, 50000),
            HostName = RabbitHostBox.Text.Trim(),
            Port = Int(RabbitPortBox.Text, 5672),
            VirtualHost = VirtualHostBox.Text.Trim(),
            UserName = RabbitUserBox.Text.Trim(),
            Password = RabbitPasswordBox.Password,
            Exchange = ExchangeBox.Text.Trim(),
            Queue = QueueBox.Text.Trim(),
            RatePerSecond = Dbl(RateBox.Text, 7000),
            Duration = TimeSpan.FromSeconds(Dbl(DurationBox.Text, 60)),
            Publishers = Int(PublishersBox.Text, 8),
            DryRun = dryRun,
        };
        options.Validate();
        return options;
    }

    private static int Int(string text, int fallback) =>
        int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static double Dbl(string text, double fallback) =>
        double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private void OpenRabbit_Click(object sender, RoutedEventArgs e)
    {
        var host = RabbitHostBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(host)) host = "localhost";
        // WPF работает на хосте: имя контейнера rabbit снаружи не резолвится.
        if (host.Equals("rabbit", StringComparison.OrdinalIgnoreCase)) host = "localhost";
        var port = Int(RabbitManagementPortBox.Text, 15672);
        var url = $"http://{host}:{port}/";
        var credentials = $"{RabbitUserBox.Text.Trim()} / {RabbitPasswordBox.Password}";
        try
        {
            Clipboard.SetText(credentials);
            Log("Логин/пароль RabbitMQ скопированы в буфер обмена.");
        }
        catch { /* буфер обмена может быть занят */ }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            Log($"Открыт {url} (логин/пароль — в буфере обмена).");
        }
        catch (Exception ex)
        {
            Log("ОШИБКА открытия RabbitMQ: " + ex.Message);
        }
    }

    private async void Probe_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var options = BuildOptions();
            var result = await Task.Run(() => LoadTestProbe.Run(options));
            Log(result.ToString());
        }
        catch (Exception ex)
        {
            Log("ОШИБКА probe: " + ex.Message);
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await StartAsync(dryRun: false);

    private async void DryRun_Click(object sender, RoutedEventArgs e) => await StartAsync(dryRun: true);

    private async Task StartAsync(bool dryRun)
    {
        if (_session is { IsRunning: true })
        {
            Log("Прогон уже идёт — сначала Стоп.");
            return;
        }

        try
        {
            _session?.Dispose();
            _session = new LoadTestSession(BuildOptions(dryRun));
            _session.Log += Log;

            StartButton.IsEnabled = false;
            DryRunButton.IsEnabled = false;
            await _session.StartAsync();

            StopButton.IsEnabled = true;
            _previous = _session.Snapshot();
            _timer.Start();
            UpdateMetrics();
        }
        catch (Exception ex)
        {
            Log("ОШИБКА старта: " + ex.Message);
            StartButton.IsEnabled = true;
            DryRunButton.IsEnabled = true;
        }
    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (_session is null) return;

        StopButton.IsEnabled = false;
        await _session.StopAsync();
        _timer.Stop();
        UpdateMetrics();
    }

    private void Sample_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var sample = MqMessageRepository.ReadSample(BuildOptions());
            if (sample is null)
            {
                Log("В mq.MessageQueue нет сообщений.");
                return;
            }

            var text = Encoding.UTF8.GetString(sample.Body);
            if (text.Length > 4000) text = text[..4000] + " ...";
            Log($"MessageKey={sample.MessageKey}, размер={sample.Body.Length:N0} B");
            Log(text);
        }
        catch (Exception ex)
        {
            Log("ОШИБКА sample: " + ex.Message);
        }
    }

    private void UpdateMetrics()
    {
        if (_session is null) return;

        var current = _session.Snapshot();
        var delta = _previous is null ? 0 : current.Sent - _previous.Sent;

        MetricsText.Text =
            $"Состояние:      {current.State}\n" +
            $"Время:          {current.ElapsedSeconds:F1} c\n" +
            $"Загружено:      {_session.LoadedMessages:N0} сообщений\n" +
            $"Отправлено:     {current.Sent:N0}\n" +
            $"Подтверждено:   {current.Acked:N0}\n" +
            $"Nack / ошибки:  {current.Nacked:N0} / {current.Failed:N0}\n" +
            $"Темп:           {current.MessagesPerSecond:N1}/с (средний), {delta * 2:N0}/с (сейчас)\n" +
            $"Latency p50/p95: {current.LatencyP50Ms:F1} / {current.LatencyP95Ms:F1} мс\n" +
            $"Объём:          {current.Bytes / 1024.0 / 1024.0:N1} МБ";

        _previous = current;

        if (!_session.IsRunning)
        {
            _timer.Stop();
            StartButton.IsEnabled = true;
            DryRunButton.IsEnabled = true;
            StopButton.IsEnabled = false;
        }
    }

    private void Log(string line)
    {
        var text = $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
        LogBox.AppendText(text + Environment.NewLine);
        LogBox.ScrollToEnd();
    }

    protected override async void OnClosed(EventArgs e)
    {
        try
        {
            if (_session is not null) await _session.StopAsync();
        }
        catch { }

        _session?.Dispose();
        base.OnClosed(e);
    }
}
