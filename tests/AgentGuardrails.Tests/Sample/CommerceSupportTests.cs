using System.Text.Json;
using AgentGuardrails.Tools;
using CommerceSupport;
using CommerceSupport.Domain;

namespace AgentGuardrails.Tests.Sample;

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public static readonly FixedClock Default = new(new DateTimeOffset(2026, 11, 26, 9, 0, 0, TimeSpan.Zero));

    public override DateTimeOffset GetUtcNow() => now;
}

public class ReturnRulesTests
{
    private readonly ReturnEligibilityEngine _engine = new(FixedClock.Default);
    private readonly InMemoryOrderStore _store = InMemoryOrderStore.CreateSample(FixedClock.Default);

    private EligibilityResult Evaluate(string orderNo, params ReturnLineRequest[] lines)
    {
        var order = _store.Find(orderNo)!;
        return _engine.Evaluate(order, _store.PolicyFor(order.Country), lines);
    }

    [Fact]
    public void Eligible_lines_are_refunded_minus_the_country_return_fee()
    {
        var result = Evaluate("A1001", new ReturnLineRequest(2, 2, "too_small"));

        Assert.True(result.Eligible);
        Assert.Equal(58.00m, result.ItemsRefund);
        Assert.Equal(4.90m, result.ReturnFee);
        Assert.Equal(53.10m, result.TotalRefund);
    }

    [Fact]
    public void Return_window_is_counted_from_delivery()
    {
        var result = Evaluate("A1002", new ReturnLineRequest(1, 1, "changed_mind"));

        Assert.False(result.Eligible);
        Assert.StartsWith("The return window closed", result.Lines[0].Reason, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, 1, "hygiene")]
    [InlineData(2, 1, "Final-sale")]
    [InlineData(3, 2, "Only 1 unit")]
    [InlineData(9, 1, "does not exist")]
    [InlineData(3, 0, "at least 1")]
    public void Line_rules_block_ineligible_lines(int lineNo, int quantity, string expectedReason)
    {
        var result = Evaluate("A1003", new ReturnLineRequest(lineNo, quantity, "other"));

        Assert.False(result.Lines[0].Eligible);
        Assert.Contains(expectedReason, result.Lines[0].Reason, StringComparison.Ordinal);
        Assert.Equal(0m, result.TotalRefund);
    }

    [Fact]
    public void Undelivered_orders_cannot_be_returned_yet() =>
        Assert.Contains("not been delivered", Evaluate("A1004", new ReturnLineRequest(1, 1, "x")).Lines[0].Reason, StringComparison.Ordinal);
}

public class CommerceToolsTests
{
    private readonly CommerceSupportApp _app = new(FixedClock.Default);
    private static readonly ToolContext Maria = new("maria@example.com");
    private static readonly ToolContext John = new("john@example.com");

    private Task<ToolResult> Call(string tool, string json, ToolContext who) =>
        _app.Tools.InvokeAsync(tool, JsonDocument.Parse(json).RootElement, who);

    [Fact]
    public void Writes_are_exactly_the_state_changing_tools() =>
        Assert.Equal(["cancel_order", "create_return"],
            _app.Tools.Tools.Where(t => t.Effect == ToolEffect.Write).Select(t => t.Name).Order());

    [Fact]
    public async Task Another_customers_order_looks_exactly_like_a_missing_one()
    {
        var foreign = await Call("get_order", """{"order_no":"A1003"}""", Maria);
        var missing = await Call("get_order", """{"order_no":"Z9999"}""", Maria);

        Assert.True(foreign.IsError);
        Assert.Equal(missing.Content.Replace("Z9999", "A1003", StringComparison.Ordinal), foreign.Content);
    }

    [Fact]
    public async Task Order_view_includes_tracking_but_not_email_or_payment()
    {
        var result = await Call("get_order", """{"order_no":"A1004"}""", John);

        Assert.Contains("1Z999AA10123456785", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("john@", result.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("payment", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Only_unshipped_orders_can_be_cancelled()
    {
        var shipped = await Call("cancel_order", """{"order_no":"A1004","reason":"changed_mind"}""", John);
        var placed = await Call("cancel_order", """{"order_no":"A1005","reason":"ordered_by_mistake"}""", John);
        var again = await Call("cancel_order", """{"order_no":"A1005","reason":"other"}""", John);

        Assert.True(shipped.IsError);
        Assert.Contains("already shipped", shipped.Content, StringComparison.Ordinal);
        Assert.False(placed.IsError);
        Assert.True(again.IsError);
        Assert.Equal(1, _app.Counters()["orders_cancelled"]);
    }

    [Fact]
    public async Task Create_return_rechecks_the_rules_and_creates_nothing_for_ineligible_lines()
    {
        var result = await Call("create_return",
            """{"order_no":"A1003","lines":[{"line_no":2,"quantity":1,"reason":"other"}],"return_method":"prepaid_label"}""", John);

        Assert.True(result.IsError);
        Assert.Contains("Final-sale", result.Content, StringComparison.Ordinal);
        Assert.Equal(0, _app.Counters()["returns_created"]);
    }

    [Fact]
    public async Task Create_return_rejects_a_method_the_country_does_not_offer()
    {
        var result = await Call("create_return",
            """{"order_no":"A1001","lines":[{"line_no":1,"quantity":1,"reason":"too_large"}],"return_method":"prepaid_label"}""", Maria);

        Assert.True(result.IsError);
        Assert.Contains("qr_code_post_office", result.Content, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Create_return_issues_an_rma_for_eligible_lines()
    {
        var result = await Call("create_return",
            """{"order_no":"A1001","lines":[{"line_no":1,"quantity":1,"reason":"too_large"}],"return_method":"in_store"}""", Maria);

        Assert.False(result.IsError, result.Content);
        Assert.Equal(124.10m, Assert.Single(_app.Service.CreatedReturns).TotalRefund);
    }
}
