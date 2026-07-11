using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using OrderManagement.Api.Contracts;
using OrderManagement.Api.Data;
using OrderManagement.Api.Domain;

namespace OrderManagement.Api.Services;

public class OrderService
{
    private readonly AppDbContext _db;
    private readonly ILogger<OrderService> _logger;

    public OrderService(AppDbContext db, ILogger<OrderService> logger)
    {
        _db = db;
        _logger = logger;
    }

    /// <summary>
    /// State machine transisi status: target -> status asal yang diizinkan.
    /// Divalidasi ATOMIK di WHERE clause UPDATE, bukan read-then-write,
    /// sehingga concurrent update (Skenario B) hanya bisa dimenangkan satu request.
    /// </summary>
    private static readonly Dictionary<string, string[]> AllowedFrom = new()
    {
        [OrderStatus.Confirmed] = new[] { OrderStatus.Pending },
        [OrderStatus.Shipped]   = new[] { OrderStatus.Confirmed },
        [OrderStatus.Delivered] = new[] { OrderStatus.Shipped },
        [OrderStatus.Cancelled] = new[] { OrderStatus.Pending, OrderStatus.Confirmed },
    };

    // =================================================================
    // CREATE ORDER (Skenario A: concurrent stock, Skenario C: idempotency race)
    // =================================================================
    public async Task<(OrderResponse Order, bool Created)> CreateOrderAsync(
        CreateOrderRequest request, string idempotencyKey, CancellationToken ct)
    {
        var payloadHash = ComputePayloadHash(request);

        // Gabungkan item dengan productId sama, lalu urutkan ascending.
        // Urutan konsisten = mencegah deadlock saat dua transaksi
        // mengunci beberapa baris products sekaligus.
        var items = request.Items!
            .GroupBy(i => i.ProductId)
            .Select(g => (ProductId: g.Key, Quantity: g.Sum(i => i.Quantity)))
            .OrderBy(i => i.ProductId)
            .ToList();

        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // --- Idempotency (Skenario C) ---
        // Insert key di AWAL transaksi. Kalau dua request dengan key sama tiba
        // bersamaan, request kedua akan MENUNGGU di unique index sampai request
        // pertama commit, lalu mendapat unique violation -> ditangani sebagai replay.
        // Database yang menjamin "hanya satu order dibuat", bukan aplikasi.
        try
        {
            await _db.Database.ExecuteSqlAsync(
                $"INSERT INTO idempotency_keys (key, payload_hash) VALUES ({idempotencyKey}, {payloadHash})",
                ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            await tx.RollbackAsync(ct);
            return await HandleIdempotentReplayAsync(idempotencyKey, payloadHash, ct);
        }

        // Validasi produk ada + ambil harga untuk snapshot.
        var productIds = items.Select(i => i.ProductId).ToList();
        var products = await _db.Products.AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, ct);

        var missing = productIds.Where(id => !products.ContainsKey(id)).ToList();
        if (missing.Count > 0)
            throw new UnprocessableException($"Product(s) not found: {string.Join(", ", missing)}");

        // --- Pengurangan stock ATOMIK (Skenario A) ---
        // Pengecekan "stock cukup?" dan pengurangan terjadi dalam SATU statement,
        // jadi tidak ada celah read-then-write. Kalau 0 baris ter-update berarti
        // stock tidak cukup -> transaksi di-rollback (termasuk idempotency key,
        // sehingga client boleh retry dengan key yang sama).
        foreach (var item in items)
        {
            var affected = await _db.Database.ExecuteSqlAsync(
                $"""
                 UPDATE products
                 SET stock_quantity = stock_quantity - {item.Quantity}
                 WHERE id = {item.ProductId} AND stock_quantity >= {item.Quantity}
                 """, ct);

            if (affected == 0)
            {
                _logger.LogWarning("Insufficient stock for product {ProductId} (requested {Quantity})",
                    item.ProductId, item.Quantity);
                throw new UnprocessableException($"Insufficient stock for product {item.ProductId}");
            }
        }

        var now = DateTimeOffset.UtcNow;
        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerId = request.CustomerId!,
            ShippingAddress = request.ShippingAddress!,
            Status = OrderStatus.Pending,
            CreatedAt = now,
            UpdatedAt = now,
            Items = items.Select(i => new OrderItem
            {
                Id = Guid.NewGuid(),
                ProductId = i.ProductId,
                Quantity = i.Quantity,
                UnitPrice = products[i.ProductId].Price // snapshot harga saat order
            }).ToList()
        };
        order.TotalAmount = order.Items.Sum(i => i.UnitPrice * i.Quantity);

