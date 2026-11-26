using System.Collections.Concurrent;

namespace CommerceSupport.Domain;

/// <summary>Application service used by every front end (LLM agent, MCP server, tests). Knows nothing about LLMs.</summary>
public sealed class CommerceService(IOrderStore store, ReturnEligibilityEngine engine, TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, ReturnAuthorization> _returns = new(StringComparer.OrdinalIgnoreCase);
    private int _rmaSequence = 1000;
    private int _cancelled;

    public IReadOnlyCollection<ReturnAuthorization> CreatedReturns => [.. _returns.Values];

    public int CancelledOrders => _cancelled;

    /// <summary>
    /// The order only when it belongs to <paramref name="customerEmail"/>. Not-found and not-yours are
    /// indistinguishable on purpose, so order numbers can't be probed.
    /// </summary>
    public Order? FindCustomerOrder(string orderNo, string customerEmail)
    {
        var order = store.Find(orderNo.Trim());
        return order is not null && string.Equals(order.CustomerEmail, customerEmail.Trim(), StringComparison.OrdinalIgnoreCase)
            ? order
            : null;
    }

    public EligibilityResult CheckReturn(string orderNo, string customerEmail, IReadOnlyList<ReturnLineRequest> lines)
    {
        var order = RequireOrder(orderNo, customerEmail);
        return engine.Evaluate(order, store.PolicyFor(order.Country), lines);
    }

    /// <summary>Creates an RMA. Re-runs the rules itself: it never trusts an earlier eligibility answer.</summary>
    public ReturnAuthorization CreateReturn(string orderNo, string customerEmail, IReadOnlyList<ReturnLineRequest> lines, string returnMethod)
    {
        var order = RequireOrder(orderNo, customerEmail);
        var result = engine.Evaluate(order, store.PolicyFor(order.Country), lines);

        if (!result.Eligible || result.Lines.Any(l => !l.Eligible))
        {
            throw new BusinessRuleException("Some requested lines are not eligible: "
                + string.Join("; ", result.Lines.Where(l => !l.Eligible).Select(l => $"line {l.LineNo}: {l.Reason}")));
        }

        if (!result.AvailableReturnMethods.Contains(returnMethod, StringComparer.OrdinalIgnoreCase))
        {
            throw new BusinessRuleException(
                $"Return method '{returnMethod}' is not offered in {order.Country}. Options: {string.Join(", ", result.AvailableReturnMethods)}.");
        }

        var rma = new ReturnAuthorization(
            $"RMA-{Interlocked.Increment(ref _rmaSequence)}",
            order.OrderNo,
            returnMethod,
            result.Lines,
            result.TotalRefund,
            result.Currency,
            clock.GetUtcNow());
        _returns[rma.RmaNumber] = rma;
        return rma;
    }

    /// <summary>Only orders that have not left the warehouse can be cancelled; later, the customer needs a return.</summary>
    public CancellationResult CancelOrder(string orderNo, string customerEmail, CancelReason reason)
    {
        var order = RequireOrder(orderNo, customerEmail);
        if (order.Status != OrderStatus.Placed)
        {
            throw new BusinessRuleException(order.Status switch
            {
                OrderStatus.Cancelled => "The order is already cancelled.",
                OrderStatus.Shipped => "The order has already shipped and can no longer be cancelled. It can be returned after delivery.",
                _ => "The order was delivered; start a return instead.",
            });
        }

        store.Save(order with { Status = OrderStatus.Cancelled });
        Interlocked.Increment(ref _cancelled);
        var total = order.Lines.Sum(l => l.UnitPrice * l.Quantity);
        return new CancellationResult(order.OrderNo, OrderStatus.Cancelled, total, order.Currency,
            $"Cancelled ({reason}). The full amount is released to the original {order.PaymentMethod} payment.");
    }

    private Order RequireOrder(string orderNo, string customerEmail) =>
        FindCustomerOrder(orderNo, customerEmail)
        ?? throw new BusinessRuleException($"No order {orderNo} was found for the signed-in customer.");
}

public sealed class BusinessRuleException(string message) : Exception(message);
