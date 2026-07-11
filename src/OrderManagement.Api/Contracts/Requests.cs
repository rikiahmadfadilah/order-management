using System.ComponentModel.DataAnnotations;

namespace OrderManagement.Api.Contracts;

public class CreateOrderRequest
{
    [Required]
    public string? CustomerId { get; set; }

    [Required, MinLength(1, ErrorMessage = "Order must contain at least one item")]
    public List<OrderItemRequest>? Items { get; set; }

    [Required]
    public string? ShippingAddress { get; set; }
}

public class OrderItemRequest
{
    [Required]
    public Guid ProductId { get; set; }

    [Range(1, int.MaxValue, ErrorMessage = "Quantity must be at least 1")]
    public int Quantity { get; set; }
}

public class UpdateStatusRequest
{
    [Required]
    public string? Status { get; set; }
}

public class CreateProductRequest
{
    [Required, MaxLength(150)]
    public string? Name { get; set; }

    [Range(0, int.MaxValue, ErrorMessage = "Stock quantity must be non-negative")]
    public int StockQuantity { get; set; }

    [Range(0, double.MaxValue, ErrorMessage = "Price must be non-negative")]
    public decimal Price { get; set; }
}

public class UpdateProductRequest
{
    [Required, MaxLength(150)]
    public string? Name { get; set; }

    [Range(0, int.MaxValue, ErrorMessage = "Stock quantity must be non-negative")]
    public int StockQuantity { get; set; }

    [Range(0, double.MaxValue, ErrorMessage = "Price must be non-negative")]
    public decimal Price { get; set; }
}
