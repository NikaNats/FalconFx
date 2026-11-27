using System.Diagnostics;
using System.Threading.Channels;
using Confluent.Kafka;
using FalconFX.MatchingEngine.Models;
using FalconFX.MatchingEngine.Services;
using FalconFX.Protos;
using FalconFX.ServiceDefaults;

namespace FalconFX.MatchingEngine;

/// <summary>
///     Ultra-low latency matching engine. Every matching core runs on a real dedicated OS
///     thread (spin-then-park) and owns all mutable state it touches, so no locks are needed
///     inside OrderBook, OrderPool or PriceLevelBitset.
/// </summary>
public sealed class EngineWorker : BackgroundService
{
    private const string TradesTopic = "trades";
    private const int SnapshotIntervalOrders = 100_000;

    /// <summary>While busy, the snapshot clock is only read once per this many envelopes.</summary>
    private const int SnapshotClockCheckMask = 255;

    private static readonly TimeSpan SnapshotDeliveryTimeout = TimeSpan.FromSeconds(10);

    private readonly record struct InstrumentConfig(
        OrderBook Book,
        PreTradeRiskChecker RiskChecker,
        long PartitionKey);

    /// <summary>All state a matching thread owns. Nothing here is shared with another shard.</summary>
    private sealed class MatchingShard
    {
        public MatchingShard(EngineWorker engine, int index, int queueCapacity)
        {
            Index = index;
            Channel = System.Threading.Channels.Channel.CreateBounded<OrderEnvelope>(
                new BoundedChannelOptions(queueCapacity)
                {
                    FullMode = BoundedChannelFullMode.Wait,
                    SingleReader = true,
                    SingleWriter = false
                });

            // Created once per shard: a lambda at the call site would allocate for every order.
            OnTrade = trade => engine.PublishTrade(this, in trade);
        }

        public readonly int Index;
        public readonly Channel<OrderEnvelope> Channel;
        public readonly ManualResetEventSlim Signal = new(false);
        public readonly Dictionary<string, InstrumentConfig> Instruments = new(StringComparer.Ordinal);
        public readonly TradeExecuted ReusableTradeProto = new();
        public readonly Message<long, TradeExecuted> ReusableTradeMessage = new();
        public readonly TaskCompletionSource Completion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly Stopwatch SnapshotClock = Stopwatch.StartNew();
        public readonly TradeCallback OnTrade;

        // Context of the order currently being matched, read by OnTrade.
        public Activity? CurrentActivity;
        public string CurrentSymbol = "";
        public long CurrentPartitionKey;
        public DeliveryWatermarkTracker.OrderAckTicket CurrentTicket;

        public Thread? Thread;
        public long OrdersProcessed;
        public long OrdersRejectedByRisk;
        public long OrdersRejectedByBook;
        public long TradesMatched;
        public long EnvelopesSinceSnapshot;
    }

    private readonly MatchingShard[] _shards;
    private readonly EngineOptions _options;
    private readonly bool _enableSnapshot;
    private readonly ILogger<EngineWorker> _logger;
    private readonly IProducer<long, TradeExecuted> _tradeProducer;
    private readonly DeliveryWatermarkTracker _watermarkTracker = new();
    private readonly DeliveryCallbackPool _callbackPool;
    private readonly int _shardCount;

    private readonly TaskCompletionSource _matchingCompletion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private readonly SnowflakeIdGenerator? _tradeIdGenerator;
    private long _nextTradeId;

    // Snapshot state. The buffer is owned by the matching thread while _snapshotWrite is
    // complete and by the writer while it is running.
    private readonly SnapshotStore _snapshotStore;
    private readonly MemoryStream _snapshotBuffer = new();
    private Task _snapshotWrite = Task.CompletedTask;
    private volatile bool _snapshotRetryNeeded;
    private string _snapshotSourceId = "";

    // Closed until the restored snapshot has been checked against the live Kafka log.
    private readonly ManualResetEventSlim _startGate;
    private volatile bool _sourceVerified;

