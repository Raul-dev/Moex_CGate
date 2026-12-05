using System;
using System.Collections.Generic;
using System.Text;
using Microsoft.Data.SqlClient;

namespace MoexLoadTester.Core;

/// <summary>Одно сообщение очереди: AMQP Type и тело из mq.MessageQueue.</summary>
public sealed record MqMessage(string MessageKey, byte[] Body)
{
    public int Length => Body.Length;
}

/// <summary>
/// Читает фиксированный набор сообщений из CGate. Тело и MessageKey берутся из
/// mq.MessageQueue без преобразований — это ровно тот формат, который ожидает
/// MQ.exe GetMsg (MessageKey = crs.OrdersLog, MessageBody = JSON-массив ордеров).
/// </summary>
public static class MqMessageRepository
{
    public static IReadOnlyList<MqMessage> Load(LoadTestOptions options)
    {
        var messages = new List<MqMessage>(options.MaxMessages > 0 ? options.MaxMessages : 4096);
        var top = options.MaxMessages > 0 ? $"TOP ({options.MaxMessages})" : string.Empty;
        var sql = $@"SELECT {top} [MessageKey], [MessageBody]
                     FROM {QuoteTable(options.SourceTable)}
                     ORDER BY [BufferId]";

        using var connection = new SqlConnection(options.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(sql, connection) { CommandTimeout = 600 };
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.IsDBNull(0) ? "Unknown" : reader.GetString(0);
            var body = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
            messages.Add(new MqMessage(key, Encoding.UTF8.GetBytes(body)));
        }

        if (messages.Count == 0)
            throw new InvalidOperationException(
                $"в {options.SourceTable} нет сообщений (база {options.SqlDatabase}) — заполните mq.MessageQueue или уменьшите фильтр");

        return messages;
    }

    /// <summary>Проверка подключения и наличие строк; возвращает число сообщений.</summary>
    public static int Probe(LoadTestOptions options)
    {
        using var connection = new SqlConnection(options.ConnectionString);
        connection.Open();
        using var command = new SqlCommand($"SELECT COUNT_BIG(*) FROM {QuoteTable(options.SourceTable)}", connection)
        {
            CommandTimeout = 60
        };
        return (int)Math.Min(int.MaxValue, Convert.ToInt64(command.ExecuteScalar()));
    }

    /// <summary>Первое сообщение для кнопки «Пример сообщения».</summary>
    public static MqMessage? ReadSample(LoadTestOptions options)
    {
        using var connection = new SqlConnection(options.ConnectionString);
        connection.Open();
        using var command = new SqlCommand(
            $"SELECT TOP (1) [MessageKey], [MessageBody] FROM {QuoteTable(options.SourceTable)} ORDER BY [BufferId]",
            connection) { CommandTimeout = 60 };
        using var reader = command.ExecuteReader();
        if (!reader.Read()) return null;
        var key = reader.IsDBNull(0) ? "Unknown" : reader.GetString(0);
        var body = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        return new MqMessage(key, Encoding.UTF8.GetBytes(body));
    }

    private static string QuoteTable(string qualified)
    {
        var parts = qualified.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length switch
        {
            1 => $"[{parts[0]}]",
            2 => $"[{parts[0]}].[{parts[1]}]",
            _ => throw new ArgumentException($"неподдерживаемое имя таблицы: {qualified}")
        };
    }
}
