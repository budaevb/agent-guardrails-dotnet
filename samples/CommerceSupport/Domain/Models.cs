namespace CommerceSupport.Domain;

public enum OrderStatus
{
    Placed,
    Shipped,
    Delivered,
    Cancelled,
}

public sealed record OrderLine(
    int LineNo,
    string Sku,
    string Name,
    string Category,
    int Quantity,
    decimal UnitPrice,
    bool IsFinalSale = false,
    int ReturnedQuantity = 0)
{
    public int ReturnableQuantity => Quantity - ReturnedQuantity;
}

public sealed record Order(
    string OrderNo,
    string CustomerEmail,
    string Country,
    string Currency,
    OrderStatus Status,
    DateOnly PlacedOn,
    DateOnly? DeliveredOn,
    string PaymentMethod,
    IReadOnlyList<OrderLine> Lines,
    Shipment? Shipment = null);

/// <summary>Latest carrier status. <see cref="EstimatedOrActualDelivery"/> is the delivery date once delivered.</summary>
public sealed record Shipment(string Carrier, string TrackingNo, string Status, DateOnly EstimatedOrActualDelivery);

public enum CancelReason
{
    ChangedMind,
    OrderedByMistake,
    FoundCheaper,
    DeliveryTooSlow,
    Other,
}

public sealed record CancellationResult(string OrderNo, OrderStatus Status, decimal RefundAmount, string Currency, string Note);

/// <summary>Per-country return rules. In a real system these come from configuration, not code.</summary>
public sealed record ReturnPolicy(
    string Country,
    int WindowDays,
    decimal ReturnFee,
    IReadOnlyList<string> ReturnMethods,
    IReadOnlyList<string> NonReturnableCategories);

public sealed record ReturnLineRequest(int LineNo, int Quantity, string Reason);

public sealed record LineDecision(int LineNo, string Sku, int Quantity, bool Eligible, string Reason, decimal RefundAmount);

public sealed record EligibilityResult(
    string OrderNo,
    bool Eligible,
    IReadOnlyList<LineDecision> Lines,
    decimal ItemsRefund,
    decimal ReturnFee,
    decimal TotalRefund,
    string Currency,
    IReadOnlyList<string> AvailableReturnMethods,
    DateOnly? ReturnWindowEndsOn);

public sealed record ReturnAuthorization(
    string RmaNumber,
    string OrderNo,
    string ReturnMethod,
    IReadOnlyList<LineDecision> Lines,
    decimal TotalRefund,
    string Currency,
    DateTimeOffset CreatedAt);
