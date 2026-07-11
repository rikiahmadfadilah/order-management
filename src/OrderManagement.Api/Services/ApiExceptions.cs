namespace OrderManagement.Api.Services;

/// <summary>
/// Exception ber-tipe yang di-map ke status code oleh ExceptionHandlingMiddleware,
/// sehingga format error konsisten di semua endpoint.
/// </summary>
public abstract class ApiException : Exception
{
    public abstract int StatusCode { get; }
    public abstract string Code { get; }
    protected ApiException(string message) : base(message) { }
}

/// <summary>400 — request tidak valid secara format/parameter.</summary>
public sealed class BadRequestException : ApiException
{
    public override int StatusCode => StatusCodes.Status400BadRequest;
    public override string Code => "bad_request";
    public BadRequestException(string message) : base(message) { }
}

/// <summary>404 — resource tidak ditemukan.</summary>
public sealed class NotFoundException : ApiException
{
    public override int StatusCode => StatusCodes.Status404NotFound;
    public override string Code => "not_found";
    public NotFoundException(string message) : base(message) { }
}

/// <summary>409 — konflik state: transisi status invalid, idempotency key dipakai ulang, dll.</summary>
public sealed class ConflictException : ApiException
{
    public override int StatusCode => StatusCodes.Status409Conflict;
    public override string Code => "conflict";
    public ConflictException(string message) : base(message) { }
}

/// <summary>422 — request valid secara format tapi tidak bisa diproses (stock kurang, produk tidak ada).</summary>
public sealed class UnprocessableException : ApiException
{
    public override int StatusCode => StatusCodes.Status422UnprocessableEntity;
    public override string Code => "unprocessable";
    public UnprocessableException(string message) : base(message) { }
}
