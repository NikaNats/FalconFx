using System.Globalization;

namespace FalconFX.MatchingEngine;

/// <summary>
///     Engine settings, read from configuration (<c>Engine:*</c> in appsettings, environment
///     variables such as <c>Engine__ShardCount</c>, or the <c>FALCONFX_*</c> aliases).
///     Unparsable values fail fast instead of silently falling back to a default.
/// </summary>
public sealed record EngineOptions
{
    /// <summary>1 = one dedicated matching thread; more = one thread per instrument shard.</summary>
    public int ShardCount { get; init; } = 1;

    /// <summary>First CPU core to pin matching threads to; -1 leaves scheduling to the OS.</summary>
    public int PinCore { get; init; } = -1;

    /// <summary>Snowflake node id used for trade ids.</summary>
    public int NodeId { get; init; }

    /// <summary>Benchmark runs use ephemeral infrastructure, so snapshots are disabled.</summary>
    public bool BenchmarkMode { get; init; }

    /// <summary>Explicit consent to run sharded, which cannot restore resting orders after a restart.</summary>
    public bool AllowVolatileSharding { get; init; }

    /// <summary>
    ///     When set, matching does not start until <see cref="EngineWorker.VerifySnapshotSource" />
    ///     has checked the restored snapshot against the live Kafka log.
    /// </summary>
    public bool RequireSnapshotVerification { get; init; }

    public string SnapshotDirectory { get; init; } = AppContext.BaseDirectory;

    public TimeSpan SnapshotInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Capacity of each shard's inbound order queue; a full queue applies backpressure.</summary>
    public int QueueCapacity { get; init; } = 65_536;

    /// <summary>Overrides the resting-order capacity of every instrument.</summary>
    public int? OrderPoolSize { get; init; }

    /// <summary>
    ///     Sustained gRPC orders per second allowed per client; 0 disables the limit, which is also
    ///     the default in benchmark mode.
    /// </summary>
    public int MaxOrdersPerSecondPerClient { get; init; } = 100_000;

    public static EngineOptions FromEnvironment()
        => FromConfiguration(new ConfigurationBuilder().AddEnvironmentVariables().Build());

    public static EngineOptions FromConfiguration(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var defaults = new EngineOptions();
        var benchmarkMode = ReadBool(configuration, "BENCHMARK_MODE") ?? false;

        return new EngineOptions
        {
            ShardCount = ReadInt(configuration, "Engine:ShardCount", "FALCONFX_SHARD_COUNT") is { } shards
                ? Math.Clamp(shards, 1, Math.Max(1, Environment.ProcessorCount))
                : defaults.ShardCount,
            PinCore = ReadInt(configuration, "Engine:PinCore", "FALCONFX_PIN_CORE") ?? defaults.PinCore,
            NodeId = ReadInt(configuration, "Engine:NodeId", "FALCONFX_NODE_ID") ?? defaults.NodeId,
            BenchmarkMode = benchmarkMode,
            AllowVolatileSharding = ReadBool(configuration, "Engine:AllowVolatileSharding") ?? false,
            SnapshotDirectory = Read(configuration, "Engine:SnapshotDirectory", "FALCONFX_SNAPSHOT_DIR")
                                ?? defaults.SnapshotDirectory,
            QueueCapacity = ReadPositive(configuration, "Engine:QueueCapacity") ?? defaults.QueueCapacity,
            OrderPoolSize = ReadPositive(configuration, "Engine:OrderPoolSize"),
            MaxOrdersPerSecondPerClient =
                ReadInt(configuration, "Engine:MaxOrdersPerSecondPerClient") ??
                (benchmarkMode ? 0 : defaults.MaxOrdersPerSecondPerClient)
        };
    }

    private static string? Read(IConfiguration configuration, params ReadOnlySpan<string> keys)
    {
        foreach (var key in keys)
        {
            var value = configuration[key];
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }

        return null;
    }

    private static int? ReadInt(IConfiguration configuration, params ReadOnlySpan<string> keys)
    {
        var value = Read(configuration, keys);
        if (value is null) return null;

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"{keys[0]} must be an integer, got '{value}'.");
    }

    private static int? ReadPositive(IConfiguration configuration, string key)
    {
        var value = ReadInt(configuration, key);
        return value is <= 0
            ? throw new InvalidOperationException($"{key} must be positive, got {value}.")
            : value;
    }

    private static bool? ReadBool(IConfiguration configuration, string key)
    {
        var value = Read(configuration, key);
        if (value is null) return null;

        return bool.TryParse(value, out var parsed)
            ? parsed
            : throw new InvalidOperationException($"{key} must be true or false, got '{value}'.");
    }
}
