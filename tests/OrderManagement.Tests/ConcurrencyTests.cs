using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;

namespace OrderManagement.Tests;

// Integration test untuk ketiga skenario concurrency yang diwajibkan.
// Semua test hit API asli + PostgreSQL asli (instance yang sudah dikonfigurasi di appsettings.json) supaya perilaku locking database benar-benar teruji.
public class ConcurrencyTests : IClassFixture<ApiFixture>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly ApiFixture _fx;

    public ConcurrencyTests(ApiFixture fx) => _fx = fx;

    // Skenario A: dua order @10 unit, stock hanya 15 -> tepat SATU berhasil, stock akhir = 5, tidak pernah minus.
    [Fact]
    public async Task ScenarioA_ConcurrentStockDeduction_OnlyOneOrderSucceeds()
    {
        var productId = await _fx.SeedProductAsync(stock: 15);
        var client = _fx.Factory.CreateClient();

        var task1 = PostOrderAsync(client, productId, quantity: 10, idempotencyKey: Guid.NewGuid().ToString());
        var task2 = PostOrderAsync(client, productId, quantity: 10, idempotencyKey: Guid.NewGuid().ToString());
        var responses = await Task.WhenAll(task1, task2);

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.UnprocessableEntity));

        // Stock terdeduksi tepat 10, bukan 20, dan tidak minus.
        Assert.Equal(5, await _fx.GetStockAsync(productId));
    }

    // Skenario B: dua admin update status bersamaan (Shipped vs Cancelled) -> tepat satu menang, yang lain dapat 409 dengan pesan jelas.
    [Fact]
    public async Task ScenarioB_ConcurrentStatusUpdate_OnlyOneWins()
    {
        var productId = await _fx.SeedProductAsync(stock: 100);
        var client = _fx.Factory.CreateClient();

        // Buat order lalu bawa ke Confirmed (dari sini Shipped dan Cancelled
        // sama-sama transisi yang valid — race yang sesungguhnya).
        var orderId = await CreateOrderAsync(client, productId, quantity: 2);
        var confirm = await PatchStatusAsync(client, orderId, "Confirmed");
        Assert.Equal(HttpStatusCode.OK, confirm.StatusCode);

        var shipTask = PatchStatusAsync(client, orderId, "Shipped");
        var cancelTask = client.PostAsync($"/api/orders/{orderId}/cancel", null);
        var responses = await Task.WhenAll(shipTask, cancelTask);

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.OK));
        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        // Status akhir harus salah satu terminal path, dan stock konsisten dengan siapa yang menang: cancel menang -> stock kembali 100,
        // ship menang -> tetap 98.
        var finalStatus = await GetOrderStatusAsync(client, orderId);
        var finalStock = await _fx.GetStockAsync(productId);

        if (finalStatus == "Cancelled") Assert.Equal(100, finalStock);
        else { Assert.Equal("Shipped", finalStatus); Assert.Equal(98, finalStock); }
    }

    // Skenario C: dua POST /orders dengan Idempotency-Key SAMA tiba bersamaan (sebelum salah satu commit) -> hanya SATU order dibuat,
    // stock hanya terdeduksi sekali, kedua client dapat order yang sama.
    [Fact]
    public async Task ScenarioC_IdempotentCreateUnderRace_OnlyOneOrderCreated()
    {
        var productId = await _fx.SeedProductAsync(stock: 50);
        var client = _fx.Factory.CreateClient();
        var sharedKey = Guid.NewGuid().ToString();

        var task1 = PostOrderAsync(client, productId, quantity: 10, idempotencyKey: sharedKey);
        var task2 = PostOrderAsync(client, productId, quantity: 10, idempotencyKey: sharedKey);
        var responses = await Task.WhenAll(task1, task2);

        // Keduanya sukses dari sisi client (satu 201, satu 200 replay)...
        Assert.All(responses, r => Assert.True(r.IsSuccessStatusCode,
            $"Expected success, got {(int)r.StatusCode}"));

        // ...tapi mengembalikan ORDER YANG SAMA.
        var orderIds = new List<Guid>();
        foreach (var response in responses)
            orderIds.Add(await ReadOrderIdAsync(response));
        Assert.Equal(orderIds[0], orderIds[1]);

        // Dan di database hanya ada satu order + stock terdeduksi sekali.
        Assert.Equal(1, await _fx.CountOrdersForProductAsync(productId));
        Assert.Equal(40, await _fx.GetStockAsync(productId));
    }

    // Validasi replay dengan key sama tapi payload BEDA harus ditolak 409.
    [Fact]
    public async Task IdempotencyKeyReuse_WithDifferentPayload_Returns409()
    {
        var productId = await _fx.SeedProductAsync(stock: 50);
        var client = _fx.Factory.CreateClient();
        var key = Guid.NewGuid().ToString();

        var first = await PostOrderAsync(client, productId, quantity: 1, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var second = await PostOrderAsync(client, productId, quantity: 2, idempotencyKey: key);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
    }

    // ProductId di items merujuk produk yang tidak ada di database -> 422, bukan 500.
    [Fact]
    public async Task CreateOrder_WithNonExistentProduct_Returns422()
    {
        var client = _fx.Factory.CreateClient();

        var response = await PostOrderAsync(
            client, productId: Guid.NewGuid(), quantity: 1, idempotencyKey: Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
    }

    // order pada status terminal tidak bisa diubah lagi.
    [Fact]
    public async Task TerminalStatus_CannotBeChanged()
    {
        var productId = await _fx.SeedProductAsync(stock: 50);
        var client = _fx.Factory.CreateClient();

        var orderId = await CreateOrderAsync(client, productId, quantity: 1);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/orders/{orderId}/cancel", null)).StatusCode);

        var afterCancel = await PatchStatusAsync(client, orderId, "Confirmed");
        Assert.Equal(HttpStatusCode.Conflict, afterCancel.StatusCode);

        // Cancel kedua juga ditolak -> stock tidak di-restore dua kali.
        var secondCancel = await client.PostAsync($"/api/orders/{orderId}/cancel", null);
        Assert.Equal(HttpStatusCode.Conflict, secondCancel.StatusCode);
        Assert.Equal(50, await _fx.GetStockAsync(productId));
    }

    // Helpers

    private static async Task<HttpResponseMessage> PostOrderAsync(
        HttpClient client, Guid productId, int quantity, string idempotencyKey)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/orders")
        {
            Content = JsonContent.Create(new
            {
                customerId = "cust-001",
                shippingAddress = "Jl. Testing No. 1, Bandung",
                items = new[] { new { productId, quantity } }
            })
        };
        request.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(request);
    }

    private static async Task<Guid> CreateOrderAsync(HttpClient client, Guid productId, int quantity)
    {
        var response = await PostOrderAsync(client, productId, quantity, Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await ReadOrderIdAsync(response);
    }

    private static Task<HttpResponseMessage> PatchStatusAsync(HttpClient client, Guid orderId, string status)
        => client.PatchAsync($"/api/orders/{orderId}/status", JsonContent.Create(new { status }));

    private static async Task<Guid> ReadOrderIdAsync(HttpResponseMessage response)
    {
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<string> GetOrderStatusAsync(HttpClient client, Guid orderId)
    {
        using var doc = JsonDocument.Parse(
            await client.GetStringAsync($"/api/orders/{orderId}"));
        return doc.RootElement.GetProperty("status").GetString()!;
    }
}