    public EngineWorker(
        ILogger<EngineWorker> logger,
        IProducer<long, TradeExecuted> tradeProducer,
        long? initialTradeId = null,
        bool enableSnapshot = true,
        int? shardCount = null,
        EngineOptions? options = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _tradeProducer = tradeProducer ?? throw new ArgumentNullException(nameof(tradeProducer));

        _options = options ?? EngineOptions.FromEnvironment();
        _shardCount = shardCount is { } requested
            ? Math.Clamp(requested, 1, Math.Max(1, Environment.ProcessorCount))
            : _options.ShardCount;

        // Cross-shard snapshots would need a global barrier; snapshots remain a single-shard
        // feature. Losing resting orders on restart must be an explicit decision.
        var wantsSnapshot = enableSnapshot && !_options.BenchmarkMode;
        if (wantsSnapshot && _shardCount > 1 && !_options.AllowVolatileSharding)
            throw new InvalidOperationException(
                "Sharded matching cannot snapshot order books, so resting orders would be lost on restart. " +
                "Use Engine:ShardCount=1, or set Engine:AllowVolatileSharding=true to accept that.");

        _enableSnapshot = wantsSnapshot && _shardCount == 1;

        if (initialTradeId is { } seed)
            _nextTradeId = seed;
        else
            _tradeIdGenerator = new SnowflakeIdGenerator(_options.NodeId); // thread-safe

        _callbackPool = new DeliveryCallbackPool(
            65_536, reason => _logger.LogTradeProduceError(reason));

        _shards = new MatchingShard[_shardCount];
        for (var i = 0; i < _shardCount; i++)
            _shards[i] = new MatchingShard(this, i, _options.QueueCapacity);

        // Register each instrument only in the shard that owns it.
        foreach (var definition in InstrumentCatalog.All)
            _shards[ShardIndexFor(definition.Symbol)].Instruments[definition.Symbol] = new InstrumentConfig(
                new OrderBook(definition.MinPrice, definition.MaxPrice,
                    _options.OrderPoolSize ?? definition.PoolSize),
                new PreTradeRiskChecker(
                    definition.MaxOrderQuantity, definition.MaxNotionalValue, definition.MaxPriceDeviation),
                KafkaPartitioning.GetSymbolKey(definition.Symbol));

        _snapshotStore = new SnapshotStore(_options.SnapshotDirectory);
        if (_enableSnapshot) LoadSnapshot();

        _startGate = new ManualResetEventSlim(!(_enableSnapshot && _options.RequireSnapshotVerification));
        _sourceVerified = _startGate.IsSet;
    }

    private int ShardIndexFor(in OrderEnvelope envelope)
        => ShardIndexFor(envelope.Order?.Symbol ?? envelope.CancelSymbol ?? InstrumentCatalog.DefaultSymbol);

    private int ShardIndexFor(string symbol)
        => (int)(KafkaPartitioning.GetSymbolKey(symbol) % (uint)_shardCount);

    public long OrdersProcessed => SumShards(static s => Volatile.Read(ref s.OrdersProcessed));
    public long OrdersRejectedByRisk => SumShards(static s => Volatile.Read(ref s.OrdersRejectedByRisk));
    public long OrdersRejectedByBook => SumShards(static s => Volatile.Read(ref s.OrdersRejectedByBook));
    public long TradesMatched => SumShards(static s => Volatile.Read(ref s.TradesMatched));

    private long SumShards(Func<MatchingShard, long> selector)
    {
        long total = 0;
        foreach (var shard in _shards) total += selector(shard);
        return total;
    }

    public DeliveryWatermarkTracker WatermarkTracker => _watermarkTracker;
    public Task MatchingCompletion => _matchingCompletion.Task;

    /// <summary>Offsets from the last atomic snapshot; KafkaWorker seeks to offset + 1.</summary>
    public IReadOnlyDictionary<TopicPartition, long> LoadedSnapshotOffsets { get; private set; } =
        new Dictionary<TopicPartition, long>();

