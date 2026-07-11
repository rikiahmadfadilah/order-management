using Serilog.Context;

namespace OrderManagement.Api.Middleware;

/// <summary>
/// Membaca X-Correlation-ID dari request (atau generate baru), lalu:
/// 1. Menjadikannya TraceIdentifier -> muncul di semua ErrorResponse.traceId
/// 2. Push ke Serilog LogContext -> semua log dalam satu request punya
///    CorrelationId yang sama, bisa ditrace antar log (dan antar service
///    kalau caller meneruskan header yang sama).
/// 3. Mengembalikannya di response header supaya client bisa melaporkan ID
///    tersebut saat ada masalah.
/// </summary>
public class CorrelationIdMiddleware
{
    private const string HeaderName = "X-Correlation-ID";
    private readonly RequestDelegate _next;

    public CorrelationIdMiddleware(RequestDelegate next) => _next = next;

    public async Task Invoke(HttpContext context)
    {
        var correlationId =
            context.Request.Headers.TryGetValue(HeaderName, out var value)
            && !string.IsNullOrWhiteSpace(value)
                ? value.ToString()
                : Guid.NewGuid().ToString("N");

        context.TraceIdentifier = correlationId;
        context.Response.Headers[HeaderName] = correlationId;

        using (LogContext.PushProperty("CorrelationId", correlationId))
        {
            await _next(context);
        }
    }
}
