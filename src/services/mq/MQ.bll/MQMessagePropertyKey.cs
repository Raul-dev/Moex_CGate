using Microsoft.IdentityModel.Tokens;
using MongoDB.Driver.Core.Servers;
using MQ.bll.Common;
using MQ.bll.RabbitMQ;
using MQ.dal;
using MQ.dal.Models;
using Serilog;
using Serilog.Context;
using static MQ.dal.DBHelper;

namespace MQ.bll
{

    public class MQMessagePropertyKey
    {
        public string MessagePropertyKey;
        public string TableName;
        public string ProcessQuery;
        public IQueueChannel? MQChanel { get; set; }
        protected BllOption bo;
        protected long sessionId=0;
        
        protected MongoHelper? mongoHelper;
        private Thread? _loadThread;
        private CancellationToken _cancellationToken;
        private long _incomingMessagesCounter = 0; // DB saved msg for trigger load procedures
        private readonly Lock _incomingMessagesCounterLock = new Lock();
        // Messages successfully written to the buffer table and not yet processed by the ETL
        // procedure. Unlike _incomingMessagesCounter (batches since the last ETL call) this
        // counter survives the end of the input stream, so the ETL can drain the whole buffer.
        private long _pendingEtlMessages = 0;
        private readonly Lock _pendingEtlMessagesLock = new Lock();
        private int _messageCurentQueue = 0;
        private readonly Lock _messageCurentQueueLock = new Lock();

        private Queue<object>[] _messageBufferQueue = new Queue<object>[2];
        private Queue<ulong>[] _messageOffsetIdQueue = new Queue<ulong>[2];

        public void IncreaseIncomingMessagesCounter()
        {
            lock (_incomingMessagesCounterLock)
            {
                _incomingMessagesCounter++;
            }
        }
        public void IncreasePendingEtlMessages(long count)
        {
            lock (_pendingEtlMessagesLock)
            {
                _pendingEtlMessages = Math.Max(0, _pendingEtlMessages + count);
            }
        }
        public long GetPendingEtlMessages()
        {
            lock (_pendingEtlMessagesLock)
            {
                return _pendingEtlMessages;
            }
        }
        public void ResetIncomingMessagesCounter()
        {
            lock (_incomingMessagesCounterLock)
            {
                _incomingMessagesCounter = 0;
            }
        }
        public long GetIncomingMessagesCounter()
        {
            long res;
            lock (_incomingMessagesCounterLock)
            {
                res = _incomingMessagesCounter;
            }
            return res;
        }
        public MQMessagePropertyKey(BllOption option, string messagePropertyKey, string tableName, string processQuery, long sessionid, CancellationToken cancellationToken)
        {
            this._cancellationToken = cancellationToken;
            this.bo = option;
            MessagePropertyKey = messagePropertyKey;
            TableName = tableName;
            sessionId = sessionid;
            ProcessQuery = processQuery;

            _messageBufferQueue[0] = new Queue<object>();
            _messageBufferQueue[1] = new Queue<object>();
            _messageOffsetIdQueue[0] = new Queue<ulong>();
            _messageOffsetIdQueue[1] = new Queue<ulong>();
        }

        public void CleanProcess()
        {
            
            if (_loadThread != null)
                if (_loadThread.IsAlive)
                {   //не должно вызываться, если вызвалось то нужно проверять почему поток не завершился сам.
                    Log.Information($@"Abort thread {ProcessQuery}");
                    _loadThread.Abort();
                }
        }

