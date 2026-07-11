namespace OrderManagement.Api.Domain;

/// <summary>
/// Status order sebagai string constant (bukan enum) supaya mapping ke
/// kolom VARCHAR + CHECK constraint di database eksplisit dan mudah dibaca
/// di query/log. State machine transisi didefinisikan di OrderService.
/// </summary>
public static class OrderStatus
{
    public const string Pending   = "Pending";
    public const string Confirmed = "Confirmed";
    public const string Shipped   = "Shipped";
    public const string Delivered = "Delivered";
    public const string Cancelled = "Cancelled";

    public static readonly string[] All = { Pending, Confirmed, Shipped, Delivered, Cancelled };
}

public class Product
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int StockQuantity { get; set; }
    public decimal Price { get; set; }
}

public class Order
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = string.Empty;
    public string ShippingAddress { get; set; } = string.Empty;
    public string Status { get; set; } = OrderStatus.Pending;
    public decimal TotalAmount { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    public List<OrderItem> Items { get; set; } = new();
}

public class OrderItem
{
    public Guid Id { get; set; }
    public Guid OrderId { get; set; }
    public Guid ProductId { get; set; }
    public int Quantity { get; set; }
    public decimal UnitPrice { get; set; }
}

/// <summary>
/// Satu baris per Idempotency-Key. Di-insert di AWAL transaksi create order;
/// PRIMARY KEY (unique constraint) di kolom Key membuat database sendiri
/// yang menolak request duplikat, bahkan saat dua request tiba bersamaan
/// (Skenario C).
/// </summary>
public class IdempotencyRecord
{
    public string Key { get; set; } = string.Empty;
    public Guid? OrderId { get; set; }
    public string PayloadHash { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}