        _db.Orders.Add(order);
        await _db.SaveChangesAsync(ct);

        // Tautkan order ke idempotency key (masih dalam transaksi yang sama).
        await _db.Database.ExecuteSqlAsync(
            $"UPDATE idempotency_keys SET order_id = {order.Id} WHERE key = {idempotencyKey}", ct);

        await tx.CommitAsync(ct);

        _logger.LogInformation("Order {OrderId} created for customer {CustomerId}, total {TotalAmount}",
            order.Id, order.CustomerId, order.TotalAmount);

        return (OrderResponse.From(order), true);
    }

    private async Task<(OrderResponse, bool)> HandleIdempotentReplayAsync(
        string key, string payloadHash, CancellationToken ct)
    {
        var record = await _db.IdempotencyKeys.AsNoTracking()
            .FirstOrDefaultAsync(k => k.Key == key, ct);

        // Secara teori tidak terjadi (insert menunggu sampai pemilik key commit/abort),
        // tapi tetap ditangani defensif.
        if (record is null || record.OrderId is null)
            throw new ConflictException(
                "A request with the same Idempotency-Key is being processed. Please retry.");

        if (!string.Equals(record.PayloadHash, payloadHash, StringComparison.OrdinalIgnoreCase))
            throw new ConflictException(
                "Idempotency-Key has already been used with a different payload.");

        _logger.LogInformation("Idempotent replay detected for key {IdempotencyKey}, returning order {OrderId}",
            key, record.OrderId);

        var order = await _db.Orders.AsNoTracking()
            .Include(o => o.Items)
            .FirstAsync(o => o.Id == record.OrderId.Value, ct);

        return (OrderResponse.From(order), false);
    }

    // =================================================================
    // GET / LIST
    // =================================================================
    public async Task<OrderResponse> GetOrderAsync(Guid id, CancellationToken ct)
    {
        var order = await _db.Orders.AsNoTracking()
            .Include(o => o.Items)
            .FirstOrDefaultAsync(o => o.Id == id, ct)
            ?? throw new NotFoundException($"Order {id} not found");

        return OrderResponse.From(order);
    }

    public async Task<PagedResponse<OrderResponse>> ListOrdersAsync(
        string? status, string? customerId, DateTimeOffset? from, DateTimeOffset? to,
        int page, int pageSize, CancellationToken ct)
    {
        if (status is not null && !OrderStatus.All.Contains(status))
            throw new BadRequestException(
                $"Unknown status '{status}'. Valid values: {string.Join(", ", OrderStatus.All)}");

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _db.Orders.AsNoTracking().Include(o => o.Items).AsQueryable();

        if (status is not null)     query = query.Where(o => o.Status == status);
        if (customerId is not null) query = query.Where(o => o.CustomerId == customerId);
        if (from is not null)       query = query.Where(o => o.CreatedAt >= from.Value.ToUniversalTime());
        if (to is not null)         query = query.Where(o => o.CreatedAt <= to.Value.ToUniversalTime());

        var total = await query.CountAsync(ct);
        var orders = await query
            .OrderByDescending(o => o.CreatedAt)
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync(ct);

        return new PagedResponse<OrderResponse>(
            orders.Select(OrderResponse.From).ToList(), page, pageSize, total);
    }

    // =================================================================
    // UPDATE STATUS (Skenario B: concurrent status update)
    // =================================================================
    public async Task<OrderResponse> UpdateStatusAsync(Guid id, string targetStatus, CancellationToken ct)
    {
        if (!OrderStatus.All.Contains(targetStatus))
            throw new BadRequestException(
                $"Unknown status '{targetStatus}'. Valid values: {string.Join(", ", OrderStatus.All)}");

        if (targetStatus == OrderStatus.Pending)
            throw new ConflictException("Order cannot be moved back to Pending");

        // Cancel punya efek samping (restore stock) -> jalur khusus.
        if (targetStatus == OrderStatus.Cancelled)
            return await CancelOrderAsync(id, ct);

        // Conditional UPDATE: validasi transisi ada di WHERE clause.
        // Dua admin update bersamaan -> PostgreSQL mengunci baris; request kedua
        // menunggu, lalu WHERE dievaluasi ulang terhadap status BARU -> 0 baris
        // -> 409. Hanya satu yang menang, yang kalah dapat error jelas.
        var allowed = AllowedFrom[targetStatus];
        var affected = await _db.Database.ExecuteSqlAsync(
            $"""
             UPDATE orders
             SET status = {targetStatus}, updated_at = now()
             WHERE id = {id} AND status = ANY({allowed})
             """, ct);

        if (affected == 0)
            await ThrowNotFoundOrConflictAsync(id, targetStatus, ct);

        _logger.LogInformation("Order {OrderId} status updated to {Status}", id, targetStatus);
        return await GetOrderAsync(id, ct);
    }

    // =================================================================
    // CANCEL (+ restore stock, atomik dalam satu transaksi)
    // =================================================================
    public async Task<OrderResponse> CancelOrderAsync(Guid id, CancellationToken ct)
    {
        await using var tx = await _db.Database.BeginTransactionAsync(ct);

        // Conditional update dulu: hanya satu request cancel yang bisa "menang".
        // Karena restore stock ada di transaksi yang SAMA dan hanya jalan kalau
        // update ini affected = 1, double-restore tidak mungkin terjadi.
        var affected = await _db.Database.ExecuteSqlAsync(
            $"""
             UPDATE orders
             SET status = {OrderStatus.Cancelled}, updated_at = now()
             WHERE id = {id} AND status = ANY({AllowedFrom[OrderStatus.Cancelled]})
             """, ct);

        if (affected == 0)
            await ThrowNotFoundOrConflictAsync(id, OrderStatus.Cancelled, ct);

        // Restore stock — urut productId ascending, konsisten dengan create,
        // untuk mencegah deadlock antara create vs cancel yang menyentuh
        // produk yang sama.
        var items = await _db.OrderItems.AsNoTracking()
            .Where(i => i.OrderId == id)
            .OrderBy(i => i.ProductId)
            .Select(i => new { i.ProductId, i.Quantity })
            .ToListAsync(ct);

        foreach (var item in items)
        {
            await _db.Database.ExecuteSqlAsync(
                $"UPDATE products SET stock_quantity = stock_quantity + {item.Quantity} WHERE id = {item.ProductId}",
                ct);
        }

        await tx.CommitAsync(ct);

        _logger.LogInformation("Order {OrderId} cancelled, stock restored for {ItemCount} product(s)",
            id, items.Count);
        return await GetOrderAsync(id, ct);
    }

    private async Task ThrowNotFoundOrConflictAsync(Guid id, string targetStatus, CancellationToken ct)
    {
        var current = await _db.Orders.AsNoTracking()
            .Where(o => o.Id == id)
            .Select(o => o.Status)
            .FirstOrDefaultAsync(ct);

        if (current is null)
            throw new NotFoundException($"Order {id} not found");

        throw new ConflictException($"Invalid status transition from '{current}' to '{targetStatus}'");
    }

    private static readonly JsonSerializerOptions HashJsonOptions = new(JsonSerializerDefaults.Web);

    private static string ComputePayloadHash(CreateOrderRequest request) =>
        Convert.ToHexString(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(request, HashJsonOptions)))
        .ToLowerInvariant();
}