        public void StartEtlThread(object? sender)
        {
            if (_loadThread == null)
            {
                Thread thread = new Thread(EtlThread);
                thread.Name = MessagePropertyKey;
                if ( !String.IsNullOrEmpty(ProcessQuery) )
                {
                    thread.Start(_cancellationToken);
                    _loadThread = thread;
                }
            }
            else
            {
                if (!_loadThread.IsAlive)
                {

                    Thread thread = new Thread(EtlThread);
                    thread.Name = MessagePropertyKey;
                    thread.Start(_cancellationToken);
                    _loadThread = thread;
                }

            }
        }
        public void EtlThread(object? sender)
        {
            if (sender is null)
                return;
            CancellationToken token = (CancellationToken)sender;
            long bufferId = 0;
            long oldBufferId = -1; // Start procedures on the start
            int hash = Thread.CurrentThread.GetHashCode();
            Log.Debug("Start Load Thread name: {0}, hash: {1}", MessagePropertyKey, hash);
            int i = 0;
            long cnt = 0;
            string errorMessage;
            string prevErrorMessage="";
            DBHelper? dbHelper = null;
            //For Debug
            //if(MessagePropertyKey == "key")
            //{
            //    int h = 0;
            //    h++;
            //}
            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    Log.Debug("Thread hash {0}, In iteration {1}, cancellation has been requested...", hash, i);
                    break;
                }
                