    /// <summary>
    ///     Checks the restored snapshot against the live order log and then lets matching start.
    ///     Must be called before any Kafka order is enqueued.
    /// </summary>
    /// <param name="sourceId">Identity of the order log (the Kafka topic ID).</param>
    /// <param name="watermarks">Returns the low and high watermark of a partition.</param>
    /// <remarks>
    ///     A snapshot of a different log (the topic was recreated) is quarantined and the books
    ///     start empty. A snapshot of the same log whose replay position no longer exists means
    ///     orders were lost; that throws so an operator decides instead of the engine guessing.
    /// </remarks>
    public void VerifySnapshotSource(string sourceId, Func<TopicPartition, WatermarkOffsets> watermarks)
    {
        ArgumentException.ThrowIfNullOrEmpty(sourceId);
        ArgumentNullException.ThrowIfNull(watermarks);

        if (_sourceVerified)
        {
            // Verification not required (or already done): matching may be running, so the books
            // must not be touched any more. Only remember which log later snapshots belong to.
            _snapshotSourceId = sourceId;
            return;
        }

        if (_startGate.IsSet) return; // input already completed: the engine is shutting down

        // Matching threads are still parked on the gate, so the books can be touched here.

        if (_snapshotSourceId.Length > 0 && _snapshotSourceId != sourceId)
        {
            _logger.LogSnapshotStale(_snapshotSourceId, sourceId);
            _snapshotStore.Quarantine();
            ClearRestoredState();
        }
        else
        {
            foreach (var (partition, offset) in LoadedSnapshotOffsets)
            {
                var (low, high) = (watermarks(partition).Low.Value, watermarks(partition).High.Value);
                var replayFrom = offset + 1;
                if (replayFrom < low || replayFrom > high)
                    throw new InvalidOperationException(
                        $"Snapshot expects to replay {partition} from offset {replayFrom}, but the log " +
                        $"holds [{low}, {high}). Orders are missing. Restore the log, or delete " +
                        $"'{_snapshotStore.Path}' to start with empty books.");
            }
        }

        _snapshotSourceId = sourceId;
        _sourceVerified = true;
        _startGate.Set();
    }

    public bool TryEnqueueOrder(OrderEnvelope envelope)
    {
        var shard = _shards[ShardIndexFor(in envelope)];
        if (!shard.Channel.Writer.TryWrite(envelope)) return false;

        shard.Signal.Set();
        return true;
    }

    public bool EnqueueOrder(Order order) => TryEnqueueOrder(new OrderEnvelope(order));

    public async ValueTask EnqueueOrderAsync(OrderEnvelope envelope, CancellationToken token = default)
    {
        var shard = _shards[ShardIndexFor(in envelope)];
        await shard.Channel.Writer.WriteAsync(envelope, token).ConfigureAwait(false);
        shard.Signal.Set();
    }

    public ValueTask EnqueueOrderAsync(Order order, CancellationToken token = default)
        => EnqueueOrderAsync(new OrderEnvelope(order), token);

    /// <summary>Called by KafkaWorker on shutdown so the matching loops can drain to completion.</summary>
    public void CompleteInput()
    {
        foreach (var shard in _shards)
        {
            shard.Channel.Writer.TryComplete();
            shard.Signal.Set();
        }

        _startGate.Set();
    }

    public override void Dispose()
    {
        CompleteInput();
        var allStopped = true;
        foreach (var shard in _shards)
        {
            if (shard.Thread is { IsAlive: true } && !shard.Thread.Join(TimeSpan.FromSeconds(15)))
                allStopped = false;
        }

        // A thread that is still running would fault on a disposed wait handle.
        if (allStopped)
        {
            foreach (var shard in _shards) shard.Signal.Dispose();
            _startGate.Dispose();
        }

        base.Dispose();
    }

    /// <summary>
    ///     Cancels a resting order owned by <paramref name="accountId" />, looking only inside the
    ///     calling shard's instrument set.
    /// </summary>
    private static bool CancelOrder(long orderId, long accountId, string? symbol, MatchingShard shard)
    {
        if (symbol is not null)
            return shard.Instruments.TryGetValue(symbol, out var instrument)
                   && instrument.Book.CancelOrder(orderId, accountId);

        foreach (var (_, candidate) in shard.Instruments)
            if (candidate.Book.CancelOrder(orderId, accountId))
                return true;

        return false;
    }

    /// <summary>Stores every offset whose contiguous prefix has been fully delivery-confirmed.</summary>
    public void DrainDeliveryWatermarks(IConsumer<Ignore, byte[]> consumer, ILogger logger)
        => _watermarkTracker.DrainTo(consumer, logger, _enableSnapshot);

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        CompleteInput();
        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogEngineStarting();

