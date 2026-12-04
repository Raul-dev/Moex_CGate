namespace MQ.bll.RabbitMQ
{
    /// <summary>
    /// Decides when a flushed buffer may be acknowledged with a single RabbitMQ multiple-ACK.
    ///
    /// A multiple-ACK for tag N acknowledges every outstanding delivery up to N, so it is only
    /// safe when tags (ackBase, N] all belong to successfully committed batches. The tracker
    /// therefore advances <c>ackBase</c> only through a contiguous, committed prefix. Messages
    /// that are still in the other (filling) buffer leave a gap; the tracker waits for that tag
    /// on a later flush instead of skipping it. After a failed batch the tracker permanently
    /// falls back to individual ACKs, because a rejected tag must never be covered by a
    /// multiple-ACK.
    /// </summary>
    public sealed class DeliveryAckTracker
    {
        private readonly Func<ulong, bool, Task> _ack;
        private readonly object _sync = new();
        private readonly SortedSet<ulong> _committedTags = new();
        private ulong _ackBase;
        private bool _batchDisabled;

        public DeliveryAckTracker(Func<ulong, bool, Task> ack)
        {
            _ack = ack ?? throw new ArgumentNullException(nameof(ack));
        }

        /// <summary>Number of multiple-ACKs issued (diagnostics/tests).</summary>
        public int MultipleAckCount { get; private set; }

        /// <summary>True when the last ACK was a multiple-ACK (diagnostics/tests).</summary>
        public bool LastAckWasMultiple { get; private set; }

        /// <summary>Highest delivery tag covered by a multiple-ACK.</summary>
        public ulong AckBase
        {
            get { lock (_sync) return _ackBase; }
        }

        /// <summary>
        /// Registers the delivery tags of a flushed buffer. <paramref name="committed"/> is false
        /// when the SQL batch failed and the caller is going to reject those deliveries.
        /// </summary>
        public void Acknowledge(IReadOnlyCollection<ulong> deliveryTags, bool committed)
        {
            if (deliveryTags.Count == 0)
                return;

            if (!committed)
            {
                lock (_sync)
                    _batchDisabled = true;
                return;
            }

            ulong ackTo = 0;
            List<ulong>? individual = null;

            lock (_sync)
            {
                foreach (var tag in deliveryTags)
                    if (tag > _ackBase)
                        _committedTags.Add(tag);

                if (_batchDisabled)
                {
                    individual = _committedTags.ToList();
                    _committedTags.Clear();
                }
                else
                {
                    ulong previousBase = _ackBase;
                    while (_committedTags.Remove(_ackBase + 1))
                        _ackBase++;
                    if (_ackBase > previousBase)
                        ackTo = _ackBase;
                }
            }

            if (ackTo > 0)
            {
                _ack(ackTo, true).GetAwaiter().GetResult();
                MultipleAckCount++;
                LastAckWasMultiple = true;
                return;
            }

            LastAckWasMultiple = false;
            if (individual is not null)
            {
                foreach (var tag in individual.OrderBy(t => t))
                    _ack(tag, false).GetAwaiter().GetResult();
            }
        }
    }
}
