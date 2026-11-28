using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net.Sockets;
using System.Threading.Channels;
using Confluent.Kafka;
using FalconFX.Protos;
using FalconFX.ServiceDefaults;
using FalconFX.TradeProcessor.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using StackExchange.Redis;

namespace FalconFX.TradeProcessor;

public readonly record struct TradeWorkItem(
    TradeBatchRow? Record,
    TopicPartitionOffset Offset,
    ActivityContext TraceContext = default)
{
    public static TradeWorkItem Skip(TopicPartitionOffset offset) => new(null, offset);
}

public sealed class Worker : BackgroundService
{
    private const int BatchSize = 10_000;
    private const string Topic = "trades";
    private const int OffsetDrainIntervalMessages = 1_000;
    private static readonly TimeSpan OffsetDrainIntervalTime = TimeSpan.FromMilliseconds(100);

    private static readonly Meter Meter = new("FalconFX.TradeProcessor");
    private static readonly ActivitySource ActivitySource = new("FalconFX.TradeProcessor");

    private static readonly Counter<long> TradesPersisted = Meter.CreateCounter<long>(
        "tradeprocessor.trades.persisted", "trades", "Total trades persisted to PostgreSQL");

    private static readonly Counter<long> TickerUpdates = Meter.CreateCounter<long>(
        "tradeprocessor.ticker.updates", "updates", "Total ticker updates published to Redis");

    private readonly IConfiguration _config;
    private readonly IConsumer<Ignore, byte[]> _consumer;

    // O(partitions) watermark instead of an unbounded per-message queue.
    private readonly ConcurrentDictionary<TopicPartition, long> _committedOffsets = new();
    private readonly ILogger<Worker> _logger;
    private readonly IConnectionMultiplexer _redis;
    private readonly Channel<(string Symbol, long Price)> _redisChannel;

    // Newest price per symbol of the batch being published (owned by the DB writer loop).
    private readonly Dictionary<string, long> _latestPrices = new(StringComparer.Ordinal);
    private readonly IServiceProvider _serviceProvider;
    private readonly Channel<TradeWorkItem> _tradeChannel;

    public Worker(
        ILogger<Worker> logger,
        IServiceProvider serviceProvider,
        IConsumer<Ignore, byte[]> consumer,
        IConnectionMultiplexer redis,
        IConfiguration config)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _serviceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
        _consumer = consumer ?? throw new ArgumentNullException(nameof(consumer));
        _redis = redis ?? throw new ArgumentNullException(nameof(redis));
        _config = config ?? throw new ArgumentNullException(nameof(config));

