using Microsoft.AspNetCore.Mvc;
using OrderManagement.Api.Contracts;
using OrderManagement.Api.Services;

namespace OrderManagement.Api.Controllers;

[ApiController]
[Route("api/orders")]
public class OrdersController : ControllerBase
{
    private readonly OrderService _service;

    public OrdersController(OrderService service) => _service = service;

    /// <summary>
    /// Create Order. Header Idempotency-Key WAJIB — mencegah double order
    /// saat client retry / double-click. Request pertama -> 201 Created,
    /// replay dengan key + payload sama -> 200 OK dengan order yang sama.
    /// </summary>
    [HttpPost]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status422UnprocessableEntity)]
    public async Task<IActionResult> Create(
        [FromBody] CreateOrderRequest request,
        [FromHeader(Name = "Idempotency-Key")] string? idempotencyKey,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(idempotencyKey))
            throw new BadRequestException("Idempotency-Key header is required");
        if (idempotencyKey.Length > 100)
            throw new BadRequestException("Idempotency-Key must be at most 100 characters");

        var (order, created) = await _service.CreateOrderAsync(request, idempotencyKey.Trim(), ct);

        return created
            ? CreatedAtAction(nameof(Get), new { id = order.Id }, order)
            : Ok(order);
    }

    /// <summary>Get Order by ID.</summary>
    [HttpGet("{id:guid}")]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Get(Guid id, CancellationToken ct)
        => Ok(await _service.GetOrderAsync(id, ct));

    /// <summary>List Orders dengan filter (status, customerId, date range) + pagination.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(PagedResponse<OrderResponse>), StatusCodes.Status200OK)]
    public async Task<IActionResult> List(
        [FromQuery] string? status,
        [FromQuery] string? customerId,
        [FromQuery] DateTimeOffset? from,
        [FromQuery] DateTimeOffset? to,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken ct = default)
        => Ok(await _service.ListOrdersAsync(status, customerId, from, to, page, pageSize, ct));

    /// <summary>
    /// Update Order Status. Transisi valid:
    /// Pending -> Confirmed | Cancelled; Confirmed -> Shipped | Cancelled;
    /// Shipped -> Delivered. Delivered/Cancelled = terminal.
    /// Transisi invalid / kalah race -> 409 Conflict.
    /// </summary>
    [HttpPatch("{id:guid}/status")]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> UpdateStatus(
        Guid id, [FromBody] UpdateStatusRequest request, CancellationToken ct)
        => Ok(await _service.UpdateStatusAsync(id, request.Status!, ct));

    /// <summary>
    /// Cancel Order — hanya untuk status Pending/Confirmed. Stock dikembalikan
    /// dalam transaksi yang sama.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [ProducesResponseType(typeof(OrderResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ErrorResponse), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> Cancel(Guid id, CancellationToken ct)
        => Ok(await _service.CancelOrderAsync(id, ct));
}
