using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace FalconFX.ServiceDefaults;

public static class KafkaUtils
{
    public static async Task WaitForBrokerReady(IConfiguration config, ILogger logger, CancellationToken token)
    {
        var connectionString = config.GetConnectionString("kafka");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Kafka connection string 'kafka' is missing or invalid.");

        var adminConfig = new AdminClientConfig
        {
            BootstrapServers = connectionString,
            SocketTimeoutMs = 10_000,
            ApiVersionRequestTimeoutMs = 10_000,
            LogConnectionClose = false
        }.ApplyKafkaSecurity(config);

        logger.LogInformation("⏳ Checking Kafka availability at {ConnectionString}...", connectionString);

        // Build the admin client once: retries only re-issue GetMetadata, they do not
        // recreate connections or leak native handles.
        using var adminClient = new AdminClientBuilder(adminConfig)
            .SetLogHandler((_, msg) =>
            {
                if (msg.Level < SyslogLevel.Info)
                    logger.LogDebug("[Kafka Admin] {Message}", msg.Message);
            })
            .Build();

        while (!token.IsCancellationRequested)
        {
            try
            {
                var metadata = adminClient.GetMetadata(TimeSpan.FromSeconds(5));
                if (metadata.Brokers.Count > 0)
                {
                    logger.LogInformation("✅ Kafka is READY. Found {Count} brokers.", metadata.Brokers.Count);
                    return;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested)
            {
                logger.LogWarning("Waiting for Kafka... ({Message})", ex.Message);
            }

            await Task.Delay(2000, token).ConfigureAwait(false);
        }
    }

    /// <summary>
    ///     Returns the broker-assigned topic ID, which changes whenever a topic (or the whole log
    ///     directory) is recreated. Offsets are only comparable between two reads of the same ID.
    /// </summary>
    public static async Task<string> GetTopicIdAsync(
        IConfiguration config,
        string topicName,
        CancellationToken ct = default)
    {
        var adminConfig = new AdminClientConfig { BootstrapServers = config.GetConnectionString("kafka") }
            .ApplyKafkaSecurity(config);
        using var adminClient = new AdminClientBuilder(adminConfig).Build();

        var result = await adminClient.DescribeTopicsAsync(
                TopicCollection.OfTopicNames([topicName]),
                new DescribeTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(10) })
            .WaitAsync(ct)
            .ConfigureAwait(false);

        return result.TopicDescriptions[0].TopicId.ToString();
    }

    public static async Task EnsureTopicExistsAsync(
        IConfiguration config,
        ILogger logger,
        string topicName,
        int numPartitions = 6,
        short replicationFactor = 1,
        CancellationToken ct = default)
    {
        var connectionString = config.GetConnectionString("kafka");
        if (string.IsNullOrWhiteSpace(connectionString))
            throw new InvalidOperationException("Kafka connection string 'kafka' is missing or invalid.");

        var adminConfig = new AdminClientConfig { BootstrapServers = connectionString }
            .ApplyKafkaSecurity(config);
        using var adminClient = new AdminClientBuilder(adminConfig).Build();

        const int maxAttempts = 5;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                var topicSpec = new TopicSpecification
                {
                    Name = topicName,
                    NumPartitions = numPartitions,
                    ReplicationFactor = replicationFactor,
                    Configs = new Dictionary<string, string>
                    {
                        ["max.message.bytes"] = "10485760", // 10 MB
                        ["compression.type"] = "lz4"
                    }
                };

                await adminClient.CreateTopicsAsync(
                        [topicSpec],
                        new CreateTopicsOptions { RequestTimeout = TimeSpan.FromSeconds(10) })
                    .WaitAsync(ct)
                    .ConfigureAwait(false);
                logger.LogInformation(
                    "✅ Topic '{TopicName}' created with {Partitions} partitions and a 10MB payload limit.",
                    topicName, numPartitions);
                return;
            }
            catch (CreateTopicsException e) when (e.Results[0].Error.Code == ErrorCode.TopicAlreadyExists)
            {
                logger.LogInformation("👌 Topic '{TopicName}' already exists.", topicName);
                return;
            }
            catch (CreateTopicsException e) when (attempt < maxAttempts && IsTransient(e.Results[0].Error.Code))
            {
                logger.LogWarning(
                    "Topic creation retry {Attempt}/{Max} for '{TopicName}': {Reason}",
                    attempt, maxAttempts, topicName, e.Results[0].Error.Reason);
                await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            }
            catch (CreateTopicsException e)
            {
                logger.LogError("❌ Failed to create topic '{TopicName}': {ErrorReason}",
                    topicName, e.Results[0].Error.Reason);
                throw;
            }
        }
    }

    private static bool IsTransient(ErrorCode code) => code is
        ErrorCode.BrokerNotAvailable or
        ErrorCode.LeaderNotAvailable or
        ErrorCode.GroupCoordinatorNotAvailable or
        ErrorCode.NotCoordinatorForGroup or
        ErrorCode.RequestTimedOut or
        ErrorCode.NetworkException;
}