        _tradeChannel = Channel.CreateBounded<TradeWorkItem>(new BoundedChannelOptions(500_000)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = true
        });

        // The ticker is a latest-price view of already committed trades: if Redis stalls, the
        // oldest updates are discarded instead of slowing down persistence.
        _redisChannel = Channel.CreateBounded<(string Symbol, long Price)>(new BoundedChannelOptions(1_024)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogTradeProcessorStarting();

        await KafkaUtils.WaitForBrokerReady(_config, _logger, stoppingToken).ConfigureAwait(false);
        await KafkaUtils.EnsureTopicExistsAsync(_config, _logger, Topic).ConfigureAwait(false);

        await EnsureSchemaAsync(stoppingToken).ConfigureAwait(false);

        _consumer.Subscribe(Topic);
        _logger.LogKafkaConsumerSubscribed(Topic);

        using var faultCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var consumeToken = faultCts.Token;

        var consumeTask = Task.Run(() => ConsumeKafkaLoopAsync(consumeToken), CancellationToken.None);
        var dbTask = Task.Run(() => DbBatchWriterLoopAsync(stoppingToken, faultCts), CancellationToken.None);
        var redisTask = Task.Run(() => RedisPublisherLoopAsync(), CancellationToken.None);

        // Wait for either a fault in any worker OR host shutdown.
        var first = await Task.WhenAny(consumeTask, dbTask, redisTask).ConfigureAwait(false);

        // Stop the consumer and signal the sibling loops to wind down.
        await faultCts.CancelAsync().ConfigureAwait(false);

        // 1. Wait for the Kafka consumer to stop reading, then complete the input channel.
        //    A faulted loop must not skip the flush/commit/close below, so nothing throws yet.
        await consumeTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _tradeChannel.Writer.TryComplete();

        // 2. Let the DB writer flush every in-flight batch BEFORE committing offsets, and the
        //    Redis pump publish what was committed.
        await dbTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _redisChannel.Writer.TryComplete();
        await redisTask.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        // 3. NOW it is safe to store final offsets, commit and close the consumer.
        DrainAndStoreOffsets();
        try
        {
            _consumer.Commit();
        }
        catch (Exception ex)
        {
            _logger.LogKafkaCommitError($"Final commit failed: {ex.Message}");
        }

        try
        {
            _consumer.Close();
        }
        catch
        {
            // Best-effort close
        }

        // 4. Surface the fault that stopped the pipeline so the host restarts the service.
        if (first.IsFaulted)
            await first.ConfigureAwait(false);
        await Task.WhenAll(consumeTask, dbTask, redisTask).ConfigureAwait(false);
    }

    private async Task EnsureSchemaAsync(CancellationToken stoppingToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TradeDbContext>();
        await db.Database.ExecuteSqlRawAsync("""
                                             CREATE TABLE IF NOT EXISTS "Trades" (
                                                 "Id" bigint GENERATED BY DEFAULT AS IDENTITY PRIMARY KEY,
                                                 "TradeId" bigint NOT NULL,
                                                 "MakerOrderId" bigint NOT NULL,
                                                 "TakerOrderId" bigint NOT NULL,
                                                 "Price" bigint NOT NULL,
                                                 "Quantity" bigint NOT NULL,
                                                 "Symbol" text NOT NULL,
                                                 "Timestamp" bigint NOT NULL,
                                                 "InsertedAt" timestamp with time zone NOT NULL
                                             );
                                             -- Legacy volume upgrade MUST run before the unique
                                             -- index, otherwise old volumes without TradeId fail.
                                             DO $upgrade$
                                             BEGIN
                                                 IF NOT EXISTS (
                                                     SELECT 1 FROM information_schema.columns
                                                     WHERE table_schema = current_schema()
                                                       AND table_name = 'Trades'
                                                       AND column_name = 'TradeId'
                                                 ) THEN
                                                     ALTER TABLE "Trades" ADD COLUMN "TradeId" bigint;
                                                 END IF;

                                                 IF EXISTS (
                                                     SELECT 1 FROM information_schema.columns
                                                     WHERE table_schema = current_schema()
                                                       AND table_name = 'Trades'
                                                       AND column_name = 'TradeId'
                                                       AND is_nullable = 'YES'
                                                 ) THEN
                                                     UPDATE "Trades" SET "TradeId" = "Id" WHERE "TradeId" IS NULL;
                                                     ALTER TABLE "Trades" ALTER COLUMN "TradeId" SET NOT NULL;
                                                 END IF;
                                             END $upgrade$;

                                             CREATE UNIQUE INDEX IF NOT EXISTS "IX_Trades_TradeId" ON "Trades" ("TradeId");
                                             CREATE INDEX IF NOT EXISTS "IX_Trades_Symbol_Timestamp" ON "Trades" ("Symbol", "Timestamp");
                                             CREATE INDEX IF NOT EXISTS "IX_Trades_Timestamp" ON "Trades" ("Timestamp");
                                             """, stoppingToken).ConfigureAwait(false);
    }

    private async Task ConsumeKafkaLoopAsync(CancellationToken token)
    {
        var sinceLastDrain = 0;
        var drainClock = Stopwatch.StartNew();

        void DrainIfDue(bool force)
        {
            if (!force && ++sinceLastDrain < OffsetDrainIntervalMessages &&
                drainClock.Elapsed < OffsetDrainIntervalTime)
                return;

            DrainAndStoreOffsets();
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
                    var result = _consumer.Consume(TimeSpan.FromMilliseconds(10));

                    while (result?.Message?.Value is not null && !token.IsCancellationRequested)
                    {
                        // Redis publication happens only after the PostgreSQL commit (see
                        // PersistBatchWithRetryAsync) so clients never see phantom tickers.
                        var workItem = ToWorkItem(result);
                        if (!_tradeChannel.Writer.TryWrite(workItem))
                            await _tradeChannel.Writer.WriteAsync(workItem, token).ConfigureAwait(false);

                        result = _consumer.Consume(TimeSpan.Zero);
                        DrainIfDue(force: false);
                    }
                }
                catch (ConsumeException ex)
                {
                    if (ex.Error.IsFatal) throw;

                    _logger.LogKafkaConsumeWarning(ex.Error.Reason);
                    await Task.Delay(50, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }

    private TradeWorkItem ToWorkItem(ConsumeResult<Ignore, byte[]> result)
    {
        try
        {
            var trade = TradeExecuted.Parser.ParseFrom(result.Message.Value);
            return new TradeWorkItem(
                TradeBatchRow.FromProto(trade),
                result.TopicPartitionOffset,
                KafkaTracing.Extract(result.Message.Headers));
        }
        catch (Google.Protobuf.InvalidProtocolBufferException ex)
        {
            _logger.LogKafkaConsumeWarning($"Discarding unparsable trade: {ex.Message}");

            // The skip travels through the batch channel so its offset is released only after
            // every earlier trade has been committed.
            return TradeWorkItem.Skip(result.TopicPartitionOffset);
        }
    }

    private void DrainAndStoreOffsets()
    {
        foreach (var (partition, offset) in _committedOffsets)
            try
            {
                // StoreOffset expects the next offset to read (offset + 1)
                _consumer.StoreOffset(new TopicPartitionOffset(partition, offset + 1));
            }
            catch (Exception ex)
            {
                _logger.LogKafkaCommitError(ex.Message);
            }
    }

    private async Task DbBatchWriterLoopAsync(
        CancellationToken stoppingToken,
        CancellationTokenSource faultCts)
    {
        var batch = new List<TradeWorkItem>(BatchSize);
        var partitionOffsets = new Dictionary<TopicPartition, Offset>();
        var dataSource = _serviceProvider.GetRequiredService<NpgsqlDataSource>();

        try
        {
            // Drain until the channel is completed so in-flight items are flushed on graceful shutdown.
            while (await _tradeChannel.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (batch.Count < BatchSize && _tradeChannel.Reader.TryRead(out var item))
                    batch.Add(item);

                if (batch.Count == 0) continue;

                var hasRecords = false;
                foreach (var item in batch)
                    if (item.Record is not null)
                    {
                        hasRecords = true;
                        break;
                    }

                if (!hasRecords)
                {
                    // Poison-pill-only batch: nothing to persist, release offsets in order.
                    foreach (var item in batch)
                        MarkOffsetCommitted(item.Offset);
                    batch.Clear();
                    continue;
                }

                // If the host stops before or during a batch, grant the database a clean
                // 10-second grace period instead of aborting the COPY immediately.
                using var flushCts = new CancellationTokenSource();
                using var reg = stoppingToken.Register(
                    static state => ((CancellationTokenSource)state!).CancelAfter(TimeSpan.FromSeconds(10)),
                    flushCts);

                if (stoppingToken.IsCancellationRequested)
                    flushCts.CancelAfter(TimeSpan.FromSeconds(10));

                try
                {
                    await PersistBatchWithRetryAsync(dataSource, batch, partitionOffsets, flushCts.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    _logger.LogWarning(
                        "Shutdown 10s flush grace elapsed for {Count:N0} trades; Kafka will replay uncommitted offsets.",
                        batch.Count);
                    batch.Clear();
                    partitionOffsets.Clear();
                    break;
                }

                batch.Clear();
                partitionOffsets.Clear();
            }
        }
        catch (Exception)
        {
            await faultCts.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Test seam: feed a work item through the real batch pipeline without reflection.</summary>
    internal ValueTask EnqueueWorkItemForTest(TradeWorkItem item)
        => _tradeChannel.Writer.WriteAsync(item);

    private void MarkOffsetCommitted(TopicPartitionOffset offset)
    {
        _committedOffsets.AddOrUpdate(
            offset.TopicPartition,
            offset.Offset.Value,
            (_, existing) => Math.Max(existing, offset.Offset.Value));
    }

    private async Task PersistBatchWithRetryAsync(
        NpgsqlDataSource dataSource,
        List<TradeWorkItem> batch,
        Dictionary<TopicPartition, Offset> partitionOffsets,
        CancellationToken ct)
    {
        var retryDelay = TimeSpan.FromSeconds(1);
        const int maxRetries = 5;

        for (var attempt = 1;; attempt++)
            try
            {
                // Link sampled producer traces into the batch span (bounded to avoid hot-path
                // allocation/CPU spikes). No listeners => StartActivity returns null.
                List<ActivityLink>? links = null;
                foreach (var item in batch)
                    if (item.TraceContext != default)
                    {
                        links ??= new List<ActivityLink>(16);
                        if (links.Count < 16)
                            links.Add(new ActivityLink(item.TraceContext));
                    }

                using var batchActivity = links is not null
                    ? ActivitySource.StartActivity(
                        "TradeProcessor.PersistBatch", ActivityKind.Consumer, default(ActivityContext), links: links)
                    : null;

                var sw = Stopwatch.StartNew();

                await using var conn = await dataSource.OpenConnectionAsync(ct).ConfigureAwait(false);
                await using var tx = await conn.BeginTransactionAsync(ct).ConfigureAwait(false);
                var recordCount = 0;

                // Staging table enables idempotent deduplication while preserving binary COPY speed.
                await using (var createTemp = new NpgsqlCommand("""
                                                               CREATE TEMP TABLE IF NOT EXISTS "_TradesStaging" (
                                                                   "TradeId" bigint NOT NULL,
                                                                   "MakerOrderId" bigint NOT NULL,
                                                                   "TakerOrderId" bigint NOT NULL,
                                                                   "Price" bigint NOT NULL,
                                                                   "Quantity" bigint NOT NULL,
                                                                   "Symbol" text NOT NULL,
                                                                   "Timestamp" bigint NOT NULL
                                                               ) ON COMMIT DELETE ROWS;
                                                               """, conn, tx))
                {
                    await createTemp.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await using (var writer = await conn.BeginBinaryImportAsync("""
                                                                            COPY "_TradesStaging" ("TradeId", "MakerOrderId", "TakerOrderId", "Price", "Quantity", "Symbol", "Timestamp")
                                                                            FROM STDIN (FORMAT BINARY)
                                                                            """, ct).ConfigureAwait(false))
                {
                    foreach (var item in batch)
                    {
                        if (item.Record is not { } r)
                        {
                            // Poison-pill marker: share this transaction's commit boundary so
                            // its offset is released together with the records before it.
                            partitionOffsets[item.Offset.TopicPartition] = item.Offset.Offset;
                            continue;
                        }

                        recordCount++;
                        // Synchronous writes target Npgsql's internal binary buffer; only the
                        // final flush is async. This removes ~80k state machines per batch.
                        writer.StartRow();
                        writer.Write(r.TradeId, NpgsqlDbType.Bigint);
                        writer.Write(r.MakerOrderId, NpgsqlDbType.Bigint);
                        writer.Write(r.TakerOrderId, NpgsqlDbType.Bigint);
                        writer.Write(r.Price, NpgsqlDbType.Bigint);
                        writer.Write(r.Quantity, NpgsqlDbType.Bigint);
                        writer.Write(r.Symbol, NpgsqlDbType.Text);
                        writer.Write(r.Timestamp, NpgsqlDbType.Bigint);

                        partitionOffsets[item.Offset.TopicPartition] = item.Offset.Offset;
                    }

                    await writer.CompleteAsync(ct).ConfigureAwait(false);
                }

                // clock_timestamp() stamps the commit-side wall-clock on the database server,
                // making InsertedAt - Timestamp a true end-to-disk latency metric.
                await using (var mergeCmd = new NpgsqlCommand("""
                                                              INSERT INTO "Trades" ("TradeId", "MakerOrderId", "TakerOrderId", "Price", "Quantity", "Symbol", "Timestamp", "InsertedAt")
                                                              SELECT "TradeId", "MakerOrderId", "TakerOrderId", "Price", "Quantity", "Symbol", "Timestamp", clock_timestamp()
                                                              FROM "_TradesStaging"
                                                              ON CONFLICT ("TradeId") DO NOTHING;
                                                              """, conn, tx))
                {
                    await mergeCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await tx.CommitAsync(ct).ConfigureAwait(false);
                sw.Stop();

                // Publish to Redis ONLY after PostgreSQL durably committed the batch.
                _latestPrices.Clear();
                foreach (var item in batch)
                    if (item.Record is { } committed)
                        _latestPrices[committed.Symbol] = committed.Price;

                foreach (var (symbol, price) in _latestPrices)
                    _redisChannel.Writer.TryWrite((symbol, price));

                // Offsets are only released after the transaction committed: a crash before
                // this point replays the batch, and ON CONFLICT makes that replay harmless.
                foreach (var (tp, offset) in partitionOffsets)
                    MarkOffsetCommitted(new TopicPartitionOffset(tp, offset));

                TradesPersisted.Add(recordCount);
                _logger.LogBatchSaved(recordCount, sw.ElapsedMilliseconds);
                return;
            }
            // Only transient infrastructure failures are retried; permanent SQL/schema
            // errors fail fast instead of stalling the pipeline for 15 seconds.
            catch (Exception ex) when (ex is SocketException or NpgsqlException { IsTransient: true })
            {
                if (attempt == maxRetries)
                {
                    _logger.LogCritical(ex, "Failed to persist trades batch after {Max} attempts.", maxRetries);
                    throw new InvalidOperationException("Postgres persistence failed permanently.", ex);
                }

                _logger.LogWarning(
                    "Database write failed (Attempt {Attempt}/{Max}). Retrying in {Delay}ms... Error: {Msg}",
                    attempt, maxRetries, retryDelay.TotalMilliseconds, ex.Message);

                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
                retryDelay *= 2;
            }
    }

    private async Task RedisPublisherLoopAsync()
    {
        var redisDb = _redis.GetDatabase();
        var latestBySymbol = new Dictionary<string, long>(StringComparer.Ordinal);

        try
        {
            // Drains committed trades until the channel is completed by ExecuteAsync.
            while (await _redisChannel.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                latestBySymbol.Clear();

                // Coalesce whatever queued up while the previous publish was in flight.
                while (_redisChannel.Reader.TryRead(out var update))
                    latestBySymbol[update.Symbol] = update.Price;

                if (latestBySymbol.Count == 0) continue;

                var batchTasks = new List<Task>(latestBySymbol.Count * 2);
                foreach (var (symbol, price) in latestBySymbol)
                {
                    var payload = FormatRedisPayload(symbol, price);
                    batchTasks.Add(redisDb.StringSetAsync($"ticker:{symbol}", price));
                    batchTasks.Add(redisDb.PublishAsync(RedisChannel.Literal("market_updates"), payload));
                }

                try
                {
                    await Task.WhenAll(batchTasks).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                    TickerUpdates.Add(latestBySymbol.Count);
                }
                catch (Exception ex)
                {
                    // Redis failures are now visible instead of being swallowed by FireAndForget.
                    _logger.LogWarning("Redis ticker update failed: {Message}", ex.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    ///     Builds "SYMBOL:price" with a single allocation. No symbol-sized stackalloc,
    ///     so no symbol length can ever overflow the stack.
    /// </summary>
    internal static string FormatRedisPayload(string symbol, long price)
    {
        Span<char> priceBuffer = stackalloc char[21];
        price.TryFormat(priceBuffer, out var priceLength);

        return string.Create(symbol.Length + 1 + priceLength, (symbol, price), static (span, state) =>
        {
            state.symbol.AsSpan().CopyTo(span);
            span[state.symbol.Length] = ':';
            state.price.TryFormat(span[(state.symbol.Length + 1)..], out _);
        });
    }
}

internal static partial class TradeProcessorLogExtensions
{
    [LoggerMessage(EventId = 301, Level = LogLevel.Information, Message = "TradeProcessor Worker starting...")]
    public static partial void LogTradeProcessorStarting(this ILogger logger);

    [LoggerMessage(EventId = 302, Level = LogLevel.Information,
        Message = "Trade Processor Started. Listening to topic '{Topic}'...")]
    public static partial void LogKafkaConsumerSubscribed(this ILogger logger, string topic);

    [LoggerMessage(EventId = 303, Level = LogLevel.Warning, Message = "Kafka Consume Warning: {Reason}. Retrying...")]
    public static partial void LogKafkaConsumeWarning(this ILogger logger, string reason);

    [LoggerMessage(EventId = 304, Level = LogLevel.Warning, Message = "Failed to commit Kafka offsets: {Message}")]
    public static partial void LogKafkaCommitError(this ILogger logger, string message);

    [LoggerMessage(EventId = 305, Level = LogLevel.Information,
        Message = "Saved {Count:N0} trades to database in {Time}ms")]
    public static partial void LogBatchSaved(this ILogger logger, int count, long time);
}
