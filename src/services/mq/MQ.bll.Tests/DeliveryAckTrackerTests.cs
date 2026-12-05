using MQ.bll.RabbitMQ;
using Xunit;

namespace MQ.bll.Tests;

public class DeliveryAckTrackerTests
{
    private sealed class RecordingAck
    {
        public List<(ulong Tag, bool Multiple)> Calls { get; } = new();

        public Task Ack(ulong tag, bool multiple)
        {
            Calls.Add((tag, multiple));
            return Task.CompletedTask;
        }
    }

    [Fact]
    public void ContiguousCommittedBatch_UsesOneMultipleAck()
    {
        var recorder = new RecordingAck();
        var tracker = new DeliveryAckTracker(recorder.Ack);

        tracker.Acknowledge(Enumerable.Range(1, 100).Select(i => (ulong)i).ToArray(), committed: true);

        Assert.Single(recorder.Calls);
        Assert.Equal((100UL, true), recorder.Calls[0]);
        Assert.Equal(1, tracker.MultipleAckCount);
    }

    [Fact]
    public void GapIsWaitedFor_AndFilledByLaterFlush()
    {
        var recorder = new RecordingAck();
        var tracker = new DeliveryAckTracker(recorder.Ack);

        // Tag 3 is still in the other buffer, so only the contiguous prefix 1..2 can be acked.
        tracker.Acknowledge(new ulong[] { 1, 2, 4 }, committed: true);
        Assert.Single(recorder.Calls);
        Assert.Equal((2UL, true), recorder.Calls[0]);

        tracker.Acknowledge(new ulong[] { 3 }, committed: true);
        Assert.Equal(2, recorder.Calls.Count);
        Assert.Equal((4UL, true), recorder.Calls[1]);
        Assert.All(recorder.Calls, c => Assert.True(c.Multiple));
    }

    [Fact]
    public void HighTagsBeforePrefix_AreNotAckedEarly()
    {
        var recorder = new RecordingAck();
        var tracker = new DeliveryAckTracker(recorder.Ack);

        tracker.Acknowledge(new ulong[] { 5, 6 }, committed: true);
        Assert.Empty(recorder.Calls);

        tracker.Acknowledge(new ulong[] { 1, 2, 3, 4 }, committed: true);
        Assert.Single(recorder.Calls);
        Assert.Equal((6UL, true), recorder.Calls[0]);
        Assert.Equal(6UL, tracker.AckBase);
    }

    [Fact]
    public void FailedBatch_DisablesMultipleAckAndFallsBackToIndividual()
    {
        var recorder = new RecordingAck();
        var tracker = new DeliveryAckTracker(recorder.Ack);

        tracker.Acknowledge(new ulong[] { 1 }, committed: true);
        Assert.Equal((1UL, true), recorder.Calls[0]);

        tracker.Acknowledge(new ulong[] { 2 }, committed: false);

        tracker.Acknowledge(new ulong[] { 3 }, committed: true);
        Assert.Equal(2, recorder.Calls.Count);
        Assert.Equal((3UL, false), recorder.Calls[1]);
        Assert.DoesNotContain(recorder.Calls, c => c.Tag == 2UL);
        Assert.False(tracker.LastAckWasMultiple);
    }

    [Fact]
    public void InterleavedKeys_DoNotProduceAnUnsafeMultipleAck()
    {
        var recorder = new RecordingAck();
        var tracker = new DeliveryAckTracker(recorder.Ack);

        tracker.Acknowledge(new ulong[] { 1, 2, 4 }, committed: true);
        tracker.Acknowledge(new ulong[] { 3 }, committed: true);

        // Every ACK covers a fully committed contiguous prefix; no tag is skipped.
        Assert.Equal(2, recorder.Calls.Count);
        Assert.Equal((2UL, true), recorder.Calls[0]);
        Assert.Equal((4UL, true), recorder.Calls[1]);
    }
}
