using FalconFX.Protos;

namespace FalconFX.MatchingEngine.Services;

/// <summary>
///     Shape validation for orders arriving from outside (Kafka and gRPC). Proto enums and
///     integers must be checked before they are narrowed to the engine's byte enums: a side of
///     257 would otherwise be executed as a buy.
/// </summary>
internal static class OrderRequestValidator
{
    /// <summary>Returns the reason the request must be rejected, or null when it is well formed.</summary>
    public static string? Validate(SubmitOrderRequest request)
    {
        switch (request.Action)
        {
            case OrderAction.Cancel:
                return null; // symbol is optional for cancels
            case OrderAction.New:
                break;
            default:
                return "Unknown order action";
        }

        if (request.Side is not (1 or 2))
            return "Side must be 1 (buy) or 2 (sell)";

        if (request.OrderType is not (OrderType.Limit or OrderType.Market or OrderType.Ioc))
            return "Unknown order type";

        return string.IsNullOrWhiteSpace(request.Symbol) ? "Symbol is required" : null;
    }
}
