using System.Diagnostics;
using Confluent.Kafka;
using FalconFX.MatchingEngine.Models;
using FalconFX.MatchingEngine.Services;
using FalconFX.Protos;
using FalconFX.ServiceDefaults;
using Google.Protobuf;

namespace FalconFX.MatchingEngine;

public sealed class KafkaWorker : BackgroundService
{
    private const string OrdersTopic = "orders";
    private const string TradesTopic = "trades";
    private const string ServiceName = "KafkaWorker";
    private const int OffsetDrainIntervalMessages = 1_000;
    private static readonly TimeSpan OffsetDrainIntervalTime = TimeSpan.FromMilliseconds(100);

    private readonly IConfiguration _config;
    private readonly IConsumer<Ignore, byte[]> _consumer;
    private readonly EngineWorker _engine;
    private readonly ILogger<KafkaWorker> _logger;

    public KafkaWorker(
        ILogger<KafkaWorker> logger,
        EngineWorker engine,
        IConsumer<Ignore, byte[]> consumer,
        IConfiguration config)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _engine = engine ?? throw new ArgumentNullException(nameof(engine));
        _consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogKafkaWorkerStarting(ServiceName);

        await KafkaUtils.WaitForBrokerReady(_config, _logger, stoppingToken).ConfigureAwait(false);
        await KafkaUtils.EnsureTopicExistsAsync(_config, _logger, OrdersTopic).ConfigureAwait(false);
        await KafkaUtils.EnsureTopicExistsAsync(_config, _logger, TradesTopic).ConfigureAwait(false);

        // Matching stays closed until the restored snapshot is known to belong to this log.
        await VerifySnapshotAsync(stoppingToken).ConfigureAwait(false);

        // Ensure ExecuteAsync awaits the actual consumer loop rather than returning a detached task.
        await Task.Run(() => StartConsumerLoopAsync(_consumer, stoppingToken), CancellationToken.None)
            .ConfigureAwait(false);
    }

    private async Task VerifySnapshotAsync(CancellationToken token)
    {
        const int maxAttempts = 10;
        for (var attempt = 1;; attempt++)
        {
            try
            {
                var topicId = await KafkaUtils.GetTopicIdAsync(_config, OrdersTopic, token).ConfigureAwait(false);
                _engine.VerifySnapshotSource(
                    topicId,
                    partition => _consumer.QueryWatermarkOffsets(partition, TimeSpan.FromSeconds(10)));
                return;
            }
            catch (KafkaException ex) when (attempt < maxAttempts)
            {
                // Metadata of a just-created topic can take a moment to reach the broker we ask.
                _logger.LogKafkaTransientError(ex.Error.Reason);
                await Task.Delay(TimeSpan.FromSeconds(1), token).ConfigureAwait(false);
            }
        }
    }

    private async Task StartConsumerLoopAsync(IConsumer<Ignore, byte[]> consumer, CancellationToken token)
    {
        consumer.Subscribe(OrdersTopic);
        _logger.LogConsumerLoopStarted();

        var sinceLastDrain = 0;
        var drainClock = Stopwatch.StartNew();

        // CRITICAL: drain inside the hot consume loop so offsets are stored continuously under
        // sustained load and queues never grow unboundedly.
        void DrainIfDue(bool force)
        {
            if (!force && ++sinceLastDrain < OffsetDrainIntervalMessages &&
                drainClock.Elapsed < OffsetDrainIntervalTime)
                return;

            DrainProcessedOffsets(consumer);
            sinceLastDrain = 0;
            drainClock.Restart();
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                DrainIfDue(force: true);

                try
                {
                    var result = consumer.Consume(TimeSpan.FromMilliseconds(10));

                    while (result?.Message?.Value is not null && !token.IsCancellationRequested)
                    {
                        // Multi-partition safe: check the snapshot boundary for EVERY consumed
                        // message, including ones arriving from other partitions inside this
                        // tight loop. Resting orders restored from disk are not double-counted.
                        if (_engine.LoadedSnapshotOffsets.TryGetValue(result.TopicPartition, out var snapshotOffset) &&
                            result.Offset.Value <= snapshotOffset)
                        {
                            var replayFrom = snapshotOffset + 1;
                            _logger.LogReplayingFromSnapshot(result.TopicPartition, replayFrom);
                            consumer.Seek(new TopicPartitionOffset(result.TopicPartition, replayFrom));
                            result = consumer.Consume(TimeSpan.Zero);
                            continue;
                        }

                        var envelope = ToEnvelope(result);
                        if (!_engine.TryEnqueueOrder(envelope))
                            await _engine.EnqueueOrderAsync(envelope, token).ConfigureAwait(false);

                        result = consumer.Consume(TimeSpan.Zero);
                        DrainIfDue(force: false);
                    }
                }
                catch (ConsumeException ex)
                {
                    if (ex.Error.IsFatal)
                    {
                        _logger.LogKafkaFatalError(ex.Error.Reason);
                        throw;
                    }

                    _logger.LogKafkaTransientError(ex.Error.Reason);
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Graceful shutdown
        }
        finally
        {
            // Coordinate shutdown: stop accepting input, let the engine drain everything it
            // already accepted, THEN drain offsets and close the consumer.
            _engine.CompleteInput();
            try
            {
                await _engine.MatchingCompletion.WaitAsync(TimeSpan.FromSeconds(15)).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                _logger.LogShutdownWarning("Timed out waiting for EngineWorker to drain during shutdown.");
            }
            catch (OperationCanceledException)
            {
                // Host is tearing down; still perform best-effort drain/close below.
            }
            catch (Exception ex)
            {
                // An engine fault must not skip the final drain/commit/close sequence.
                _logger.LogShutdownWarning($"Engine faulted during shutdown: {ex.Message}");
            }

            DrainProcessedOffsets(consumer);

            try
            {
                consumer.Commit();
            }
            catch (Exception ex)
            {
                _logger.LogKafkaTransientError($"Final offset commit failed: {ex.Message}");
            }

            try
            {
                consumer.Close();
            }
            catch
            {
                // Ignore close errors during teardown
            }

            _logger.LogKafkaWorkerStopped(ServiceName);
        }
    }

    /// <summary>
    ///     Parses and validates one order message. The delivery ticket is created here, in strict
    ///     Kafka consumption order, before any shard can process the envelope out of order.
    ///     Messages that cannot be executed become skip envelopes, so their offsets are stored
    ///     only after all earlier orders were processed.
    /// </summary>
    private OrderEnvelope ToEnvelope(ConsumeResult<Ignore, byte[]> result)
    {
        var offset = result.TopicPartitionOffset;
        var ticket = _engine.WatermarkTracker.CreateTicket(offset);

        SubmitOrderRequest request;
        try
        {
            request = SubmitOrderRequest.Parser.ParseFrom(result.Message.Value);
        }
        catch (InvalidProtocolBufferException ex)
        {
            _logger.LogKafkaBadMessage(ex.Message);
            return OrderEnvelope.Skip(offset, ticket);
        }

        if (OrderRequestValidator.Validate(request) is { } error)
        {
            _logger.LogKafkaInvalidOrder(request.Id, error);
            return OrderEnvelope.Skip(offset, ticket);
        }

        var traceContext = KafkaTracing.Extract(result.Message.Headers);

        if (request.Action == OrderAction.Cancel)
            return OrderEnvelope.Cancel(
                request.Id,
                request.AccountId,
                request.Symbol,
                offset,
                traceContext: traceContext,
                ticket: ticket);

        var order = new Order(
            request.Id,
            (OrderSide)request.Side,
            request.Price,
            request.Quantity,
            request.AccountId,
            request.Symbol,
            (OrderExecutionType)request.OrderType);

        // The offset travels with the order; it is stored only once the engine has matched it
        // and all trades were delivery-confirmed.
        return new OrderEnvelope(order, offset, TraceContext: traceContext, Ticket: ticket);
    }

    private void DrainProcessedOffsets(IConsumer<Ignore, byte[]> consumer)
    {
        // A single contiguous watermark covers every envelope (skip, cancel, rejection and
        // trade-producing orders), so no later offset can ever leapfrog an earlier one.
        _engine.DrainDeliveryWatermarks(consumer, _logger);
    }
}

