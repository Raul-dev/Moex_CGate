using System;
using RabbitMQ.Client;

namespace MoexLoadTester.Core;

/// <summary>
/// Публикация сообщений CGate в RabbitMQ. Один общий connection, по каналу на
/// публикатора. Включены publisher confirms: «отправлено» означает «брокер принял».
/// </summary>
public sealed class MqMessagePublisher : IDisposable
{
    private readonly LoadTestOptions _options;
    private readonly IConnection _connection;

    public MqMessagePublisher(LoadTestOptions options)
    {
        _options = options;

        var factory = new ConnectionFactory
        {
            HostName = options.HostName,
            Port = options.Port,
            VirtualHost = options.VirtualHost,
            UserName = options.UserName,
            Password = options.Password,
            AutomaticRecoveryEnabled = false,
            DispatchConsumersAsync = false,
        };

        _connection = factory.CreateConnection("MoexLoadTester");
    }

    public string EndpointDescription => $"{_options.HostName}:{_options.Port}/{_options.VirtualHost} -> {_options.DescribeTarget()}";

    public IModel CreatePublisherChannel(LoadTestMetrics metrics)
    {
        var channel = _connection.CreateModel();

        if (_options.DeclareTopology)
            DeclareTopology(channel);

        channel.ConfirmSelect();
        channel.BasicAcks += (_, e) => metrics.OnAcks(e.DeliveryTag, e.Multiple);
        channel.BasicNacks += (_, _) => metrics.OnNack();
        channel.BasicReturn += (_, _) => metrics.OnFailed();

        return channel;
    }

    private void DeclareTopology(IModel channel)
    {
        // amq.fanout — встроенный обменник, объявлять его нельзя; проверяем пассивно.
        channel.ExchangeDeclarePassive(_options.Exchange);
        channel.QueueDeclare(_options.Queue, durable: true, exclusive: false, autoDelete: false);
        // fanout игнорирует routing key; для direct-обменника ключ = MessageKey.
        channel.QueueBind(_options.Queue, _options.Exchange, string.Empty);
    }

    public void Publish(IModel channel, MqMessage message, LoadTestMetrics metrics, bool sampleLatency)
    {
        var props = channel.CreateBasicProperties();
        props.ContentType = "text/plain";
        props.DeliveryMode = 2; // persistent, как в MQ.exe
        props.MessageId = Guid.NewGuid().ToString("N");
        // Ключ маршрутизации/тип сообщения: MQ.exe выбирает по нему mq.MetaMap.MessageKey.
        props.Type = message.MessageKey;
        props.AppId = "MoexLoadTester";

        var tag = channel.NextPublishSeqNo;
        if (sampleLatency) metrics.TrackSample(tag);

        channel.BasicPublish(_options.Exchange, routingKey: message.MessageKey, mandatory: true, props, message.Body);
        metrics.OnSent(message.Body.Length);
    }

    public void Dispose()
    {
        try { _connection.Close(); } catch { }
        _connection.Dispose();
    }
}

/// <summary>Результат проверки связности и топологии.</summary>
public sealed class ProbeResult
{
    public bool Connected { get; init; }
    public string Endpoint { get; init; } = string.Empty;
    public string? Error { get; init; }
    public int SourceMessages { get; init; }
    public long? QueueMessageCount { get; init; }

    public override string ToString() =>
        Connected
            ? $"OK {Endpoint}; в mq.MessageQueue {SourceMessages:N0} сообщений" +
              (QueueMessageCount is null ? "" : $", в очереди {QueueMessageCount:N0}")
            : $"FAIL {Endpoint}: {Error}";
}

public static class LoadTestProbe
{
    public static ProbeResult Run(LoadTestOptions options)
    {
        try
        {
            var sourceCount = MqMessageRepository.Probe(options);
            using var publisher = new MqMessagePublisher(options);
            using var channel = publisher.CreatePublisherChannel(new LoadTestMetrics());
            var queue = channel.QueueDeclarePassive(options.Queue);
            return new ProbeResult
            {
                Connected = true,
                Endpoint = publisher.EndpointDescription,
                SourceMessages = sourceCount,
                QueueMessageCount = queue.MessageCount,
            };
        }
        catch (Exception ex)
        {
            return new ProbeResult
            {
                Connected = false,
                Endpoint = options.DescribeTarget(),
                Error = ex.Message,
            };
        }
    }
}
