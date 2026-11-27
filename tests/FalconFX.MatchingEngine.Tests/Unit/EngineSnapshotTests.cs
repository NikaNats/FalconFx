using System.Security.Cryptography;
using System.Text;
using Confluent.Kafka;
using FalconFX.MatchingEngine.Models;
using FluentAssertions;
using static FalconFX.MatchingEngine.Tests.EngineTestHelpers;

namespace FalconFX.MatchingEngine.Tests.Unit;

public class EngineSnapshotTests
{
    private static readonly TopicPartition Orders = new("orders", 0);

    private static readonly Order RestingSell = new(1, OrderSide.Sell, 100, 10, accountId: 7, symbol: "EURUSD");
    private static readonly Order CrossingBuy = new(2, OrderSide.Buy, 100, 10, accountId: 8, symbol: "EURUSD");

    private static EngineOptions Options(TempDirectory directory, TimeSpan? interval = null, bool verify = false)
        => new()
        {
            SnapshotDirectory = directory.Path,
            SnapshotInterval = interval ?? TimeSpan.FromHours(1),
            RequireSnapshotVerification = verify,
            OrderPoolSize = 10_000
        };

    /// <summary>Runs an engine until one sell order from offset 5 rests, then stops it cleanly.</summary>
    private static async Task WriteSnapshotWithRestingOrderAsync(TempDirectory directory, string sourceId)
    {
        using var engine = CreateEngine(new FakeTradeProducer(), Options(directory), enableSnapshot: true);
        engine.VerifySnapshotSource(sourceId, _ => throw new InvalidOperationException("Nothing to verify."));
        await engine.StartAsync(CancellationToken.None);
        await engine.SubmitAsync(RestingSell, new TopicPartitionOffset(Orders, 5));
        await engine.StopAsync(CancellationToken.None);
    }

    private static WatermarkOffsets Range(long low, long high) => new(new Offset(low), new Offset(high));

    [Fact]
    public async Task Restart_ShouldRestoreRestingOrdersAndReplayPosition()
    {
        using var directory = new TempDirectory();
        await WriteSnapshotWithRestingOrderAsync(directory, "topic-a");

        var producer = new FakeTradeProducer();
        using var engine = CreateEngine(producer, Options(directory, verify: true), enableSnapshot: true);
        engine.LoadedSnapshotOffsets.Should().ContainKey(Orders).WhoseValue.Should().Be(5);
        engine.VerifySnapshotSource("topic-a", _ => Range(0, 6));
        await engine.StartAsync(CancellationToken.None);

        await engine.SubmitAsync(CrossingBuy);
        await engine.StopAsync(CancellationToken.None);

        producer.ProducedCount.Should().Be(1);
        producer.LastMakerOrderId.Should().Be(RestingSell.Id);
    }

