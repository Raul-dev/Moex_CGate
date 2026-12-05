using Confluent.Kafka;
using MQ.bll.Common;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using Serilog;
using System.Text;
using System.Threading;
using System.Threading.Channels;

namespace MQ.bll.RabbitMQ
{
    public class RabbitMQChannel : IQueueChannel
    {
        BllOption _option;
        MQSession? _MQSession;
        RabbitMQConnection? _connection;
        IChannel? _channel;
        string _queueName;
        bool _disposed = false;
        string _exchange;
        CancellationToken _cancellationToken;
        AsyncEventingBasicConsumer? _mqConsumer;
        string? _consumeTag;
        private readonly DeliveryAckTracker _ackTracker;
        

        public RabbitMQChannel(BllOption option, CancellationToken cancellationToken)
        {
            this._option = option;
            _cancellationToken = cancellationToken;
            _queueName = option.RabbitMQServSettings.DefaultQueue;
            _exchange = option.RabbitMQServSettings.Exchange;
            _ackTracker = new DeliveryAckTracker((tag, multiple) => _channel!.BasicAckAsync(tag, multiple).AsTask());
        }
        //public RabbitMQChannel(IChannel channel, CancellationToken cancellationToken)
        //{
        //    this._channel = channel;
        //    _cancellationToken = cancellationToken;
        //    _queueName = "";
        //    _disposed = false;
        //}
        public void Flush()
        {

        }
        public void Dispose()
        {
            if (_disposed) return;
            ConsumerUnSubscription();
            _channel!.Dispose();
            _disposed = true;
        }
        public async Task InitSetup(  MQSession? mqSession = null, bool isSend = true, bool isSubscription = false)
        {
            this._exchange = _option.RabbitMQServSettings?.Exchange ?? "";
            this._queueName = _option.RabbitMQServSettings?.DefaultQueue ?? "";
            if (String.IsNullOrEmpty(_option.RabbitMQServSettings?.Host) || String.IsNullOrEmpty(_option.RabbitMQServSettings?.DefaultQueue))
            {
                Log.Error("Empty RabbitMQ Host or DefaultQueue");
                throw new ArgumentException("Empty RabbitMQ Host or DefaultQueue");
            } else
            {
                Log.Information("RabbitMQ Host:{0}, DefaultQueue:{1}", _option.RabbitMQServSettings?.Host, _option.RabbitMQServSettings?.DefaultQueue);
            }
            
            _MQSession = mqSession!;
            _connection = new RabbitMQConnection(_option.RabbitMQServSettings);
            await _connection.TryConnect();
            _channel = await _connection.CreateChannelAsync(_cancellationToken);
            if (isSend)
            {
                await _channel.QueueBindAsync(_queueName, _exchange, "*", arguments: new Dictionary<string, object?>());
            }

            if(isSubscription)
                await ConsumerSubscription(_queueName);

        }
        
        public async Task<long> MessageCountAsync()
        {
            return await _channel!.MessageCountAsync(_queueName);
        }
        public async Task<BasicGetResult?> GetMessageAsync()
        {
            return await _channel!.BasicGetAsync(_queueName, false);
        }

        public async Task PublishMessageAsync(string msgKey, string msg)
        {

            byte[] messageBodyBytes = Encoding.UTF8.GetBytes(msg ?? throw new ArgumentNullException());
            BasicProperties props = new BasicProperties();
            props.ContentType = "text/plain";
            props.MessageId = Guid.NewGuid().ToString();
            props.Type = msgKey;
            props.DeliveryMode = DeliveryModes.Persistent;
            await _channel!.BasicPublishAsync<BasicProperties>(_exchange, routingKey: msgKey, mandatory: true, props, messageBodyBytes);
        }
        public bool IsOpen
        {
            get
            {
                return _channel != null && _channel.IsOpen && !_disposed;
            }
        }
        public async Task CloseAsync()
        {
            ConsumerUnSubscription();
            if(_channel != null)
                await _channel!.CloseAsync();
            if (_connection != null)
                await _connection!.CloseAsync();

        }
        public async Task AcknowledgeMessageAsync(ulong offsetId, bool multiple = false)
        {
            await _channel!.BasicAckAsync(offsetId, multiple);
        }
        public async Task RejectMessageAsync(ulong offsetId, bool requeue = true)
        {
            await _channel!.BasicRejectAsync(deliveryTag: offsetId, requeue: true);

        }