                try
                {
                    if (dbHelper == null)
                        dbHelper = new DBHelper(bo.DataBaseServSettings?.ServerName ?? "", bo.DataBaseServSettings?.DataBase ?? "", bo.DataBaseServSettings?.Port ?? 0, bo.ServerType, bo.DataBaseServSettings?.User ?? "", bo.DataBaseServSettings?.Password ?? "");

                    if (mongoHelper == null && bo.MongoEnable)
                        mongoHelper = new MongoHelper(bo.MongoServSettings?.Url ?? "", bo.MongoServSettings?.User ?? "", bo.MongoServSettings?.Password ?? "", bo.MongoServSettings?.DataBase ?? "");

                    if (bo.MongoEnable && mongoHelper != null)
                        cnt = mongoHelper.SaveCollectionToDB(sessionId, MessagePropertyKey, dbHelper, TableName, ProcessQuery, token);
                    else
                        cnt = GetPendingEtlMessages();

                    if ((oldBufferId == -1 || cnt > 0) && ProcessQuery.IsNullOrEmpty() == false)
                    {
                        
                        DateTime dt = DateTime.Now;
                        ResetIncomingMessagesCounter();
                        int processed = dbHelper.EtlLoadProcess(sessionId, ProcessQuery, oldBufferId, out errorMessage, out bufferId, token);
                        cnt = processed;
                        if (errorMessage.IsNullOrEmpty())
                        {
                            // Only rows reported as processed are removed from the backlog.
                            // A zero row count means the procedure found no unprocessed rows,
                            // so the local backlog is empty as well (this also keeps the
                            // counter correct for procedures that report unique rows).
                            IncreasePendingEtlMessages(processed > 0 ? -processed : -cnt);
                        }
                        TimeSpan ts = DateTime.Now - dt;
                        if (!errorMessage.IsNullOrEmpty())
                        {
                            Log.Error("Call {0}; count={1}, Error: {2}", ProcessQuery, cnt, errorMessage);
                        }
                        else
                            Log.Information("Call {0}; count={1}; ms={2}; StartBufferId={3}", ProcessQuery, cnt, (int)ts.TotalMilliseconds, oldBufferId);
                        oldBufferId = (bufferId == -1) ? 0 : bufferId;
                    }
                }
                catch (Exception ex)
                {
                    
                    errorMessage = string.Format("EtlThread: {0}, Error: {1}.", MessagePropertyKey, ex.Message);
                    
                    Log.Error(errorMessage);
                    if(prevErrorMessage != errorMessage) {
                        if (dbHelper == null)
                            dbHelper = new DBHelper(bo.DataBaseServSettings?.ServerName ?? "", bo.DataBaseServSettings?.DataBase ?? "", bo.DataBaseServSettings?.Port ?? 0, bo.ServerType, bo.DataBaseServSettings?.User ?? "", bo.DataBaseServSettings?.Password ?? "");

                        dbHelper.SaveSessionState((int)SessionState.ErrorSession, sessionId, 1, errorMessage);

                    }
                }
                // Small ETL batches: pause between calls so the parallel buffer loader keeps
                // CPU/IO capacity. The procedure is called again until the backlog is empty.
                token.WaitHandle.WaitOne(bo.EtlPauseMs);
                i++;
            }
        }

        public async Task SendMsgToLocalQueue(ulong offsetId, string messageId, string body)
        {

            var buff = (MessagePropertyKey == "Unknown") ? (object)new MsgQueue
            {
                SessionId = sessionId,
                MsgId = new Guid(messageId),
                Msg = body,
                //Encoding.UTF8.GetString(body.ToArray()),
                MsgKey = MessagePropertyKey,
                UpdateDate = DateTime.Now
            } :
            (object) new OrdersLogBuffer
            {
                SessionId = sessionId,
                MsgId = new Guid(messageId),
                Msg = body,
                //Encoding.UTF8.GetString(body.ToArray()),
                MsgTypeId = 1,
                IsError = false,
                CreateDate = DateTime.Now,
                UpdateDate = new DateTime(1900, 1, 1)
            };

            lock (_messageCurentQueueLock)
            {
                _messageBufferQueue[_messageCurentQueue].Enqueue(buff);
                _messageOffsetIdQueue[_messageCurentQueue].Enqueue(offsetId);
            }
            
        }

        public void SaveMsgToDataBaseBulk(DBHelper dbHelper)
        {
            int cnt = _messageBufferQueue[_messageCurentQueue].Count;
            if (cnt == 0)
                return;
            int prevMessageCurentList = 0;
            lock (_messageCurentQueueLock)
            {
                prevMessageCurentList = _messageCurentQueue;
                if (prevMessageCurentList == 0)
                    _messageCurentQueue = 1;
                if (prevMessageCurentList == 1)
                    _messageCurentQueue = 0;
            }
   
            var buff = _messageBufferQueue[prevMessageCurentList].ToArray();
            bool res = dbHelper.EfBulkInsertBufferAsync(MessagePropertyKey, buff, _cancellationToken).Result;

            _messageBufferQueue[prevMessageCurentList].Clear();
            if(res)
            {
                IncreaseIncomingMessagesCounter();
                IncreasePendingEtlMessages(buff.Length);
            }
            
            ulong[] offsets = _messageOffsetIdQueue[prevMessageCurentList].ToArray();
            if (MQChanel is RabbitMQChannel rabbitChannel)
            {
                // RabbitMQ: one multiple-ACK is used only for a provably contiguous, fully
                // committed prefix; otherwise the method falls back to individual ACKs.
                rabbitChannel.AcknowledgeFlushedBatch(offsets, res);
                if (!res)
                {
                    foreach (var offsetId in offsets)
                        rabbitChannel.RejectMessageAsync(offsetId).Wait();
                }
            }
            else
            {
                foreach (var offsetId in offsets)
                {
                    if (MQChanel != null && MQChanel.IsOpen)
                    {
                        if (res)
                            MQChanel.AcknowledgeMessageAsync(offsetId).Wait();
                        else
                            MQChanel.RejectMessageAsync(offsetId).Wait();
                    }
                }
            }
            if (MQChanel != null && MQChanel.IsOpen)
                _messageOffsetIdQueue[prevMessageCurentList].Clear();
            if (!res) //Сбрасываем все сообщения назад в очередь
            {
                lock (_messageCurentQueueLock)
                {
                    foreach (var offsetId in _messageOffsetIdQueue[_messageCurentQueue])
                    {
                        if (MQChanel != null && MQChanel.IsOpen)
                        {
                            MQChanel.RejectMessageAsync(offsetId).Wait();
                        }
                    }
                    _messageBufferQueue[_messageCurentQueue].Clear();
                    _messageOffsetIdQueue[_messageCurentQueue].Clear();

                }
            }


        }

    }

}
