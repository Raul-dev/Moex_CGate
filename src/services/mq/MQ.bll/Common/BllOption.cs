using MQ.dal;
using System.Diagnostics;

namespace MQ.bll.Common
{
    [DebuggerDisplay($"{{{nameof(GetDebuggerDisplay)}(),nq}}")]
    public class BllOption
    {
        public string Name { get; set; } = "";  
        public bool IsEnabled { get; set; } = false;
        public string LogPrefix { get; set; } = ""; // Used as LogPrefix parameter WorkerLogPrefix
        /*
        //DB Server name
        public string ServerName { get; set; } = "";

        //Database name
        public string DatabaseName { get; set; } = "";
        public int Port { get; set; }
        public string User { get; set; } = "";
        public string Password { get; set; } = "";
        */
        public SqlServerType ServerType { get; set; } = SqlServerType.mssql;
        public SqlServerType GenerationServerType { get; set; } = SqlServerType.mssql;

        public string OutputJsonFile { get; set; } = "";
        public string InputJsonFile { get; set; } = "";
        public bool IsConfirmMsgAndRemoveFromQueue { get; set; } = false;
        public SessionModeEnum SessionMode
        {
            get => DataBaseServSettings?.SessionMode ?? SessionModeEnum.BufferOnly;
        }
        public int Iteration { get; set; }
        public int PauseMs { get; set; }

        public bool IsKafka { get; set; } = false;
        // Historical default (Nov 2024): batch insert into the buffer table. Can be overridden
        // explicitly in configuration or with GetMsg --multiple-messages.
        public bool IsMultipleMessages { get; set; } = true; // Bulk insert
        public int RabbitPrefetchCount { get; set; } = 20000;
        public int EtlPauseMs { get; set; } = 1000;
        // 500 ms keeps the prefetch pipeline moving; measured faster than the historical 1 s
        // flush on the current stand while lowering commit/ACK latency.
        public int BulkFlushIntervalMs { get; set; } = 500;
        // Diagnostic-only: consume and acknowledge without writing to SQL (transport ceiling test).
        public bool IsDiagnosticNoSql { get; set; } = false;
        public KafkaSettings? KafkaServSettings { get; set; }
        public RabbitMQSettings? RabbitMQServSettings { get; set; }
        public CopyMsgSettings? CopyMsgSettings { get; set; }
        public required DataBaseSettings DataBaseServSettings { get; set; } = new DataBaseSettings();
        //Mongo
        //MongoSettings
        public bool MongoEnable { get; set; } = false;
        public MongoSettings? MongoServSettings { get; set; }

        public BllOption()
        {
            DataBaseServSettings  = new DataBaseSettings();
        }

        private string GetDebuggerDisplay()
        {
            return ToString();
        }
        public override string ToString()
        {
            string ret = "{";
            ret += Name;
            ret += ",";
            ret += DataBaseServSettings?.ServerName ?? "";
            ret += ",";
            ret += SessionMode;
            ret += "}";
            return ret;
        }
    }
}
