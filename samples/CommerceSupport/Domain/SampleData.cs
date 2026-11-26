using System.Collections.Concurrent;

namespace CommerceSupport.Domain;

public interface IOrderStore
{
    Order? Find(string orderNo);

    void Save(Order order);

    ReturnPolicy PolicyFor(string country);
}

/// <summary>Fictional demo data. Dates are relative to "today" so the demo behaves the same on any day.</summary>
public sealed class InMemoryOrderStore : IOrderStore
{
    private readonly ConcurrentDictionary<string, Order> _orders;
    private readonly Dictionary<string, ReturnPolicy> _policies;

    public InMemoryOrderStore(IEnumerable<Order> orders, IEnumerable<ReturnPolicy> policies)
    {
        _orders = new(orders.ToDictionary(o => o.OrderNo), StringComparer.OrdinalIgnoreCase);
        _policies = policies.ToDictionary(p => p.Country, StringComparer.OrdinalIgnoreCase);
    }

    public Order? Find(string orderNo) => _orders.GetValueOrDefault(orderNo);

    public void Save(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        _orders[order.OrderNo] = order;
    }

    public ReturnPolicy PolicyFor(string country) =>
        _policies.GetValueOrDefault(country) ?? _policies["DEFAULT"];

    public static InMemoryOrderStore CreateSample(TimeProvider clock)
    {
        ArgumentNullException.ThrowIfNull(clock);
        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

        Order[] orders =
        [
            new("A1001", "maria@example.com", "IT", "EUR", OrderStatus.Delivered, today.AddDays(-12), today.AddDays(-8), "card",
            [
                new(1, "JKT-DENIM-M", "Denim jacket, M", "outerwear", 1, 129.00m),
                new(2, "TEE-LOGO-S", "Logo T-shirt, S", "tops", 2, 29.00m),
            ],
            new Shipment("BRT", "BRT-5580012", "delivered", today.AddDays(-8))),
            new("A1002", "maria@example.com", "IT", "EUR", OrderStatus.Delivered, today.AddDays(-60), today.AddDays(-55), "card",
            [
                new(1, "BAG-TOTE-BLK", "Leather tote, black", "bags", 1, 189.00m),
            ],
            new Shipment("BRT", "BRT-5512398", "delivered", today.AddDays(-55))),
            new("A1003", "john@example.com", "US", "USD", OrderStatus.Delivered, today.AddDays(-6), today.AddDays(-3), "paypal",
            [
                new(1, "SWM-BIKINI-M", "Bikini set, M", "swimwear", 1, 79.00m),
                new(2, "DRS-MIDI-S", "Midi dress, S (sale)", "dresses", 1, 49.00m, IsFinalSale: true),
                new(3, "JNS-SKINNY-28", "Skinny jeans, 28", "denim", 2, 98.00m, ReturnedQuantity: 1),
            ],
            new Shipment("UPS", "1Z999AA10123456784", "delivered", today.AddDays(-3))),
            new("A1004", "john@example.com", "US", "USD", OrderStatus.Shipped, today.AddDays(-2), null, "card",
            [
                new(1, "SNK-WHT-42", "White sneakers, 42", "shoes", 1, 120.00m),
            ],
            new Shipment("UPS", "1Z999AA10123456785", "in_transit", today.AddDays(1))),
            new("A1005", "john@example.com", "US", "USD", OrderStatus.Placed, today, null, "card",
            [
                new(1, "HAT-BKT-BLK", "Bucket hat, black", "accessories", 1, 35.00m),
            ]),
        ];

        ReturnPolicy[] policies =
        [
            new("IT", 30, 4.90m, ["qr_code_post_office", "courier_pickup", "in_store"], ["swimwear", "underwear"]),
            new("US", 30, 0m, ["prepaid_label", "in_store"], ["swimwear", "underwear"]),
            new("DEFAULT", 14, 5.00m, ["prepaid_label"], ["swimwear", "underwear"]),
        ];

        return new InMemoryOrderStore(orders, policies);
    }
}
