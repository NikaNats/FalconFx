using Confluent.Kafka;
using Confluent.Kafka.Admin;
using FalconFX.MatchingEngine;
using FalconFX.Protos;
using FalconFX.ServiceDefaults;
using FluentAssertions;
using Google.Protobuf;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.Kafka;

namespace FalconFX.IntegrationTests.Pipeline;

/// <summary>
///     Runs the engine and its Kafka worker against a real broker to cover snapshot verification:
///     topic identity, watermarks and replay across restarts.
/// </summary>
public class EngineRestartTests : IAsyncLifetime
{
    private static readonly TimeSpan WaitLimit = TimeSpan.FromSeconds(45);

    private readonly KafkaContainer _kafka = new KafkaBuilder("confluentinc/cp-kafka:7.6.12").Build();
    private readonly string _snapshotDirectory = Directory.CreateTempSubdirectory("falconfx-restart-").FullName;

    private string SnapshotFile => Path.Combine(_snapshotDirectory, "orderbook.snapshot.bin");

    public async ValueTask InitializeAsync()
        => await _kafka.StartAsync(TestContext.Current.CancellationToken);

    public async ValueTask DisposeAsync()
    {
        await _kafka.DisposeAsync();
        Directory.Delete(_snapshotDirectory, recursive: true);
    }

    [Fact]
    public async Task Restart_ShouldKeepRestingOrders_UntilTheOrderTopicIsRecreated()
    {
        var token = TestContext.Current.CancellationToken;
        var bootstrap = _kafka.GetBootstrapAddress();

        // 1. A sell order rests in the book and the engine stops cleanly.
        await using (var first = await RunningEngine.StartAsync(bootstrap, _snapshotDirectory))
        {
            await ProduceAsync(bootstrap, Order(1001, side: 2));
            await first.WaitForOrdersAsync(1);
        }

        File.Exists(SnapshotFile).Should().BeTrue();

        // 2. The buy arrives while the engine is down and must match the restored sell.
        await ProduceAsync(bootstrap, Order(1002, side: 1));
        await using (var second = await RunningEngine.StartAsync(bootstrap, _snapshotDirectory))
        {
            await second.WaitForOrdersAsync(1);
            var trade = ConsumeTrade(bootstrap);
            trade.MakerOrderId.Should().Be(1001);
            trade.TakerOrderId.Should().Be(1002);

            // Leave another resting order behind for the next step.
            await ProduceAsync(bootstrap, Order(1003, side: 2));
            await second.WaitForOrdersAsync(2);
        }

        // 3. A recreated topic is a different log: the snapshot must not be applied to it.
        using (var admin = new AdminClientBuilder(new AdminClientConfig { BootstrapServers = bootstrap }).Build())
            await admin.DeleteTopicsAsync(["orders"]);
        await Task.Delay(TimeSpan.FromSeconds(3), token);

        await using (var third = await RunningEngine.StartAsync(bootstrap, _snapshotDirectory))
        {
            await WaitUntilAsync(() => File.Exists(SnapshotFile + ".stale"), third, "stale snapshot set aside");
            await ProduceAsync(bootstrap, Order(1004, side: 1));
            await third.WaitForOrdersAsync(1);
            third.Engine.TradesMatched.Should().Be(0);
        }
    }

    private static SubmitOrderRequest Order(long id, int side) => new()
    {
        Id = id, Side = side, Price = 100, Quantity = 10, Symbol = "EURUSD"
    };

    private static async Task ProduceAsync(string bootstrap, SubmitOrderRequest order)
    {
        using var producer = new ProducerBuilder<long, byte[]>(
            new ProducerConfig { BootstrapServers = bootstrap }).Build();
        await producer.ProduceAsync("orders", new Message<long, byte[]>
        {
            Key = KafkaPartitioning.GetSymbolKey(order.Symbol),
            Value = order.ToByteArray()
        }, TestContext.Current.CancellationToken);
    }

    private static TradeExecuted ConsumeTrade(string bootstrap)
    {
        using var consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
        {
            BootstrapServers = bootstrap,
            GroupId = "restart-verification",
            AutoOffsetReset = AutoOffsetReset.Earliest
        }).Build();
        consumer.Subscribe("trades");

        var result = consumer.Consume(WaitLimit);
        result.Should().NotBeNull("a trade should have been published");
        var trade = TradeExecuted.Parser.ParseFrom(result!.Message.Value);
        consumer.Close();
        return trade;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, RunningEngine engine, string description)
    {
        var deadline = DateTime.UtcNow + WaitLimit;
        while (!condition())
        {
            engine.ThrowIfFaulted();
            Assert.True(DateTime.UtcNow < deadline, $"Timed out waiting for: {description}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    private sealed class RunningEngine : IAsyncDisposable
    {
        private readonly IProducer<long, TradeExecuted> _producer;
        private readonly IConsumer<Ignore, byte[]> _consumer;
        private readonly KafkaWorker _worker;

        private RunningEngine(string bootstrap, string snapshotDirectory)
        {
            _producer = new ProducerBuilder<long, TradeExecuted>(
                    new ProducerConfig { BootstrapServers = bootstrap, Acks = Acks.All, EnableIdempotence = true })
                .SetKeySerializer(Serializers.Int64)
                .SetValueSerializer(new TradeSerializer())
                .Build();
            _consumer = new ConsumerBuilder<Ignore, byte[]>(new ConsumerConfig
            {
                BootstrapServers = bootstrap,
                GroupId = "matching-engine",
                AutoOffsetReset = AutoOffsetReset.Earliest,
                EnableAutoCommit = true,
                EnableAutoOffsetStore = false
            }).Build();

            Engine = new EngineWorker(NullLogger<EngineWorker>.Instance, _producer, options: new EngineOptions
            {
                SnapshotDirectory = snapshotDirectory,
                RequireSnapshotVerification = true,
                OrderPoolSize = 10_000
            });

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:kafka"] = bootstrap })
                .Build();
            _worker = new KafkaWorker(NullLogger<KafkaWorker>.Instance, Engine, _consumer, configuration);
        }

        public EngineWorker Engine { get; }

        public static async Task<RunningEngine> StartAsync(string bootstrap, string snapshotDirectory)
        {
            var running = new RunningEngine(bootstrap, snapshotDirectory);
            await running.Engine.StartAsync(CancellationToken.None);
            await running._worker.StartAsync(CancellationToken.None);
            return running;
        }

        public Task WaitForOrdersAsync(long count)
            => WaitUntilAsync(() => Engine.OrdersProcessed >= count, this, $"{count} processed orders");

        public void ThrowIfFaulted()
        {
            if (_worker.ExecuteTask is { IsFaulted: true } worker) worker.GetAwaiter().GetResult();
            if (Engine.ExecuteTask is { IsFaulted: true } engine) engine.GetAwaiter().GetResult();
        }

        public async ValueTask DisposeAsync()
        {
            // Same order as the host: the Kafka worker stops first.
            await _worker.StopAsync(CancellationToken.None);
            await Engine.StopAsync(CancellationToken.None);
            _worker.Dispose();
            Engine.Dispose();
            _consumer.Dispose();
            _producer.Dispose();
        }
    }

    private sealed class TradeSerializer : ISerializer<TradeExecuted>
    {
        public byte[] Serialize(TradeExecuted data, SerializationContext context) => data.ToByteArray();
    }
}
