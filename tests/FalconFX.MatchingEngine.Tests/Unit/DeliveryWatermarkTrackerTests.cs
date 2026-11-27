using Confluent.Kafka;
using FalconFX.MatchingEngine;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace FalconFX.MatchingEngine.Tests.Unit;

public class DeliveryWatermarkTrackerTests
{
    private static readonly TopicPartition Partition = new("orders", 0);

    [Fact]
    public void Ticket_ShouldReleaseOnlyAfterSealAndAllDeliveryReports()
    {
        var tracker = new DeliveryWatermarkTracker();
        var ticket = tracker.CreateTicket(new TopicPartitionOffset(Partition, 7));

        ticket.AddPendingTrade();
        ticket.AddPendingTrade();
        ticket.MarkTradeDelivered(isError: false);
        tracker.ReadyOffsets.Should().BeEmpty("the ticket is not sealed yet");

        ticket.Seal();
        tracker.ReadyOffsets.Should().BeEmpty("one trade is still outstanding");

        ticket.MarkTradeDelivered(isError: false);
        tracker.ReadyOffsets[Partition].Should().Be(7);
    }

    [Fact]
    public void FaultedDelivery_ShouldNeverReleaseOffset()
    {
        var tracker = new DeliveryWatermarkTracker();
        var ticket = tracker.CreateTicket(new TopicPartitionOffset(Partition, 3));

        ticket.AddPendingTrade();
        ticket.Seal();
        ticket.MarkTradeDelivered(isError: true);

        tracker.ReadyOffsets.Should().BeEmpty();
    }

    [Fact]
    public void InFlightOrFaultedHead_ShouldBlockSubsequentOffsetsFromAdvancingWatermark()
    {
        var tracker = new DeliveryWatermarkTracker();
        var p = new TopicPartition("orders", 0);

        var t0 = tracker.CreateTicket(new TopicPartitionOffset(p, 0));
        t0.AddPendingTrade();
        t0.Seal();

        // Offset 1 has zero trades and completes immediately, but MUST NOT jump past 0.
        var t1 = tracker.CreateTicket(new TopicPartitionOffset(p, 1));
        t1.Seal();
        tracker.ReadyOffsets.Should().BeEmpty();

        // Once offset 0 succeeds, the contiguous watermark advances cleanly to 1.
        t0.MarkTradeDelivered(isError: false);
        tracker.ReadyOffsets[p].Should().Be(1);

        // Offset 2 faults; offset 3 completes. The watermark MUST remain at 1.
        var t2 = tracker.CreateTicket(new TopicPartitionOffset(p, 2));
        t2.AddPendingTrade();
        t2.Seal();
        t2.MarkTradeDelivered(isError: true);

        var t3 = tracker.CreateTicket(new TopicPartitionOffset(p, 3));
        t3.Seal();

        tracker.ReadyOffsets[p].Should().Be(1);
    }

    [Fact]
    public void RingBuffer_ShouldGrowAndPreserveFifoOrderBeyondInitialCapacity()
    {
        const int count = 10_000;
        var tracker = new DeliveryWatermarkTracker();
        var p = new TopicPartition("orders", 0);

        var tickets = new DeliveryWatermarkTracker.OrderAckTicket[count];
        for (var i = 0; i < count; i++)
        {
            tickets[i] = tracker.CreateTicket(new TopicPartitionOffset(p, i));
            tickets[i].AddPendingTrade();
        }

        tracker.HasUnconfirmedDeliveries.Should().BeTrue();

        for (var i = 0; i < count; i++)
        {
            tickets[i].MarkTradeDelivered(isError: false);
            tickets[i].Seal();
        }

        tracker.ReadyOffsets[p].Should().Be(count - 1);
        tracker.HasUnconfirmedDeliveries.Should().BeFalse();
    }

    [Fact]
    public void RingGrowthAfterWrapAround_ShouldKeepDeliveryReportsValid()
    {
        const int initialCapacity = 4096;
        var tracker = new DeliveryWatermarkTracker();
        var p = new TopicPartition("orders", 0);

        // Advance the head past the initial ring so growth happens after wrap-around.
        for (var i = 0; i < initialCapacity; i++)
        {
            var seed = tracker.CreateTicket(new TopicPartitionOffset(p, i));
            seed.AddPendingTrade();
            seed.Seal();
            seed.MarkTradeDelivered(isError: false);
        }

        tracker.ReadyOffsets[p].Should().Be(initialCapacity - 1);

        // Force several growth steps while tickets are still in flight.
        var pending = new DeliveryWatermarkTracker.OrderAckTicket[5000];
        for (var i = 0; i < pending.Length; i++)
        {
            pending[i] = tracker.CreateTicket(new TopicPartitionOffset(p, initialCapacity + i));
            pending[i].AddPendingTrade();
        }

        for (var i = 0; i < pending.Length; i++)
        {
            pending[i].MarkTradeDelivered(isError: false);
            pending[i].Seal();
        }

        tracker.ReadyOffsets[p].Should().Be(initialCapacity + pending.Length - 1);
    }

