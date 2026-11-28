using FalconFX.Protos;
using Microsoft.EntityFrameworkCore;

namespace FalconFX.TradeProcessor.Data;

public class TradeDbContext(DbContextOptions<TradeDbContext> options) : DbContext(options)
{
    public DbSet<TradeRecord> Trades => Set<TradeRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<TradeRecord>()
            .HasIndex(t => t.TradeId)
            .IsUnique();

        modelBuilder.Entity<TradeRecord>()
            .HasIndex(t => new { t.Symbol, t.Timestamp });

        modelBuilder.Entity<TradeRecord>()
            .HasIndex(t => t.Timestamp);
    }
}

/// <summary>Value-type row used by the zero-allocation binary COPY batch path.</summary>
public readonly record struct TradeBatchRow(
    long TradeId,
    long MakerOrderId,
    long TakerOrderId,
    long Price,
    long Quantity,
    string Symbol,
    long Timestamp)
{
    public static TradeBatchRow FromProto(TradeExecuted proto) => new(
        proto.Id,
        proto.MakerOrderId,
        proto.TakerOrderId,
        proto.Price,
        proto.Quantity,
        proto.Symbol,
        proto.Timestamp);
}

public class TradeRecord
{
    public long Id { get; set; }
    public long TradeId { get; set; }
    public long MakerOrderId { get; set; }
    public long TakerOrderId { get; set; }
    public long Price { get; set; }
    public long Quantity { get; set; }
    public long Timestamp { get; set; }
    public string Symbol { get; set; } = "";
    public DateTime InsertedAt { get; set; } = DateTime.UtcNow;

    public static TradeRecord FromProto(TradeExecuted proto)
    {
        return new TradeRecord
        {
            TradeId = proto.Id,
            MakerOrderId = proto.MakerOrderId,
            TakerOrderId = proto.TakerOrderId,
            Price = proto.Price,
            Quantity = proto.Quantity,
            Symbol = proto.Symbol,
            Timestamp = proto.Timestamp
        };
    }
}
