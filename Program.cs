using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using UrlShortener.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();
builder.Services.AddProblemDetails();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor |
        ForwardedHeaders.XForwardedProto |
        ForwardedHeaders.XForwardedHost;
});

builder.Services.AddSingleton<SqlitePragmaInterceptor>();
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var configuredConnectionString = config.GetConnectionString("DefaultConnection");
    var connectionString = string.IsNullOrWhiteSpace(configuredConnectionString)
        ? "Data Source=shortener.db"
        : configuredConnectionString;

    options.UseSqlite(connectionString, sqlite => sqlite.CommandTimeout(5))
           .AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>());
});

builder.Services.Configure<RateLimitingOptions>(builder.Configuration.GetSection("RateLimiting"));

builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.OnRejected = async (context, cancellationToken) =>
    {
        var problemDetailsService = context.HttpContext.RequestServices.GetService<IProblemDetailsService>();
        if (problemDetailsService is not null)
        {
            await problemDetailsService.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = context.HttpContext,
                ProblemDetails =
                {
                    Title = "Too many requests",
                    Detail = "Rate limit exceeded. Please try again later.",
                    Status = StatusCodes.Status429TooManyRequests
                }
            });
        }
    };

    options.AddPolicy("shorten", httpContext =>
    {
        var settings = httpContext.RequestServices
            .GetRequiredService<IOptions<RateLimitingOptions>>().Value;
        var clientKey = httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: clientKey,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = settings.PermitLimit > 0 ? settings.PermitLimit : 30,
                Window = TimeSpan.FromSeconds(settings.WindowSeconds > 0 ? settings.WindowSeconds : 60),
                QueueLimit = 0
            });
    });
});

builder.Services.AddHealthChecks()
    .AddCheck<SqliteHealthCheck>("sqlite");

var app = builder.Build();

// Enable SQLite WAL mode once at startup for improved read/write concurrency
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    if (db.Database.IsSqlite())
    {
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
    }
}

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseRateLimiter();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

const int maxUrlLength = 2048;
var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "shorten", "stats", "openapi", "health" };

app.MapHealthChecks("/health");

