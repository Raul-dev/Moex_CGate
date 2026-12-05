using System.Diagnostics;
using System.Text;
using Microsoft.Data.SqlClient;
using RabbitMQ.Client;

// Continuous RabbitMQ publisher used by the 10-minute stability test.
// It reads the fixed dataset from mq.MessageQueue once and republishes it at a target rate
// with fresh RabbitMQ MessageId values, so the consumer sees a continuous realistic stream.

string connectionString = GetArg("--connection", "Server=localhost;Database=CGatePerf;Integrated Security=true;TrustServerCertificate=true;Encrypt=false");
string queue = GetArg("--queue", "Cgate_FORTS_TRADE_REPL_TEST");
string exchange = GetArg("--exchange", "amq.fanout");
int rate = int.Parse(GetArg("--rate", "7000"));
int durationSec = int.Parse(GetArg("--duration", "600"));
string rabbitHost = GetArg("--rabbit-host", "localhost");
int rabbitPort = int.Parse(GetArg("--rabbit-port", "5672"));
string rabbitUser = GetArg("--rabbit-user", "admin");
string rabbitPassword = GetArg("--rabbit-password", "admin");

Console.WriteLine($"Loading dataset from mq.MessageQueue ...");
var messages = new List<(byte[] Body, string Type)>();
var swLoad = Stopwatch.StartNew();
using (var conn = new SqlConnection(connectionString))
{
    conn.Open();
    using var cmd = new SqlCommand("SELECT MessageKey, MessageBody FROM mq.MessageQueue ORDER BY BufferId", conn) { CommandTimeout = 600 };
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
        var type = reader.IsDBNull(0) ? "Unknown" : reader.GetString(0);
        var body = reader.IsDBNull(1) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(reader.GetString(1));
        messages.Add((body, type));
    }
}
Console.WriteLine($"Loaded {messages.Count} messages ({messages.Sum(m => (long)m.Body.Length) / 1_000_000} MB) in {swLoad.Elapsed.TotalSeconds:N1}s");

var factory = new ConnectionFactory
{
    HostName = rabbitHost,
    Port = rabbitPort,
    UserName = rabbitUser,
    Password = rabbitPassword,
    VirtualHost = "/"
};
await using var connection = await factory.CreateConnectionAsync();
await using var channel = await connection.CreateChannelAsync();
await channel.QueueDeclarePassiveAsync(queue);
await channel.QueueBindAsync(queue, exchange, "*", arguments: new Dictionary<string, object?>());

var publishProps = new BasicProperties
{
    ContentType = "text/plain",
    DeliveryMode = DeliveryModes.Persistent
};

long published = 0;
int index = 0;
var sw = Stopwatch.StartNew();
var lastReport = TimeSpan.Zero;
var progress = new List<(double Seconds, long Published)>();
var stopAt = TimeSpan.FromSeconds(durationSec);

while (sw.Elapsed < stopAt)
{
    var (body, type) = messages[index];
    index = (index + 1) % messages.Count;

    var props = new BasicProperties
    {
        ContentType = publishProps.ContentType,
        DeliveryMode = publishProps.DeliveryMode,
        MessageId = Guid.NewGuid().ToString(),
        Type = type
    };
    await channel.BasicPublishAsync(exchange, routingKey: type, mandatory: false, props, body);
    published++;

    // Rate control: do not run ahead of the configured messages/second.
    double target = rate * sw.Elapsed.TotalSeconds;
    if (published > target)
    {
        var delayMs = (int)Math.Min(20, Math.Max(1, (published - target) / rate * 1000));
        await Task.Delay(delayMs);
    }

    if (sw.Elapsed - lastReport >= TimeSpan.FromSeconds(5))
    {
        lastReport = sw.Elapsed;
        double currentRate = published / sw.Elapsed.TotalSeconds;
        progress.Add((sw.Elapsed.TotalSeconds, published));
        Console.WriteLine($"t={sw.Elapsed.TotalSeconds:N0}s published={published:N0} rate={currentRate:N0}/s");
    }
}

Console.WriteLine($"DONE published={published} elapsed={sw.Elapsed.TotalSeconds:N1}s rate={published / sw.Elapsed.TotalSeconds:N0}/s datasetCycles={published / (double)messages.Count:N2}");
foreach (var p in progress)
    Console.WriteLine($"PROGRESS {p.Seconds:F1} {p.Published}");
await channel.CloseAsync();
await connection.CloseAsync();

string GetArg(string name, string fallback)
{
    for (int i = 0; i < args.Length - 1; i++)
        if (args[i] == name)
            return args[i + 1];
    return fallback;
}
