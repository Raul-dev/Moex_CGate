using CommandLine;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using MQ.bll;
using MQ.bll.Common;
using MQ.OptionModels;

namespace MQ.OptionModels
{
    [Verb("GetMsg", isDefault: false, HelpText = "Get Message.")]
    public class GetMsgOptions : BaseOptions
    {

        [Option('r', "Confirm Msg and remove it from RabbitMQ Queue.", Required = false, Default = true, HelpText = "IsRemoveFromQueue.")]
        public bool? IsConfirmMsgAndRemoveFromQueue { get; set; }

        [Option('g', "Get session mode.", Required = false, Default = "FullMode", HelpText = "Get session mode. bufferonly, whileget, etlonly")]
        public string SessionMode { get; set; } = "FullMode";

        [Option('m', "multiple-messages", Required = false, HelpText = "Bulk (multiple messages) insert mode. Omit to use the configured/default value. true - batch insert into buffer table; false - one insert per message.")]
        public bool? IsMultipleMessages { get; set; }

        [Option("prefetch", Required = false, HelpText = "RabbitMQ prefetch (QoS) count. Default 20000.")]
        public int? PrefetchCount { get; set; }

        [Option("etl-pause-ms", Required = false, HelpText = "Pause between ETL procedure calls in ms. Default 1000.")]
        public int? EtlPauseMs { get; set; }

        [Option("bulk-flush-ms", Required = false, HelpText = "Buffer flush interval in ms for batch mode. Default 500.")]
        public int? BulkFlushIntervalMs { get; set; }

        [Option("diagnostic-no-sql", Required = false, Default = false, HelpText = "Diagnostic only: consume and ACK without writing to SQL (transport ceiling).")]
        public bool DiagnosticNoSql { get; set; }

        public override void InitBllOption(BllOption blloption, IConfiguration configuration)
        {
            base.InitBllOption(blloption, configuration);
            
            if (IsMultipleMessages.HasValue)
                blloption.IsMultipleMessages = IsMultipleMessages.Value;
            if (PrefetchCount.HasValue)
                blloption.RabbitPrefetchCount = PrefetchCount.Value;
            if (EtlPauseMs.HasValue)
                blloption.EtlPauseMs = EtlPauseMs.Value;
            if (BulkFlushIntervalMs.HasValue)
                blloption.BulkFlushIntervalMs = BulkFlushIntervalMs.Value;

            blloption.IsDiagnosticNoSql = DiagnosticNoSql;
            blloption.IsConfirmMsgAndRemoveFromQueue = IsConfirmMsgAndRemoveFromQueue ?? false;
            switch (SessionMode.ToLower()) {
                case "bufferonly":
                    blloption.DataBaseServSettings.SessionMode = SessionModeEnum.BufferOnly;
                    break;
                case "whileget":
                    blloption.DataBaseServSettings.SessionMode = SessionModeEnum.WhileGet;
                    break;
                case "etlonly":
                    blloption.DataBaseServSettings.SessionMode = SessionModeEnum.EtlOnly;
                    break;

                default:
                    blloption.DataBaseServSettings.SessionMode = SessionModeEnum.FullMode;
                    break;
            }
            blloption.RabbitMQServSettings = configuration.GetRequiredSection(nameof(RabbitMQSettings)).Get<RabbitMQSettings>() ?? throw new Exception("Have not config RabbitMQSettings");
            if (IsKafka)
            blloption.KafkaServSettings = configuration.GetRequiredSection(nameof(KafkaSettings)).Get<KafkaSettings>() ?? throw new Exception("Have not config KafkaSettings");
        }
    }
}