        using var statsCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);

        for (var i = 0; i < _shards.Length; i++)
        {
            var shard = _shards[i];
            shard.Thread = new Thread(() => RunMatchingLoopSync(shard))
            {
                Name = _shardCount == 1 ? "FalconFX.MatchingCore" : $"FalconFX.MatchingCore.{i}",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            shard.Thread.Start();
        }

        var completions = _shards.Select(s => s.Completion.Task).ToArray();
        _ = Task.WhenAll(completions).ContinueWith(task =>
        {
            if (task.IsFaulted) _matchingCompletion.TrySetException(task.Exception!.InnerExceptions);
            else _matchingCompletion.TrySetResult();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        var statsThread = Task.Run(() => RunStatsLoopAsync(statsCts.Token), CancellationToken.None);

        try
        {
            await _matchingCompletion.Task.ConfigureAwait(false);
        }
        finally
        {
            await statsCts.CancelAsync().ConfigureAwait(false);
            await statsThread.ConfigureAwait(false);
        }
    }

    private void RunMatchingLoopSync(MatchingShard shard)
    {
        var faulted = false;
        try
        {
            if (_options.PinCore >= 0 &&
                !ThreadAffinity.TryPinCurrentThread(_options.PinCore + shard.Index))
                _logger.LogPinFailed(_options.PinCore + shard.Index);

            _startGate.Wait();
            if (!_sourceVerified)
            {
                // Shutting down before the log was verified: nothing may touch the books, and
                // unsealed Kafka tickets keep their offsets uncommitted for the next start.
                RejectQueued(shard, "Engine is shutting down");
                return;
            }

            var reader = shard.Channel.Reader;
            var spinner = new SpinWait();

            while (true)
            {
                if (reader.TryRead(out var envelope))
                {
                    spinner.Reset();
                    ProcessEnvelope(in envelope, shard);
                    continue;
                }

                // Exit only once KafkaWorker/StopAsync completed input and drained the channel.
                if (reader.Completion.IsCompleted) break;

                if (spinner.Count < 64)
                {
                    spinner.SpinOnce(-1);
                    continue;
                }

                shard.Signal.Reset();
                if (reader.TryRead(out envelope))
                {
                    spinner.Reset();
                    ProcessEnvelope(in envelope, shard);
                    continue;
                }

                if (reader.Completion.IsCompleted) break;

                // Idle is where the time-based snapshot cadence is honoured at low order rates.
                SnapshotIfDue(shard);

                // No token: CompleteInput() sets the signal and wakes this thread immediately.
                shard.Signal.Wait(10);
            }
        }
        catch (Exception ex)
        {
            faulted = true;
            _logger.LogMatchingCoreFaulted(ex, shard.Index);
            shard.Completion.TrySetException(ex);

            // One faulted shard stops the whole engine so the host restarts from a consistent
            // state instead of silently serving only some instruments.
            CompleteInput();
            RejectQueued(shard, "Matching core faulted");
        }
        finally
        {
            Shutdown(shard, faulted);
        }
    }

    private static void RejectQueued(MatchingShard shard, string reason)
    {
        while (shard.Channel.Reader.TryRead(out var envelope))
            envelope.OnProcessed?.Invoke(new OrderAck(
                envelope.Order?.Id ?? envelope.CancelOrderId,
                false,
                (int)OrderResult.Rejected_InvalidOrder,
                reason));
    }

    private void Shutdown(MatchingShard shard, bool faulted)
    {
        try
        {
            _tradeProducer.Flush(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex)
        {
            _logger.LogTradeProduceError($"Flush failed on shutdown: {ex.Message}");
        }

        try
        {
            // A faulted core may have left a book half-updated: never persist it.
            if (!faulted && _sourceVerified && _enableSnapshot)
            {
                _snapshotWrite.GetAwaiter().GetResult();
                BeginSnapshot(shard);
                _snapshotWrite.GetAwaiter().GetResult();
            }
        }
        catch (Exception ex)
        {
            _logger.LogSnapshotWriteFailed(ex.Message);
        }
        finally
        {
            shard.Completion.TrySetResult();
        }
    }

    private void ProcessEnvelope(in OrderEnvelope envelope, MatchingShard shard)
    {
        using var activity = envelope.TraceContext == default
            ? null
            : Instrumentation.ActivitySource.StartActivity(
                "MatchingEngine.Match", ActivityKind.Internal, envelope.TraceContext);

        // KafkaWorker creates tickets in strict consume order. Direct/gRPC enqueues fall back.
        var ticket = envelope.Ticket.Window is not null
            ? envelope.Ticket
            : _watermarkTracker.CreateTicket(envelope.KafkaOffset);

        if (_watermarkTracker.HasPermanentDeliveryFailure)
            throw new InvalidOperationException(
                "Halting engine due to permanent Kafka trade delivery failure.");

        if (envelope.Action == OrderAction.Cancel)
            ProcessCancel(in envelope, shard);
        else if (envelope.Order is { } order)
            ProcessNewOrder(in order, in envelope, shard, activity, ticket);

        // Skipped (unparsable or invalid) envelopes only advance the watermark.
        ticket.Seal();

        // Cancels and skips count too: they change the book or the replay position.
        if ((++shard.EnvelopesSinceSnapshot & SnapshotClockCheckMask) == 0 ||
            shard.EnvelopesSinceSnapshot >= SnapshotIntervalOrders)
            SnapshotIfDue(shard);
    }

    private void ProcessCancel(in OrderEnvelope envelope, MatchingShard shard)
    {
        var cancelSymbol = string.IsNullOrWhiteSpace(envelope.CancelSymbol)
            ? null
            : envelope.CancelSymbol;

        if (_shardCount > 1 && cancelSymbol is null)
        {
            envelope.OnProcessed?.Invoke(new OrderAck(
                envelope.CancelOrderId,
                false,
                (int)OrderResult.Rejected_InvalidOrder,
                "Symbol is required for cancel in sharded mode"));
            return;
        }

        var cancelled = CancelOrder(envelope.CancelOrderId, envelope.CancelAccountId, cancelSymbol, shard);
        envelope.OnProcessed?.Invoke(new OrderAck(
            envelope.CancelOrderId,
            cancelled,
            cancelled ? 0 : (int)OrderResult.Rejected_InvalidOrder,
            cancelled ? "Cancelled" : "Order not found"));
    }

    private void ProcessNewOrder(
        in Order order,
        in OrderEnvelope envelope,
        MatchingShard shard,
        Activity? activity,
        DeliveryWatermarkTracker.OrderAckTicket ticket)
    {
        shard.OrdersProcessed++;

        var symbol = string.IsNullOrWhiteSpace(order.Symbol) ? InstrumentCatalog.DefaultSymbol : order.Symbol;
        if (!shard.Instruments.TryGetValue(symbol, out var instrument))
        {
            shard.OrdersRejectedByBook++;
            envelope.OnProcessed?.Invoke(new OrderAck(
                order.Id, false, (int)OrderResult.Rejected_InvalidOrder,
                $"Unknown symbol '{symbol}'"));
            return;
        }

        var referencePrice = ResolveReferencePrice(in order, instrument.Book);
        var riskStatus = instrument.RiskChecker.ValidateOrder(in order, referencePrice);
        if (riskStatus != RiskCheckResult.Passed)
        {
            shard.OrdersRejectedByRisk++;
            envelope.OnProcessed?.Invoke(new OrderAck(
                order.Id, false, OrderAck.RiskRejectReasonBase + (int)riskStatus, riskStatus.ToString()));
            return;
        }

        shard.CurrentActivity = activity;
        shard.CurrentSymbol = symbol;
        shard.CurrentPartitionKey = instrument.PartitionKey;
        shard.CurrentTicket = ticket;

        var result = instrument.Book.ProcessOrder(order, shard.OnTrade, DateTime.UtcNow.Ticks);

        envelope.OnProcessed?.Invoke(new OrderAck(
            order.Id,
            result is OrderResult.Success or OrderResult.PartiallyFilled_PoolExhausted,
            (int)result,
            result == OrderResult.Success ? "" : result.ToString()));

        if (result is not (OrderResult.Success or OrderResult.PartiallyFilled_PoolExhausted))
            shard.OrdersRejectedByBook++;
    }

    private void PublishTrade(MatchingShard shard, in Trade trade)
    {
        shard.TradesMatched++;
        var tradeId = _tradeIdGenerator?.NextId()
                      ?? (_shardCount == 1
                          ? ++_nextTradeId
                          : Interlocked.Increment(ref _nextTradeId));

        // Reuse is safe: Produce serializes the message before it returns.
        var tradeProto = shard.ReusableTradeProto;
        tradeProto.Id = tradeId;
        tradeProto.MakerOrderId = trade.MakerOrderId;
        tradeProto.TakerOrderId = trade.TakerOrderId;
        tradeProto.Price = trade.Price;
        tradeProto.Quantity = trade.Quantity;
        tradeProto.Symbol = shard.CurrentSymbol;
        tradeProto.Timestamp = trade.Timestamp;

        var message = shard.ReusableTradeMessage;
        message.Key = shard.CurrentPartitionKey;
        message.Value = tradeProto;
        if (shard.CurrentActivity is { Recorded: true } activity)
        {
            message.Headers = new Headers(); // sampled trades only
            KafkaTracing.Inject(activity, message.Headers);
        }
        else
        {
            message.Headers = null;
        }

        var ticket = shard.CurrentTicket;
        ticket.AddPendingTrade();
        var callbackSlot = _callbackPool.RentOrFallback(ticket.Window, ticket.Seq, ticket.Generation);

        while (true)
            try
            {
                _tradeProducer.Produce(TradesTopic, message, callbackSlot.Handler);
                return;
            }
            catch (ProduceException<long, TradeExecuted> ex)
                when (ex.Error.Code == ErrorCode.Local_QueueFull)
            {
                _tradeProducer.Poll(TimeSpan.FromMilliseconds(1));
            }
            catch (ProduceException<long, TradeExecuted> ex)
            {
                _logger.LogTradeProduceError(ex.Error.Reason);
                ticket.MarkTradeDelivered(isError: true);
                _callbackPool.ReturnSlot(callbackSlot);
                return;
            }
    }

    private void SnapshotIfDue(MatchingShard shard)
    {
        if (!_enableSnapshot || !_snapshotWrite.IsCompleted) return;
        if (shard.EnvelopesSinceSnapshot == 0 && !_snapshotRetryNeeded) return;

        if (shard.EnvelopesSinceSnapshot >= SnapshotIntervalOrders ||
            shard.SnapshotClock.Elapsed >= _options.SnapshotInterval)
            BeginSnapshot(shard);
    }

    /// <summary>
    ///     Copies the book state on the matching thread, then waits for delivery confirmations and
    ///     writes the file on a pool thread, so matching never blocks on Kafka or the disk.
    /// </summary>
    private void BeginSnapshot(MatchingShard shard)
    {
        shard.EnvelopesSinceSnapshot = 0;
        shard.SnapshotClock.Restart();
        _snapshotRetryNeeded = false;

        if (_watermarkTracker.HasPermanentDeliveryFailure)
        {
            _logger.LogSnapshotWriteFailed("Skipped snapshot because a trade delivery has failed.");
            return;
        }

        try
        {
            var barriers = _watermarkTracker.CaptureSnapshotBarriers();
            var offsets = new Dictionary<TopicPartition, long>(barriers.Count);
            foreach (var barrier in barriers)
                if (barrier.Partition is { } partition)
                    offsets[partition] = barrier.Offset;

            var books = new List<KeyValuePair<string, OrderBook>>(shard.Instruments.Count);
            foreach (var (symbol, instrument) in shard.Instruments)
                books.Add(new(symbol, instrument.Book));

            SnapshotStore.Serialize(_snapshotBuffer, _snapshotSourceId, offsets, books);
            _snapshotWrite = Task.Run(() => PersistSnapshotAsync(barriers, offsets));
        }
        catch (Exception ex)
        {
            _snapshotRetryNeeded = true;
            _logger.LogSnapshotWriteFailed(ex.Message);
        }
    }

    private async Task PersistSnapshotAsync(
        List<DeliveryWatermarkTracker.SnapshotBarrier> barriers,
        Dictionary<TopicPartition, long> offsets)
    {
        try
        {
            var waited = Stopwatch.StartNew();
            foreach (var barrier in barriers)
            {
                // The snapshot may only replace its predecessor once every trade it implies is
                // on the broker; otherwise a crash would restore a book whose trades were lost.
                while (barrier.Seq >= 0 && !barrier.Window.IsDeliveredThrough(barrier.Seq))
                {
                    if (_watermarkTracker.HasPermanentDeliveryFailure ||
                        waited.Elapsed > SnapshotDeliveryTimeout)
                    {
                        _snapshotRetryNeeded = true;
                        _logger.LogSnapshotWriteFailed(
                            "Skipped snapshot because trade deliveries are still pending or faulted.");
                        return;
                    }

                    await Task.Delay(1).ConfigureAwait(false);
                }
            }

            _snapshotStore.Persist(_snapshotBuffer);
            _watermarkTracker.RecordSnapshotOffsets(offsets);
        }
        catch (Exception ex)
        {
            _snapshotRetryNeeded = true;
            _logger.LogSnapshotWriteFailed(ex.Message);
        }
    }

    private void LoadSnapshot()
    {
        try
        {
            if (!_snapshotStore.TryLoad(BookFor, out var sourceId, out var offsets)) return;

            _snapshotSourceId = sourceId;
            LoadedSnapshotOffsets = offsets;
            _watermarkTracker.RecordSnapshotOffsets(offsets);
            _logger.LogSnapshotRestored(
                BookFor(InstrumentCatalog.DefaultSymbol)!.GetDepths(), offsets.Count);
        }
        catch (Exception ex)
        {
            _logger.LogSnapshotLoadFailed(ex.Message);
            ClearRestoredState();

            // Keep the unreadable file: the next snapshot would otherwise overwrite the evidence.
            try
            {
                _snapshotStore.Quarantine();
            }
            catch (Exception moveError) when (moveError is IOException or UnauthorizedAccessException)
            {
                _logger.LogSnapshotLoadFailed($"Could not set the file aside: {moveError.Message}");
            }
        }
    }

    private OrderBook? BookFor(string symbol)
        => _shards[ShardIndexFor(symbol)].Instruments.TryGetValue(symbol, out var instrument)
            ? instrument.Book
            : null;

    private void ClearRestoredState()
    {
        foreach (var shard in _shards)
            foreach (var (_, instrument) in shard.Instruments)
                instrument.Book.Clear();

        _snapshotSourceId = "";
        LoadedSnapshotOffsets = new Dictionary<TopicPartition, long>();
        _watermarkTracker.Reset();
    }

    private static long ResolveReferencePrice(in Order order, OrderBook book)
    {
        var price = order.Side == OrderSide.Buy
            ? book.GetBestAskPrice()
            : book.GetBestBidPrice();

        if (price != -1) return price;

        price = order.Side == OrderSide.Buy
            ? book.GetBestBidPrice()
            : book.GetBestAskPrice();

        if (price != -1) return price;

        return book.LastTradedPrice != -1 ? book.LastTradedPrice : order.Price;
    }

    private async Task RunStatsLoopAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token).ConfigureAwait(false);
                _logger.LogEngineStats(OrdersProcessed, OrdersRejectedByRisk, OrdersRejectedByBook, TradesMatched);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
    }
}