    [Fact]
    public async Task IdleEngine_ShouldSnapshotWithoutWaitingForMoreOrders()
    {
        using var directory = new TempDirectory();
        using var engine = CreateEngine(new FakeTradeProducer(),
            Options(directory, TimeSpan.FromMilliseconds(50)), enableSnapshot: true);
        await engine.StartAsync(CancellationToken.None);

        await engine.SubmitAsync(RestingSell);

        await WaitUntilAsync(() => File.Exists(directory.SnapshotFile), "idle snapshot");
        await engine.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task BusyEngine_ShouldSnapshotWhileOrdersAreStillQueued()
    {
        using var directory = new TempDirectory();
        using var engine = CreateEngine(new FakeTradeProducer(),
            Options(directory, TimeSpan.Zero), enableSnapshot: true);
        using var release = new ManualResetEventSlim();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Everything is queued before the start, so the matching thread never goes idle before
        // it reaches the blocking order.
        for (var id = 1; id <= 600; id++)
            engine.EnqueueOrder(new Order(id, OrderSide.Sell, 100, 1, symbol: "EURUSD"));
        engine.TryEnqueueOrder(new OrderEnvelope(
            new Order(601, OrderSide.Sell, 100, 1, symbol: "EURUSD"),
            OnProcessed: _ =>
            {
                reached.SetResult();
                release.Wait(WaitLimit);
            }));

        await engine.StartAsync(CancellationToken.None);
        await reached.Task.WaitAsync(WaitLimit, TestContext.Current.CancellationToken);

        await WaitUntilAsync(() => File.Exists(directory.SnapshotFile), "snapshot under load");

        release.Set();
        await engine.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task Snapshot_ShouldWaitForTradeDeliveryBeforeReplacingTheFile()
    {
        using var directory = new TempDirectory();
        var producer = new FakeTradeProducer { HoldDeliveries = true };
        using var engine = CreateEngine(producer,
            Options(directory, TimeSpan.FromMilliseconds(20)), enableSnapshot: true);

        engine.EnqueueOrder(RestingSell);
        engine.EnqueueOrder(CrossingBuy);
        await engine.StartAsync(CancellationToken.None);
        await WaitUntilAsync(() => producer.ProducedCount == 1, "trade produced");

        await Task.Delay(300, TestContext.Current.CancellationToken);
        File.Exists(directory.SnapshotFile).Should().BeFalse("the trade is not on the broker yet");

        producer.ReleaseDeliveries();

        await WaitUntilAsync(() => File.Exists(directory.SnapshotFile), "snapshot after delivery");
        await engine.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task SnapshotOfAnotherTopic_ShouldBeSetAsideAndNotRestored()
    {
        using var directory = new TempDirectory();
        await WriteSnapshotWithRestingOrderAsync(directory, "topic-a");

        var producer = new FakeTradeProducer();
        using var engine = CreateEngine(producer, Options(directory, verify: true), enableSnapshot: true);
        engine.VerifySnapshotSource("topic-b", _ => Range(0, 100));

        engine.LoadedSnapshotOffsets.Should().BeEmpty();
        File.Exists(directory.SnapshotFile + ".stale").Should().BeTrue();

        await engine.StartAsync(CancellationToken.None);
        await engine.SubmitAsync(CrossingBuy);
        await engine.StopAsync(CancellationToken.None);
        producer.ProducedCount.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 0)] // log ends before the replay position
    [InlineData(10, 20)] // needed offsets already deleted
    public async Task SnapshotWithMissingReplayOffsets_ShouldStopTheEngine(long low, long high)
    {
        using var directory = new TempDirectory();
        await WriteSnapshotWithRestingOrderAsync(directory, "topic-a");

        using var engine = CreateEngine(new FakeTradeProducer(),
            Options(directory, verify: true), enableSnapshot: true);

        var verify = () => engine.VerifySnapshotSource("topic-a", _ => Range(low, high));

        verify.Should().Throw<InvalidOperationException>().WithMessage("*Orders are missing*");
        File.Exists(directory.SnapshotFile).Should().BeTrue();
    }

    [Fact]
    public async Task VersionOneSnapshot_ShouldStillBeRestored()
    {
        using var directory = new TempDirectory();
        var book = new OrderBook(90, 110, 100);
        book.ProcessOrder(RestingSell, _ => { });

        // The previous format: offsets, books, SHA-256 (no header, no source id).
        using var payload = new MemoryStream();
        using (var writer = new BinaryWriter(payload, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(1);
            writer.Write(Orders.Topic);
            writer.Write(0);
            writer.Write(5L);
            writer.Write(1);
            writer.Write("EURUSD");
            book.WriteSnapshot(writer);
        }

        var bytes = payload.ToArray();
        await File.WriteAllBytesAsync(directory.SnapshotFile, [.. bytes, .. SHA256.HashData(bytes)],
            TestContext.Current.CancellationToken);

        var producer = new FakeTradeProducer();
        using var engine = CreateEngine(producer, Options(directory), enableSnapshot: true);
        await engine.StartAsync(CancellationToken.None);
        await engine.SubmitAsync(CrossingBuy);
        await engine.StopAsync(CancellationToken.None);

        engine.LoadedSnapshotOffsets.Should().ContainKey(Orders);
        producer.LastMakerOrderId.Should().Be(RestingSell.Id);
    }

    [Fact]
    public void CorruptSnapshot_ShouldBeKeptAsideAndStartEmpty()
    {
        using var directory = new TempDirectory();
        File.WriteAllBytes(directory.SnapshotFile, new byte[100]);

        using var engine = CreateEngine(new FakeTradeProducer(), Options(directory), enableSnapshot: true);

        engine.LoadedSnapshotOffsets.Should().BeEmpty();
        File.Exists(directory.SnapshotFile).Should().BeFalse();
        File.Exists(directory.SnapshotFile + ".stale").Should().BeTrue();
    }
}
