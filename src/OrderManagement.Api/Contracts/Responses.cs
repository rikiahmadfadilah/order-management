using OrderManagement.Api.Domain;

namespace OrderManagement.Api.Contracts;

public record OrderItemResponse(Guid ProductId, int Quantity, decimal UnitPrice);

public record OrderResponse(
    Guid Id,
    string CustomerId,
    string ShippingAddress,
    string Status,
    decimal TotalAmount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    List<OrderItemResponse> Items)
{
    public static OrderResponse From(Order o) => new(
        o.Id, o.CustomerId, o.ShippingAddress, o.Status, o.TotalAmount, o.CreatedAt, o.UpdatedAt,
        o.Items.OrderBy(i => i.ProductId)
               .Select(i => new OrderItemResponse(i.ProductId, i.Quantity, i.UnitPrice))
               .ToList());
}

public record ProductResponse(Guid Id, string Name, int StockQuantity, decimal Price);

public record PagedResponse<T>(List<T> Items, int Page, int PageSize, int TotalCount);

/// <summary>
/// Format error KONSISTEN untuk semua endpoint (requirement #4).
/// traceId = correlation ID, bisa dipakai men-trace request di log.
/// </summary>
public record ErrorResponse(string TraceId, string Code, string Message, List<string>? Errors = null);
