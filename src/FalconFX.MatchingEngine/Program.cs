using System.Runtime;
using System.Runtime.CompilerServices;
using System.Text;
using Confluent.Kafka;
using FalconFX.MatchingEngine;
using FalconFX.MatchingEngine.Services;
using FalconFX.Protos;
using FalconFX.ServiceDefaults;
using Google.Protobuf;

Console.OutputEncoding = Encoding.UTF8;
GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();
var authEnabled = builder.AddFalconJwtAuthentication();
builder.AddFalconRateLimiting();

// 1. Configure Kafka Consumer (manual offset store for at-least-once guarantees)
builder.AddKafkaConsumer<Ignore, byte[]>("kafka", settings =>
{
    settings.Config.GroupId = "matching-engine";
    settings.Config.AutoOffsetReset = AutoOffsetReset.Earliest;
    settings.Config.EnableAutoCommit = true;
    settings.Config.AutoCommitIntervalMs = 1000;
    settings.Config.EnableAutoOffsetStore = false; // store only after the engine processed the order
    settings.Config.SocketTimeoutMs = 60000;
    settings.Config.ApiVersionRequestTimeoutMs = 10000;
    settings.Config.SessionTimeoutMs = 30000;
    settings.Config.HeartbeatIntervalMs = 3000;
    settings.Config.MaxPollIntervalMs = 300000;
    settings.Config.ApplyKafkaSecurity(builder.Configuration);
});

// 2. Configure Typed Kafka Producer for Executed Trades
builder.AddKafkaProducer<long, TradeExecuted>(
    "kafka",
    settings =>
    {
        settings.Config.LingerMs = 5;
        settings.Config.BatchSize = 512 * 1024; // 512KB
        settings.Config.MessageMaxBytes = 5_242_880; // 5MB limit
        settings.Config.BatchNumMessages = 10_000;

        settings.Config.QueueBufferingMaxMessages = 1_000_000;
        settings.Config.QueueBufferingMaxKbytes = 512_000;

        // A trade is acknowledged only once all in-sync replicas have it, and broker retries
        // cannot duplicate or reorder it.
        settings.Config.Acks = Acks.All;
        settings.Config.EnableIdempotence = true;
        settings.Config.EnableDeliveryReports = true; // observable delivery errors via cached handler
        settings.Config.CompressionType = CompressionType.Lz4;
        settings.Config.ApplyKafkaSecurity(builder.Configuration);
    },
    producerBuilder =>
    {
        producerBuilder.SetKeySerializer(Serializers.Int64);
        producerBuilder.SetValueSerializer(SafeTradeExecutedSerializer.Instance);
    }
);

// An order is a few dozen bytes; the 4 MB gRPC default only helps an attacker.
builder.Services.AddGrpc(options => options.MaxReceiveMessageSize = 4 * 1024);

builder.Services.AddSingleton(_ => EngineOptions.FromConfiguration(builder.Configuration) with
{
    // Do not match until KafkaWorker has checked the snapshot against the live order log.
    RequireSnapshotVerification = true
});
builder.Services.AddSingleton(sp => new EngineWorker(
    sp.GetRequiredService<ILogger<EngineWorker>>(),
    sp.GetRequiredService<IProducer<long, TradeExecuted>>(),
    options: sp.GetRequiredService<EngineOptions>()));
builder.Services.AddSingleton(sp =>
    new OrderRateLimiter(sp.GetRequiredService<EngineOptions>().MaxOrdersPerSecondPerClient));

// Registration order is intentional: the host stops hosted services in reverse order.
// KafkaWorker MUST stop first so it completes the channel before EngineWorker drains and
// flushes its final in-flight orders.
builder.Services.AddHostedService(sp => sp.GetRequiredService<EngineWorker>());
builder.Services.AddHostedService<KafkaWorker>();

// Real readiness probe: Kafka admin metadata must report at least one broker.
builder.Services.AddHealthChecks().AddFalconKafkaCheck();

var app = builder.Build();

// Wire up OpenTelemetry observable counters once the EngineWorker is constructed
var engine = app.Services.GetRequiredService<EngineWorker>();
Instrumentation.RegisterObservableMetrics(
    () => engine.OrdersProcessed,
    () => engine.TradesMatched,
    () => engine.OrdersRejectedByRisk,
    () => engine.OrdersRejectedByBook);

// Must run first so that authentication and rate limiting see the real client address.
app.UseFalconForwardedHeaders();

if (authEnabled)
{
    app.UseAuthentication();
    app.UseAuthorization();
}
else
{
    app.Logger.LogWarning(
        "Auth:Authority is not configured (Development mode) -> gRPC endpoint authentication disabled.");
}

app.UseRateLimiter();

app.MapDefaultEndpoints();

var grpcEndpoint = app.MapGrpcService<GrpcOrderService>()
    .RequireRateLimiting(RateLimitingExtensions.EdgePolicyName);
if (authEnabled)
    grpcEndpoint.RequireAuthorization();
app.MapGet("/", () => "FalconFX Matching Engine active (gRPC & Kafka)");

await app.RunAsync();

internal sealed class SafeTradeExecutedSerializer : ISerializer<TradeExecuted>
{
    public static readonly SafeTradeExecutedSerializer Instance = new();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public byte[] Serialize(TradeExecuted data, SerializationContext context)
    {
        if (data is null) return [];

        var size = data.CalculateSize();
        var buffer = GC.AllocateUninitializedArray<byte>(size);
        data.WriteTo(buffer);
        return buffer;
    }
}
