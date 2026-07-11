using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace OrderManagement.Tests;

/// <summary>
/// Menjalankan PostgreSQL ASLI (bukan EF in-memory provider), karena perilaku
/// locking, unique constraint blocking, dan conditional UPDATE — inti dari
/// semua skenario concurrency — hanya bisa diuji di database asli.
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    public WebApplicationFactory<Program> Factory { get; private set; } = default!;
    public string ConnectionString { get; private set; } = default!;

    public async Task InitializeAsync()
    {
        Factory = new WebApplicationFactory<Program>();
        ConnectionString = Factory.Services.GetRequiredService<IConfiguration>()
            .GetConnectionString("Default")!;

        // Terapkan script schema (urut nama file: 001, 002, ...)
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        var scriptDir = Path.Combine(AppContext.BaseDirectory, "db");
        foreach (var file in Directory.GetFiles(scriptDir, "*.sql").OrderBy(f => f))
        {
            var sql = await File.ReadAllTextAsync(file);
            await using var cmd = new NpgsqlCommand(sql, conn);
            try
            {
                await cmd.ExecuteNonQueryAsync();
            }
            catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateTable)
            {
                // Schema sudah diterapkan dari run sebelumnya - lewati.
            }
        }
    }

    public async Task DisposeAsync()
    {
        if (Factory is not null) await Factory.DisposeAsync();
    }

    // Helper akses DB langsung untuk seed & verifikasi

    public async Task<Guid> SeedProductAsync(int stock, decimal price = 10_000m, string? name = null)
    {
        var id = Guid.NewGuid();
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "INSERT INTO products (id, name, stock_quantity, price) VALUES (@id, @name, @stock, @price)", conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("name", name ?? $"Test Product {id:N}");
        cmd.Parameters.AddWithValue("stock", stock);
        cmd.Parameters.AddWithValue("price", price);
        await cmd.ExecuteNonQueryAsync();
        return id;
    }

    public async Task<int> GetStockAsync(Guid productId)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT stock_quantity FROM products WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", productId);
        return (int)(await cmd.ExecuteScalarAsync())!;
    }

    public async Task<long> CountOrdersForProductAsync(Guid productId)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            "SELECT COUNT(DISTINCT order_id) FROM order_items WHERE product_id = @id", conn);
        cmd.Parameters.AddWithValue("id", productId);
        return (long)(await cmd.ExecuteScalarAsync())!;
    }
}
