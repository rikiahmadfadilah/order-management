using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using OrderManagement.Api.Contracts;
using OrderManagement.Api.Data;
using OrderManagement.Api.Middleware;
using OrderManagement.Api.Services;
using Serilog;

var builder = WebApplication.CreateBuilder(args);

// Structured logging via Serilog (bukan Console.WriteLine) — konfigurasi
// (sink, level, template dengan CorrelationId) ada di appsettings.json.
builder.Host.UseSerilog((context, config) => config
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext());

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Default")));

builder.Services.AddScoped<OrderService>();

builder.Services.AddControllers()
    .ConfigureApiBehaviorOptions(options =>
    {
        // Samakan format error validasi otomatis [ApiController] dengan
        // ErrorResponse yang dipakai di semua tempat lain (requirement #4).
        options.InvalidModelStateResponseFactory = context =>
        {
            var errors = context.ModelState
                .Where(kv => kv.Value?.Errors.Count > 0)
                .SelectMany(kv => kv.Value!.Errors.Select(e =>
                    string.IsNullOrEmpty(kv.Key) ? e.ErrorMessage : $"{kv.Key}: {e.ErrorMessage}"))
                .ToList();

            var body = new ErrorResponse(
                context.HttpContext.TraceIdentifier,
                "validation_error",
                "Request validation failed.",
                errors);

            return new BadRequestObjectResult(body);
        };
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

// Urutan penting: correlation ID paling awal supaya semua log & error
// (termasuk dari middleware berikutnya) sudah membawa ID yang sama.
app.UseMiddleware<CorrelationIdMiddleware>();
app.UseSerilogRequestLogging();
app.UseMiddleware<ExceptionHandlingMiddleware>();

app.UseSwagger();
app.UseSwaggerUI();

app.MapControllers();

app.Run();

// Diperlukan agar WebApplicationFactory<Program> bisa dipakai di integration test.
public partial class Program { }