        /// <summary>
        /// Acknowledges a whole flushed buffer. A single multiple-ACK is allowed only when the
        /// delivery tags form the exact contiguous range (ackBase, maxTag]: that proves every
        /// tag in the range belongs to this successfully committed batch and no message from
        /// another buffer/an in-flight delivery can be acknowledged by accident. In every
        /// other case (interleaved message keys, gaps, a previously failed batch) it falls back
        /// to individual ACKs, preserving the original per-message semantics.
        /// </summary>
        public void AcknowledgeFlushedBatch(IReadOnlyCollection<ulong> deliveryTags, bool committed)
        {
            if (!_option.IsConfirmMsgAndRemoveFromQueue)
                return;

            _ackTracker.Acknowledge(deliveryTags, committed);
        }
        async Task ConsumerSubscription(string queueName)
        {
            Log.Debug($"ConsumerSubscription +OnReceivedMessageHandler, Queue name: {queueName}");
            if (_channel != null)
            {
                await _channel.QueueDeclarePassiveAsync(queueName);
                await _channel.BasicQosAsync(0, (ushort)Math.Clamp(_option.RabbitPrefetchCount, 1, 65535), false);
                _mqConsumer = new AsyncEventingBasicConsumer(_channel);

                _mqConsumer.ReceivedAsync += OnReceivedMessageHandler;

                _mqConsumer.UnregisteredAsync += OnCancel;
                _consumeTag = await _channel.BasicConsumeAsync(queue: queueName, autoAck: false, consumer: _mqConsumer);
            }
        }


        void ConsumerUnSubscription()
        {
            try
            {
                if (_consumeTag != null)
                {
                    if (_channel!.IsOpen)
                        _channel.BasicCancelAsync(_consumeTag);


                    //mqConsumer.ConsumerCancelled -= OnCancel;
                    _mqConsumer!.ReceivedAsync -= OnReceivedMessageHandler;
                    _consumeTag = null;
                }
            }
            catch (Exception ex)
            {
                Log.Error($"ConsumerUnSubscription: {ex.Message}");
            }
        }

        private Task OnCancel(object sender, ConsumerEventArgs @event)
        {
            if (_cancellationToken.IsCancellationRequested == true)
                return Task.CompletedTask;
            Log.Debug(@$"OnCancel MQ Consumer: {((AsyncEventingBasicConsumer)sender).ShutdownReason}");
            return Task.CompletedTask;
        }

        async Task OnReceivedMessageHandler(object sender, BasicDeliverEventArgs ea)
        {
            if (_cancellationToken.IsCancellationRequested == true) return;
            
            AsyncEventingBasicConsumer cons = (AsyncEventingBasicConsumer)sender;
            IChannel ch = cons.Channel;
            try
            {
                Log.Verbose("Get message ea.DeliveryTag: {0}, _option.IsMultipleMessages {1}, ea.BasicProperties.Type! {2}, _option.IsConfirmMsgAndRemoveFromQueue {3}", ea.DeliveryTag, _option.IsMultipleMessages, ea.BasicProperties.Type!, _option.IsConfirmMsgAndRemoveFromQueue);
                if (!_option.IsMultipleMessages)
                {
                    if (!_option.IsDiagnosticNoSql)
                    {
                        // Save single messages to DB 2787 msg/s
                        await _MQSession!.SaveMsgToDataBaseAsync(ea.BasicProperties.MessageId!, Encoding.UTF8.GetString(ea.Body.Span), ea.BasicProperties.Type!, _cancellationToken);
                    }

                    if (_option.IsConfirmMsgAndRemoveFromQueue)
                    {
                        await ch.BasicAckAsync(ea.DeliveryTag, false);
                    }
                }
                else
                {
                    Log.Verbose("Save multiple messages");
                    // Save multiple messages to DB 6900 msg/s
                    if (!_option.IsDiagnosticNoSql)
                        await _MQSession!.SendMsgToLocalQueue(ea.DeliveryTag, ea.BasicProperties.MessageId!, Encoding.UTF8.GetString(ea.Body.Span), ea.BasicProperties.Type!);
                    else if (_option.IsConfirmMsgAndRemoveFromQueue)
                        await ch.BasicAckAsync(ea.DeliveryTag, false);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(@$"OnReceivedMessage err: {ex.Message}");
                await ch.BasicRejectAsync(deliveryTag: ea.DeliveryTag, requeue: true);
                // Чтобы ошибка не заспамила лог, пауза
                await Task.Delay(10000, _cancellationToken);
            }
            finally
            {

            }

        }
    }
}