internal static partial class KafkaWorkerLogExtensions
{
    [LoggerMessage(EventId = 201, Level = LogLevel.Information, Message = "🚀 {ServiceName} starting...")]
    public static partial void LogKafkaWorkerStarting(this ILogger logger, string serviceName);

    [LoggerMessage(EventId = 202, Level = LogLevel.Information,
        Message = "🚀 Kafka Consumer Loop Started. Subscribed to 'orders'.")]
    public static partial void LogConsumerLoopStarted(this ILogger logger);

    [LoggerMessage(EventId = 203, Level = LogLevel.Warning, Message = "Kafka transient consume error: {Reason}")]
    public static partial void LogKafkaTransientError(this ILogger logger, string reason);

    [LoggerMessage(EventId = 204, Level = LogLevel.Error, Message = "Kafka fatal error: {Reason}")]
    public static partial void LogKafkaFatalError(this ILogger logger, string reason);

    [LoggerMessage(EventId = 205, Level = LogLevel.Critical, Message = "Unhandled exception in Kafka Consumer loop.")]
    public static partial void LogKafkaWorkerCriticalError(this ILogger logger, Exception ex);

    [LoggerMessage(EventId = 206, Level = LogLevel.Error,
        Message = "Discarding unparsable order message: {Reason}")]
    public static partial void LogKafkaBadMessage(this ILogger logger, string reason);

    [LoggerMessage(EventId = 207, Level = LogLevel.Information,
        Message = "Replaying orders from snapshot boundary {Partition} @ {Offset}")]
    public static partial void LogReplayingFromSnapshot(this ILogger logger, TopicPartition partition, Offset offset);

    [LoggerMessage(EventId = 208, Level = LogLevel.Information, Message = "🛑 {ServiceName} stopped gracefully.")]
    public static partial void LogKafkaWorkerStopped(this ILogger logger, string serviceName);

    [LoggerMessage(EventId = 209, Level = LogLevel.Warning, Message = "Kafka shutdown: {Message}")]
    public static partial void LogShutdownWarning(this ILogger logger, string message);

    [LoggerMessage(EventId = 210, Level = LogLevel.Error,
        Message = "Discarding invalid order {OrderId}: {Reason}")]
    public static partial void LogKafkaInvalidOrder(this ILogger logger, long orderId, string reason);
}