// 1. Create short URL (supports optional custom alias, expiration, rate limiting + collision retries)
app.MapPost("/shorten", async Task<Results<Created<ShortenResponse>, ProblemHttpResult>> (
    ShortenRequest request,
    AppDbContext db,
    HttpContext http,
    IConfiguration config,
    CancellationToken ct) =>
{
    if (!TryValidateHttpUrl(request.Url, maxUrlLength, out var normalizedUrl, out var urlError))
    {
        return TypedResults.Problem(
            title: "Invalid URL",
            detail: urlError,
            statusCode: StatusCodes.Status400BadRequest);
    }

    DateTime? expiresAtUtc = null;
    if (request.ExpiresAtUtc is not null)
    {
        expiresAtUtc = request.ExpiresAtUtc.Value.ToUniversalTime();
        if (expiresAtUtc <= DateTime.UtcNow)
        {
            return TypedResults.Problem(
                title: "Invalid expiration",
                detail: "Expiration timestamp must be in the future.",
                statusCode: StatusCodes.Status400BadRequest);
        }
    }

    // Handle optional custom alias
    if (!string.IsNullOrWhiteSpace(request.CustomAlias))
    {
        var alias = request.CustomAlias.Trim();

        if (!AliasValidation.Pattern().IsMatch(alias) || reservedPaths.Contains(alias))
        {
            return TypedResults.Problem(
                title: "Invalid custom alias",
                detail: "Alias must be 3-20 alphanumeric/hyphen/underscore characters and not a reserved route.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var created = await TryCreateShortUrlAsync(db, http, config, normalizedUrl, alias, expiresAtUtc, ct);
        return created is not null
            ? created
            : TypedResults.Problem(
                title: "Alias conflict",
                detail: $"The alias '{alias}' is already in use.",
                statusCode: StatusCodes.Status409Conflict);
    }

    // Auto-generate 6-char code with up to 5 collision retries
    const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    const int maxRetries = 5;

    for (int attempt = 1; attempt <= maxRetries; attempt++)
    {
        var code = RandomNumberGenerator.GetString(chars, 6);
        var created = await TryCreateShortUrlAsync(db, http, config, normalizedUrl, code, expiresAtUtc, ct);
        if (created is not null)
        {
            return created;
        }
    }

    return TypedResults.Problem(
        title: "Short code generation failed",
        detail: "Could not generate a unique short code. Please try again.",
        statusCode: StatusCodes.Status503ServiceUnavailable);
})
.RequireRateLimiting("shorten")
.WithName("ShortenUrl")
.WithSummary("Create a short URL")
.ProducesProblem(StatusCodes.Status400BadRequest)
.ProducesProblem(StatusCodes.Status409Conflict)
.ProducesProblem(StatusCodes.Status429TooManyRequests)
.ProducesProblem(StatusCodes.Status503ServiceUnavailable);

// 2. Redirect and atomically increment click counter in a single round-trip
app.MapGet("/{code}", async Task<Results<RedirectHttpResult, ProblemHttpResult>> (
    string code,
    AppDbContext db,
    CancellationToken ct) =>
{
    var connection = db.Database.GetDbConnection();
    if (connection.State != ConnectionState.Open)
        await db.Database.OpenConnectionAsync(ct);

    await using var command = connection.CreateCommand();
    command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
    command.CommandText = """
        UPDATE ShortUrls
        SET ClickCount = ClickCount + 1,
            LastAccessedAtUtc = @now
        WHERE Code = @code
          AND (ExpiresAtUtc IS NULL OR ExpiresAtUtc > @now)
        RETURNING OriginalUrl;
        """;

    var nowParam = command.CreateParameter();
    nowParam.ParameterName = "@now";
    nowParam.Value = DateTime.UtcNow;
    command.Parameters.Add(nowParam);

    var codeParam = command.CreateParameter();
    codeParam.ParameterName = "@code";
    codeParam.Value = code;
    command.Parameters.Add(codeParam);

    var originalUrl = await command.ExecuteScalarAsync(ct) as string;

    if (originalUrl is null)
    {
        return TypedResults.Problem(
            title: "Short URL not found",
            detail: $"No active short URL exists for code '{code}'.",
            statusCode: StatusCodes.Status404NotFound);
    }

    return TypedResults.Redirect(originalUrl);
})
.WithName("RedirectShortUrl")
.WithSummary("Redirect to the original URL and record a click")
.Produces(StatusCodes.Status302Found)
.ProducesProblem(StatusCodes.Status404NotFound);

// 3. View click statistics for a short URL
app.MapGet("/stats/{code}", async Task<Results<Ok<UrlStatsResponse>, ProblemHttpResult>> (
    string code,
    AppDbContext db,
    CancellationToken ct) =>
{
    var stats = await db.ShortUrls
        .AsNoTracking()
        .Where(u => u.Code == code)
        .Select(u => new UrlStatsResponse(
            u.Code,
            u.OriginalUrl,
            u.ClickCount,
            u.CreatedAtUtc,
            u.LastAccessedAtUtc,
            u.ExpiresAtUtc))
        .FirstOrDefaultAsync(ct);

    return stats is not null
        ? TypedResults.Ok(stats)
        : TypedResults.Problem(
            title: "Short URL not found",
            detail: $"No short URL exists for code '{code}'.",
            statusCode: StatusCodes.Status404NotFound);
})
.WithName("GetShortUrlStats")
.WithSummary("Retrieve click statistics for a short URL")
.ProducesProblem(StatusCodes.Status404NotFound);

// 4. Delete a short URL
app.MapDelete("/{code}", async Task<Results<NoContent, ProblemHttpResult>> (
    string code,
    AppDbContext db,
    CancellationToken ct) =>
{
    var deletedCount = await db.ShortUrls
        .Where(u => u.Code == code)
        .ExecuteDeleteAsync(ct);

    return deletedCount > 0
        ? TypedResults.NoContent()
        : TypedResults.Problem(
            title: "Short URL not found",
            detail: $"No short URL exists for code '{code}'.",
            statusCode: StatusCodes.Status404NotFound);
})
.WithName("DeleteShortUrl")
.WithSummary("Delete a short URL")
.ProducesProblem(StatusCodes.Status404NotFound);

app.Run();

static async Task<Created<ShortenResponse>?> TryCreateShortUrlAsync(
    AppDbContext db,
    HttpContext http,
    IConfiguration config,
    string originalUrl,
    string code,
    DateTime? expiresAtUtc,
    CancellationToken ct)
{
    var entry = new ShortUrl
    {
        OriginalUrl = originalUrl,
        Code = code,
        ExpiresAtUtc = expiresAtUtc
    };
    db.ShortUrls.Add(entry);

    try
    {
        await db.SaveChangesAsync(ct);
        var shortUrl = BuildShortUrl(http, config, code);
        return TypedResults.Created($"/{code}", new ShortenResponse(shortUrl, code, expiresAtUtc));
    }
    catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
    {
        // Detach the collided entity so subsequent retries start with a clean tracker
        db.Entry(entry).State = EntityState.Detached;
        return null;
    }
}

static bool TryValidateHttpUrl(string? rawUrl, int maxLength, out string normalizedUrl, out string error)
{
    normalizedUrl = string.Empty;

    if (string.IsNullOrWhiteSpace(rawUrl))
    {
        error = "URL is required.";
        return false;
    }

    var trimmed = rawUrl.Trim();
    if (trimmed.Length > maxLength)
    {
        error = $"URL must not exceed {maxLength} characters.";
        return false;
    }

    if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
        (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) ||
        string.IsNullOrWhiteSpace(uri.Host))
    {
        error = "URL must be a valid absolute HTTP or HTTPS URL.";
        return false;
    }

    normalizedUrl = trimmed;
    error = string.Empty;
    return true;
}

static string BuildShortUrl(HttpContext http, IConfiguration config, string code)
{
    var configuredBaseUrl = config["BaseUrl"];
    if (!string.IsNullOrWhiteSpace(configuredBaseUrl) &&
        Uri.TryCreate(configuredBaseUrl.Trim(), UriKind.Absolute, out var baseUri) &&
        (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
    {
        return $"{baseUri.AbsoluteUri.TrimEnd('/')}/{code}";
    }

    return $"{http.Request.Scheme}://{http.Request.Host}/{code}";
}

static bool IsUniqueConstraintViolation(DbUpdateException ex) =>
    ex.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 }; // SQLITE_CONSTRAINT_UNIQUE

public partial class Program;

public record ShortenRequest(string? Url, string? CustomAlias = null, DateTime? ExpiresAtUtc = null);
public record ShortenResponse(string ShortUrl, string Code, DateTime? ExpiresAtUtc = null);
public record UrlStatsResponse(
    string Code,
    string OriginalUrl,
    int ClickCount,
    DateTime CreatedAtUtc,
    DateTime? LastAccessedAtUtc,
    DateTime? ExpiresAtUtc);

public sealed class RateLimitingOptions
{
    public int PermitLimit { get; set; } = 30;
    public int WindowSeconds { get; set; } = 60;
}

static partial class AliasValidation
{
    [GeneratedRegex("^[a-zA-Z0-9_-]{3,20}$")]
    public static partial Regex Pattern();
}

/// <summary>
/// Verifies database connectivity for the /health endpoint.
/// </summary>
sealed class SqliteHealthCheck(AppDbContext db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(
        HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return await db.Database.CanConnectAsync(cancellationToken)
            ? HealthCheckResult.Healthy()
            : HealthCheckResult.Unhealthy("Cannot connect to the SQLite database.");
    }
}

/// <summary>
/// Configures per-connection SQLite PRAGMA settings whenever EF Core opens a connection.
/// </summary>
sealed class SqlitePragmaInterceptor : DbConnectionInterceptor
{
    private const string PragmaSql = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = NORMAL;";

    public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
    {
        using var command = connection.CreateCommand();
        command.CommandText = PragmaSql;
        command.ExecuteNonQuery();
    }

    public override async Task ConnectionOpenedAsync(
        DbConnection connection,
        ConnectionEndEventData eventData,
        CancellationToken cancellationToken = default)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = PragmaSql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}