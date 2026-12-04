using System;

namespace MoexLoadTester.Core;

/// <summary>
/// Настройки публикации сообщений mq.MessageQueue в RabbitMQ.
/// Формат сообщения — «как есть» из CGate: AMQP Type = MessageKey
/// (например crs.OrdersLog), тело = MessageBody (JSON-массив ордеров).
/// </summary>
public sealed class LoadTestOptions
{
    // --- источник данных (CGate) ---
    public string SqlServer { get; set; } = "localhost";
    public int SqlPort { get; set; } = 1433;
    public string SqlDatabase { get; set; } = "CGate";
    public string SqlUser { get; set; } = "CGateUser";
    public string SqlPassword { get; set; } = "MyPassword321!";
    public bool SqlIntegratedSecurity { get; set; }

    /// <summary>Таблица-источник. По умолчанию mq.MessageQueue.</summary>
    public string SourceTable { get; set; } = "mq.MessageQueue";

    /// <summary>Сколько сообщений загрузить; 0 = все (может быть ~1.7 ГБ на текущем датасете).</summary>
    public int MaxMessages { get; set; } = 50000;

    // --- RabbitMQ ---
    public string HostName { get; set; } = "localhost";
    public int Port { get; set; } = 5672;
    public string VirtualHost { get; set; } = "/";
    public string UserName { get; set; } = "admin";
    public string Password { get; set; } = "admin";
    /// <summary>Обменник; пусто = публикация напрямую в очередь через default exchange.</summary>
    public string Exchange { get; set; } = "";

    /// <summary>Очередь, которую слушает основной воркер MQ (REPL).</summary>
    public string Queue { get; set; } = "Cgate_FORTS_TRADE_REPL";

    public bool DeclareTopology { get; set; } = true;

    // --- нагрузка ---
    public double RatePerSecond { get; set; } = 7000;
    public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(60);
    public int Publishers { get; set; } = 8;
    public int LatencySampleEvery { get; set; } = 100;
    public bool DryRun { get; set; }

    public string ConnectionString
    {
        get
        {
            var server = SqlPort > 0 ? $"{SqlServer},{SqlPort}" : SqlServer;
            return SqlIntegratedSecurity
                ? $"Server={server};Database={SqlDatabase};Integrated Security=true;TrustServerCertificate=true;Encrypt=false;MultipleActiveResultSets=true"
                : $"Server={server};Database={SqlDatabase};User Id={SqlUser};Password={SqlPassword};TrustServerCertificate=true;Encrypt=false;MultipleActiveResultSets=true";
        }
    }

    public LoadTestOptions Clone() => (LoadTestOptions)MemberwiseClone();

    public void Validate()
    {
        if (RatePerSecond <= 0) throw new ArgumentOutOfRangeException(nameof(RatePerSecond), "интенсивность должна быть > 0");
        if (Publishers < 1) throw new ArgumentOutOfRangeException(nameof(Publishers), "нужен >= 1 публикатор");
        if (MaxMessages < 0) throw new ArgumentOutOfRangeException(nameof(MaxMessages), "лимит сообщений не может быть отрицательным");
        if (string.IsNullOrWhiteSpace(HostName)) throw new ArgumentException("не задан хост RabbitMQ");
        if (string.IsNullOrWhiteSpace(Queue)) throw new ArgumentException("не задана очередь RabbitMQ");
        if (string.IsNullOrWhiteSpace(SqlDatabase)) throw new ArgumentException("не задана база CGate");
    }

    public string DescribeTarget() =>
        $"exchange '{Exchange}' -> queue '{Queue}', {RatePerSecond:F0} msg/s, публикаторов {Publishers}";
}
