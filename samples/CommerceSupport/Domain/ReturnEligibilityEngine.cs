namespace CommerceSupport.Domain;

/// <summary>
/// Deterministic return rules. The LLM never decides whether a return is allowed or how much is refunded:
/// it asks this engine and explains the answer. Keeping money decisions in plain, unit-tested code is the
/// single most important guardrail in the project.
/// </summary>
public sealed class ReturnEligibilityEngine(TimeProvider clock)
{
    public EligibilityResult Evaluate(Order order, ReturnPolicy policy, IReadOnlyList<ReturnLineRequest> requested)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(requested);

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var windowEnd = order.DeliveredOn?.AddDays(policy.WindowDays);
        var orderLevelReason = OrderLevelBlocker(order, today, windowEnd);

        var decisions = new List<LineDecision>(requested.Count);
        foreach (var request in requested)
        {
            var line = order.Lines.FirstOrDefault(l => l.LineNo == request.LineNo);
            if (line is null)
            {
                decisions.Add(new LineDecision(request.LineNo, "?", request.Quantity, false, "Line does not exist on this order.", 0m));
                continue;
            }

            var reason = orderLevelReason ?? LineLevelBlocker(line, policy, request);
            var eligible = reason is null;
            var refund = eligible ? line.UnitPrice * request.Quantity : 0m;
            decisions.Add(new LineDecision(line.LineNo, line.Sku, request.Quantity, eligible, reason ?? "Eligible.", refund));
        }

        var eligibleAny = decisions.Count > 0 && decisions.Exists(d => d.Eligible);
        var itemsRefund = decisions.Sum(d => d.RefundAmount);
        var fee = eligibleAny ? Math.Min(policy.ReturnFee, itemsRefund) : 0m;

        return new EligibilityResult(
            order.OrderNo,
            eligibleAny,
            decisions,
            itemsRefund,
            fee,
            itemsRefund - fee,
            order.Currency,
            eligibleAny ? policy.ReturnMethods : [],
            windowEnd);
    }

    private static string? OrderLevelBlocker(Order order, DateOnly today, DateOnly? windowEnd) => order.Status switch
    {
        OrderStatus.Cancelled => "The order was cancelled; there is nothing to return.",
        OrderStatus.Placed or OrderStatus.Shipped => "The order has not been delivered yet. Returns open after delivery.",
        _ when windowEnd is null => "The delivery date is unknown, so the return window cannot be checked.",
        _ when today > windowEnd => $"The return window closed on {windowEnd:yyyy-MM-dd}.",
        _ => null,
    };

    private static string? LineLevelBlocker(OrderLine line, ReturnPolicy policy, ReturnLineRequest request)
    {
        if (request.Quantity <= 0)
        {
            return "Quantity must be at least 1.";
        }

        if (line.IsFinalSale)
        {
            return "Final-sale items cannot be returned.";
        }

        if (policy.NonReturnableCategories.Contains(line.Category, StringComparer.OrdinalIgnoreCase))
        {
            return $"Items in the '{line.Category}' category cannot be returned for hygiene reasons.";
        }

        if (request.Quantity > line.ReturnableQuantity)
        {
            return $"Only {line.ReturnableQuantity} unit(s) of this line can still be returned.";
        }

        return null;
    }
}
