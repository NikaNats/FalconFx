using Confluent.Kafka;
using FalconFX.Protos;

namespace FalconFX.MatchingEngine.Tests;

internal static class DeliveryReportFactory
{
    internal static DeliveryReport<long, TradeExecuted> Success() => new()
    {
        Error = new Error(ErrorCode.NoError),
        TopicPartitionOffsetError = new TopicPartitionOffsetError(
            new TopicPartition("trades", 0), new Offset(0), new Error(ErrorCode.NoError))
    };
}
