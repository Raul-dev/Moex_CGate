using System;
using System.Collections.Concurrent;
using System.Net.Sockets;
using RabbitMQ.Client;
using Microsoft.SqlServer.Server; // Для логирования в SqlContext

namespace RabbitMQSqlClr
{
    internal class RabbitPublisher
    {
        internal IConnection RabbitConn;
        private ConnectionFactory _connFactory;
        private readonly string _connString;
        private readonly int _channelsCount;
        internal int RabbitEndpointId;

        // Вместо Stack используем ConcurrentBag — он идеален для пула потоков (Lock-Free)
        private readonly ConcurrentBag<IModel> _rabbitChannels = new ConcurrentBag<IModel>();
        private bool _isDisposed = false;

        // СОХРАНЯЕМ СТАРЫЙ КОНСТРУКТОР С 3 ПАРАМЕТРАМИ
        internal RabbitPublisher(string amqpConnString, int endPointId, int channels = 100)
        {
            _connString = amqpConnString;
            _channelsCount = channels;
            RabbitEndpointId = endPointId;
        }

        // СОХРАНЯЕМ СТАРЫЙ МЕТОД ИНИЦИАЛИЗАЦИИ
        internal bool InternalConnect()
        {
            try
            {
                _connFactory = new ConnectionFactory();
                _connFactory.Uri = new Uri(_connString);
                _connFactory.AutomaticRecoveryEnabled = true;
                _connFactory.TopologyRecoveryEnabled = true;

                // ИСПРАВЛЕНО: Для старых версий RabbitMQ.Client преобразуем секунды в ushort
                _connFactory.RequestedHeartbeat = (ushort)60;

                // Оптимизация сокетов (алгоритм Нагла и буферы)
                _connFactory.SocketFactory = (addressFamily) =>
                {
                    var tcpClient = new TcpClient(addressFamily);
                    tcpClient.NoDelay = true;
                    tcpClient.SendBufferSize = 64 * 1024;
                    return new TcpClientAdapter(tcpClient.Client);
                };

                RabbitConn = _connFactory.CreateConnection();

                // Сразу жестко прогреваем пул каналов
                for (int x = 0; x < _channelsCount; x++)
                {
                    var ch = RabbitConn.CreateModel();
                    _rabbitChannels.Add(ch);
                }

                LogToSqlErrorLog($"Успешно открыт пул из {_channelsCount} каналов для Endpoint {RabbitEndpointId}");
                return true;
            }
            catch (Exception ex)
            {
                LogToSqlErrorLog($"КРИТИЧЕСКИЙ СБОЙ ПОДКЛЮЧЕНИЯ К RAMPQ (Endpoint {RabbitEndpointId}): {ex.Message}");
                return false;
            }
        }

        // УЛЬТРАБЫСТРЫЙ И БЕЗОПАСНЫЙ МЕТОД ОТПРАВКИ
        internal bool Post(string exchange, byte[] msg, string topic)
        {
            if (_isDisposed) return false;

            // Извлекаем канал без блокировок из Lock-Free пула
            if (_rabbitChannels.TryTake(out IModel channel))
            {
                try
                {
                    // Если канал «протух», пересоздаем его на лету
                    if (!channel.IsOpen)
                    {
                        channel.Dispose();
                        channel = RabbitConn.CreateModel();
                    }

                    // Отправка в сокет
                    channel.BasicPublish(exchange, topic, false, null, msg);

                    // Возвращаем в пул
                    _rabbitChannels.Add(channel);
                    return true;
                }
                catch (Exception ex)
                {
                    LogToSqlErrorLog($"Сбой отправки сообщения. Восстановление канала. Ошибка: {ex.Message}");

                    try { channel?.Dispose(); } catch { }

                    // Восстанавливаем баланс каналов в пуле
                    try
                    {
                        var newCh = RabbitConn.CreateModel();
                        _rabbitChannels.Add(newCh);
                    }
                    catch { }

                    throw;
                }
            }
            else
            {
                // Экстремальный случай: если все 100 каналов заняты параллельными вызовами СУБД
                try
                {
                    using (var tempChannel = RabbitConn.CreateModel())
                    {
                        tempChannel.BasicPublish(exchange, topic, false, null, msg);
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    LogToSqlErrorLog($"Сбой резервного канала: {ex.Message}");
                    return false;
                }
            }
        }

        // СОХРАНЯЕМ СТАРЫЙ МЕТОД SHUTDOWN ДЛЯ ЗАКРЫТИЯ
        internal void Shutdown()
        {
            if (_isDisposed) return;
            _isDisposed = true;

            try
            {
                // Выгребаем и закрываем все каналы из пула
                while (_rabbitChannels.TryTake(out IModel channel))
                {
                    try { channel.Close(); } catch { }
                }

                if (RabbitConn != null && RabbitConn.IsOpen)
                {
                    RabbitConn.Close();
                }
            }
            catch (Exception ex)
            {
                LogToSqlErrorLog($"Ошибка при закрытии ресурсов: {ex.Message}");
            }
        }

        // Логирование ошибок напрямую в подсистему логов MS SQL Server
        private void LogToSqlErrorLog(string message)
        {
            try
            {
                if (SqlContext.IsAvailable && SqlContext.Pipe != null)
                {
                    SqlContext.Pipe.Send($"[SQLCLR_RABBIT_LOG]: EP_ID {RabbitEndpointId} -> {message}");
                }
                System.Diagnostics.Trace.WriteLine($"[SQLCLR_RABBIT_LOG]: {message}");
            }
            catch
            {
                // Предотвращаем дедлок ядра CLR при ошибках самого логера
            }
        }
    }
}
