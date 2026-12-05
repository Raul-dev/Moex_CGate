using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using MQ.bll.Common;
using MQ.bll.Kafka;
using MQ.bll.RabbitMQ;
using RabbitMQ.Client;
using Serilog;
using Serilog.Context;
using System.Text;
using System.Threading;

namespace MQ.bll
{
    public class ReceiveAllMessages
    {
        BllOption _option;
        CancellationToken _cancellationToken;                         // Local for worker
        CancellationTokenSource cts = new CancellationTokenSource();  // Local for worker
        CancellationToken _cancellationTokenGlobal;                   // Global for application
        MQSession? _MQSession;
        Thread? _bulkThread;
        IQueueChannel? _channel;
        int _executionCount;
        string? _errorMessage;
        public int GetExecutionCount()
        {
            return _executionCount;
        }
        public ReceiveAllMessages(BllOption bllOption, CancellationToken cancellationToken)
        {
            _cancellationToken = cts.Token;
            _cancellationTokenGlobal = cancellationToken;
            _option = bllOption;
           
        }
        public async Task ProcessLauncherAsync()
        {
            _executionCount = 0;
            var tcs = new TaskCompletionSource<int>();
            string errorMessage="";
            try
            {
                LogContext.PushProperty("WorkerLogPrefix", _option.LogPrefix);
                Log.Information("Worker initialisation");
                if (String.IsNullOrEmpty(_option.DataBaseServSettings.ServerName) || String.IsNullOrEmpty(_option.DataBaseServSettings.DataBase))
                {
                    errorMessage = "Empty DataBase or Server DB";
                    _errorMessage += errorMessage + ";";
                    Log.Error(errorMessage);
                    return;
                }
                else
                {
                    Log.Information("Database Server:{0}, DB:{1}", _option.DataBaseServSettings.ServerName, _option.DataBaseServSettings.DataBase);
                    Log.Information("Effective mode: IsMultipleMessages={0} (batch buffer insert), IsConfirmMsgAndRemoveFromQueue={1}, SessionMode={2}, Prefetch={3}, DiagnosticNoSql={4}",
                        _option.IsMultipleMessages, _option.IsConfirmMsgAndRemoveFromQueue, _option.SessionMode, _option.RabbitPrefetchCount, _option.IsDiagnosticNoSql);
                }
                //For Debug
                //Log.Information(_option.DataBaseServSettings.GetConnection());
                _MQSession = new MQSession(_option, _cancellationToken);
                long sessionId = _MQSession.StartSessionProcessing();
                if (sessionId == -1)
                {
                    errorMessage = "SessionId -1";
                    _errorMessage += errorMessage + ";";
                    Log.Error("SessionId -1");
                    return;
                }

                int result = await InitFactory();
                if (_MQSession.SessionMode != SessionModeEnum.BufferOnly)
                    _MQSession.RunEtlThread("All");
                while (!_cancellationToken.IsCancellationRequested && !_cancellationTokenGlobal.IsCancellationRequested && result == 0)
                {
                    _executionCount++;
                    await Task.Delay(50000, _cancellationTokenGlobal);

                    Log.Debug("Worker running. Count: {Count}, Connection channel state: {state}", _executionCount, _channel!.IsOpen);
                }
                _executionCount = 0;
            }
            catch (Exception ex)
            {
                _errorMessage += ex.Message + ";";
                Log.Error(ex.Message);
            }
            finally
            {
                CancelAll(_cancellationTokenGlobal.IsCancellationRequested);
                _errorMessage = "";
            }
        }

        public void StartBulkThread()
        {
            if (_bulkThread == null)
            {
                _bulkThread = new Thread(BulkThread);
                _bulkThread.Name = "BulkThread";
            }

            if (!_bulkThread.IsAlive)
            {
                _bulkThread.Start(_cancellationToken);

            }
        }
        public void BulkThread(object? sender)
        {
            if (sender is null)
                return;
            CancellationToken token = (CancellationToken)sender;
            int hash = Thread.CurrentThread.GetHashCode();
            Log.Debug("Start Bulk Thread hash {0}", hash);
            int i = 0;

            while (true)
            {
                if (token.IsCancellationRequested)
                {
                    Log.Debug("Bulk Thread hash, In iteration {1}, cancellation has been requested...", hash, i);
                    break;
                }

                try
                {
                    _MQSession!.SaveMsgToDataBaseBulk();
                }
                catch (Exception ex)
                {
                    Log.Error("Bulk thread error: {0}.", ex.Message);

                }

                token.WaitHandle.WaitOne(_option.BulkFlushIntervalMs);
                i++;
            }
        }

        public async Task<int> InitFactory()
        {
            int res = 0;
            if (_MQSession!.SessionMode == SessionModeEnum.BufferOnly ||
                _MQSession.SessionMode == SessionModeEnum.FullMode ||
                _MQSession.SessionMode == SessionModeEnum.WhileGet
                )
            {
                //Log.Debug($@"Creating MQ factory connection: Host={_MQSettings.Host}, Port={_MQSettings.Port}, Mode={_MQSession.SessionMode.ToString()}.");

                _channel = _option.IsKafka ? new KafkaChannel(_option, _cancellationToken) : new RabbitMQChannel(_option, _cancellationToken);
                Random rnd = new Random();
                try
                {
                    if (_MQSession.SessionMode != SessionModeEnum.WhileGet)
                    {
                        Log.Debug($@"Starting Consumer subscription.");

                        await _channel!.InitSetup(_MQSession, false, true);
                        // Channel must be visible to MQMessagePropertyKey before the first
                        // bulk flush: otherwise the first batch is inserted but never ACKed
                        // (delivery tags 1..N stay unacked and prefetch stops forever).
                        _MQSession.SetChannel(_channel);
                        if (_option.IsMultipleMessages)
                            StartBulkThread();
                    }
                    else
                    {
                        await _channel!.InitSetup(_MQSession, false, false);
                        _MQSession.SetChannel(_channel);
                    }
                }catch(Exception ex)
                {
                    _errorMessage += ex.Message + ";";
                    Log.Error(ex.Message);
                    res = 1;
                }

            }
            return res;
        }
       
        public Task TaskCompletionSourceWithCancelation(CancellationToken cancellationToken) { 
            
            var tcs = new TaskCompletionSource<bool>();
            cancellationToken.Register(s => tcs.SetResult(true), tcs);
            return tcs.Task;
        }
        public void CancelAll(bool IsUserFinished = false)
        {

            
            if(!cts.IsCancellationRequested)
                cts.Cancel();
            CleanProcess(IsUserFinished);
        }
        private void CleanProcess(bool IsUserFinished = false)
        {

            if (_channel != null)
            {
                _channel!.CloseAsync();
                
            }
            if (_MQSession != null)
            {
                _MQSession!.FinishSessionProcessing( _errorMessage, IsUserFinished);

                _MQSession.CleanProcess();
            }

        }
    }
}