    [Fact]
    public void RingBuffer_WhenWrappedAroundWithNonZeroHead_ShouldStillCompleteAfterResize()
    {
        var tracker = new DeliveryWatermarkTracker();
        var p = new TopicPartition("orders", 0);

        // Advance _head past zero.
        for (var i = 0; i < 500; i++)
            tracker.CreateTicket(new TopicPartitionOffset(p, i)).Seal();
        tracker.ReadyOffsets[p].Should().Be(499);

        // Keep 5,000 tickets in flight so the ring wraps and grows with head > 0.
        const int inFlight = 5_000;
        var tickets = new DeliveryWatermarkTracker.OrderAckTicket[inFlight];
        for (var i = 0; i < inFlight; i++)
        {
            tickets[i] = tracker.CreateTicket(new TopicPartitionOffset(p, 500 + i));
            tickets[i].AddPendingTrade();
            tickets[i].Seal();
        }

        for (var i = 0; i < inFlight; i++)
            tickets[i].MarkTradeDelivered(isError: false);

        tracker.ReadyOffsets[p].Should().Be(500 + inFlight - 1);
        tracker.HasUnconfirmedDeliveries.Should().BeFalse();
    }

    [Fact]
    public void UnconfirmedAndFaultedDeliveries_ShouldBeVisibleToSnapshotLogic()
    {
        var tracker = new DeliveryWatermarkTracker();
        var p = new TopicPartition("orders", 0);

        var t0 = tracker.CreateTicket(new TopicPartitionOffset(p, 0));
        t0.AddPendingTrade();
        t0.Seal();

        tracker.HasUnconfirmedDeliveries.Should().BeTrue();
        tracker.HasPermanentDeliveryFailure.Should().BeFalse();

        t0.MarkTradeDelivered(isError: false);
        tracker.HasUnconfirmedDeliveries.Should().BeFalse();

        var t1 = tracker.CreateTicket(new TopicPartitionOffset(p, 1));
        t1.AddPendingTrade();
        t1.Seal();
        t1.MarkTradeDelivered(isError: true);

        tracker.HasUnconfirmedDeliveries.Should().BeTrue();
        tracker.HasPermanentDeliveryFailure.Should().BeTrue();
    }

    [Fact]
    public async Task ConcurrentSealAndMarkTradeDelivered_ShouldNeverDropCompletion()
    {
        const int iterations = 50_000;
        var tracker = new DeliveryWatermarkTracker();
        var partition = new TopicPartition("orders", 0);

        for (var i = 0; i < iterations; i++)
        {
            var ticket = tracker.CreateTicket(new TopicPartitionOffset(partition, i));
            ticket.AddPendingTrade();

            using var startGate = new ManualResetEventSlim(false);

            var callbackTask = Task.Run(() =>
            {
                startGate.Wait();
                ticket.MarkTradeDelivered(isError: false);
            }, TestContext.Current.CancellationToken);

            startGate.Set();
            ticket.Seal();

            await callbackTask;
        }

        tracker.ReadyOffsets.Should().ContainKey(partition);
        tracker.ReadyOffsets[partition].Should().Be(iterations - 1);
    }

    [Fact]
    public void EnforceSnapshotCap_ShouldHoldCommitsUntilSnapshotAdvances_EvenAcrossStartup()
    {
        var tracker = new DeliveryWatermarkTracker();
        var p = new TopicPartition("orders", 0);

        // Startup restoration happens before any messages arrive in _windows.
        tracker.RecordSnapshotOffsets(new Dictionary<TopicPartition, long> { [p] = 5 });

        tracker.CreateTicket(new TopicPartitionOffset(p, 6)).Seal();
        tracker.CreateTicket(new TopicPartitionOffset(p, 7)).Seal();

        var consumer = Substitute.For<IConsumer<Ignore, byte[]>>();
        var logger = NullLogger.Instance;

        tracker.DrainTo(consumer, logger, enforceSnapshotCap: true);

        // Must store 6 (snapshot 5 + 1), NOT 8 (contiguous 7 + 1).
        consumer.Received(1).StoreOffset(new TopicPartitionOffset(p, 6));

        // Once the durable snapshot includes 7, commits advance to 8.
        tracker.RecordSnapshotOffsets(new Dictionary<TopicPartition, long> { [p] = 7 });
        tracker.DrainTo(consumer, logger, enforceSnapshotCap: true);
        consumer.Received(1).StoreOffset(new TopicPartitionOffset(p, 8));
    }

    [Fact]
    public void ReadyOffsets_ShouldKeepThePerPartitionHighWaterMark()
    {
        var tracker = new DeliveryWatermarkTracker();

        foreach (var offset in new long[] { 1, 5, 3, 9 })
            tracker.CreateTicket(new TopicPartitionOffset(Partition, offset)).Seal();

        tracker.ReadyOffsets[Partition].Should().Be(9);
    }
}
