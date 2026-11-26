using System.ComponentModel;
using AgentGuardrails.Tools;
using CommerceSupport.Domain;

namespace CommerceSupport;

public enum ReturnReason
{
    TooSmall,
    TooLarge,
    NotAsDescribed,
    Damaged,
    ChangedMind,
    Other,
}

public sealed record ReturnLineInput(
    [property: Description("line_no from get_order")] int LineNo,
    [property: Description("Units to return")] int Quantity,
    ReturnReason Reason);

/// <summary>What the model may see about an order: no e-mail, no payment details.</summary>
public sealed record OrderView(
    string OrderNo,
    string Country,
    string Currency,
    OrderStatus Status,
    DateOnly PlacedOn,
    DateOnly? DeliveredOn,
    IReadOnlyList<OrderLine> Lines,
    Shipment? Shipment);

/// <summary>
/// The sample's tools. Each one takes the <see cref="ToolContext"/> injected by the framework and uses its
/// principal as the customer, so the model can only ever act for the signed-in customer.
/// </summary>
public sealed class CommerceTools(CommerceService service)
{
    [AgentTool("get_order")]
    [Description("Look up one of the signed-in customer's orders: status, shipment tracking, delivery date and lines " +
                 "with line_no, prices and returnable quantities. Fails when the order does not exist or belongs to someone else.")]
    public OrderView GetOrder(ToolContext context, [Description("Order number, e.g. A1001")] string orderNo)
    {
        ArgumentNullException.ThrowIfNull(context);
        var o = service.FindCustomerOrder(orderNo, context.PrincipalId)
            ?? throw new ToolException($"No order {orderNo} was found for the signed-in customer.");
        return new OrderView(o.OrderNo, o.Country, o.Currency, o.Status, o.PlacedOn, o.DeliveredOn, o.Lines, o.Shipment);
    }

    [AgentTool("cancel_order", Effect = ToolEffect.Write)]
    [Description("Cancel an order that has not shipped yet and release the payment. Only after the customer confirmed.")]
    public CancellationResult CancelOrder(ToolContext context, string orderNo, CancelReason reason) =>
        Guard(() => service.CancelOrder(orderNo, Principal(context), reason));

    [AgentTool("check_return_eligibility")]
    [Description("Run the store's return rules for specific lines of a delivered order. The only source of truth for " +
                 "whether a return is allowed, the refund, the return fee and the available return methods. Read-only.")]
    public EligibilityResult CheckReturnEligibility(ToolContext context, string orderNo, IReadOnlyList<ReturnLineInput> lines) =>
        Guard(() => service.CheckReturn(orderNo, Principal(context), ToRequests(lines)));

    [AgentTool("create_return", Effect = ToolEffect.Write)]
    [Description("Create a return authorization (RMA) for eligible lines, after check_return_eligibility succeeded and the " +
                 "customer chose one of its available_return_methods.")]
    public ReturnAuthorization CreateReturn(
        ToolContext context,
        string orderNo,
        IReadOnlyList<ReturnLineInput> lines,
        [Description("One of available_return_methods from check_return_eligibility")] string returnMethod) =>
        Guard(() => service.CreateReturn(orderNo, Principal(context), ToRequests(lines), returnMethod));

    private static string Principal(ToolContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.PrincipalId;
    }

    private static ReturnLineRequest[] ToRequests(IReadOnlyList<ReturnLineInput> lines) =>
        lines is { Count: > 0 }
            ? [.. lines.Select(l => new ReturnLineRequest(l.LineNo, l.Quantity, l.Reason.ToString()))]
            : throw new ToolException("At least one line is required.");

    // Business-rule failures become tool errors the model reads and explains; anything else stays a bug.
    private static T Guard<T>(Func<T> action)
    {
        try
        {
            return action();
        }
        catch (BusinessRuleException ex)
        {
            throw new ToolException(ex.Message);
        }
    }
}