internal static partial class EngineLogExtensions
{
    [LoggerMessage(EventId = 101, Level = LogLevel.Information, Message = "Matching Engine Starting...")]
    public static partial void LogEngineStarting(this ILogger logger);

    [LoggerMessage(EventId = 103, Level = LogLevel.Information,
        Message = "STATS: Processed: {Orders:N0} | Risk Rejected: {RiskRejected:N0} | Book Rejected: {BookRejected:N0} | Matches: {Trades:N0}")]
    public static partial void LogEngineStats(
        this ILogger logger, long orders, long riskRejected, long bookRejected, long trades);

    [LoggerMessage(EventId = 104, Level = LogLevel.Warning, Message = "Failed to produce trade to Kafka: {Reason}")]
    public static partial void LogTradeProduceError(this ILogger logger, string reason);

    [LoggerMessage(EventId = 105, Level = LogLevel.Warning, Message = "OrderBook snapshot write failed: {Message}")]
    public static partial void LogSnapshotWriteFailed(this ILogger logger, string message);

    [LoggerMessage(EventId = 106, Level = LogLevel.Information,
        Message = "Restored OrderBook snapshot: {Depths} | watermarks: {Partitions:N0}")]
    public static partial void LogSnapshotRestored(this ILogger logger, (int BidCount, int AskCount) depths, int partitions);

    [LoggerMessage(EventId = 107, Level = LogLevel.Warning, Message = "OrderBook snapshot load failed: {Message}")]
    public static partial void LogSnapshotLoadFailed(this ILogger logger, string message);

    [LoggerMessage(EventId = 108, Level = LogLevel.Warning,
        Message = "Discarding snapshot of a different order log (snapshot {SnapshotSource}, live {LiveSource}); starting with empty books.")]
    public static partial void LogSnapshotStale(this ILogger logger, string snapshotSource, string liveSource);

    [LoggerMessage(EventId = 109, Level = LogLevel.Critical, Message = "Matching core {Shard} faulted.")]
    public static partial void LogMatchingCoreFaulted(this ILogger logger, Exception ex, int shard);

    [LoggerMessage(EventId = 110, Level = LogLevel.Warning, Message = "Could not pin matching core to CPU {Core}.")]
    public static partial void LogPinFailed(this ILogger logger, int core);
}
