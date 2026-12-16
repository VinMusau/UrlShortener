using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using UrlShortener.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddProblemDetails();
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders =
        ForwardedHeaders.XForwardedFor |
        ForwardedHeaders.XForwardedProto |
        ForwardedHeaders.XForwardedHost;
});

var configuredConnectionString = builder.Configuration.GetConnectionString("DefaultConnection");
var connectionString = string.IsNullOrWhiteSpace(configuredConnectionString)
    ? "Data Source=shortener.db"
    : configuredConnectionString;

builder.Services.AddSingleton<SqlitePragmaInterceptor>();
builder.Services.AddDbContext<AppDbContext>((sp, options) =>
    options.UseSqlite(connectionString, sqlite => sqlite.CommandTimeout(5))
           .AddInterceptors(sp.GetRequiredService<SqlitePragmaInterceptor>()));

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

const int maxUrlLength = 2048;
var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "shorten", "stats" };
var aliasPattern = new Regex("^[a-zA-Z0-9_-]{3,20}$", RegexOptions.Compiled);

// 1. Create short URL (supports optional custom alias + collision retries)
app.MapPost("/shorten", async (ShortenRequest request, AppDbContext db, HttpContext http, IConfiguration config) =>
{
    if (!TryValidateHttpUrl(request.Url, maxUrlLength, out var normalizedUrl, out var urlError))
    {
        return Results.Problem(
            title: "Invalid URL",
            detail: urlError,
            statusCode: StatusCodes.Status400BadRequest);
    }

    // Handle optional custom alias
    if (!string.IsNullOrWhiteSpace(request.CustomAlias))
    {
        var alias = request.CustomAlias.Trim();

        if (!aliasPattern.IsMatch(alias) || reservedPaths.Contains(alias))
        {
            return Results.Problem(
                title: "Invalid custom alias",
                detail: "Alias must be 3-20 alphanumeric/hyphen/underscore characters and not a reserved route.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var entry = new ShortUrl { OriginalUrl = normalizedUrl, Code = alias };
        db.ShortUrls.Add(entry);

        try
        {
            await db.SaveChangesAsync();
            var customResult = BuildShortUrl(http, config, alias);
            return Results.Created($"/{alias}", new { shortUrl = customResult, code = alias });
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            return Results.Problem(
                title: "Alias conflict",
                detail: $"The alias '{alias}' is already in use.",
                statusCode: StatusCodes.Status409Conflict);
        }
    }

    // Auto-generate 6-char code with up to 5 collision retries
    const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    const int maxRetries = 5;

    for (int attempt = 1; attempt <= maxRetries; attempt++)
    {
        var code = RandomNumberGenerator.GetString(chars, 6);
        var entry = new ShortUrl { OriginalUrl = normalizedUrl, Code = code };
        db.ShortUrls.Add(entry);

        try
        {
            await db.SaveChangesAsync();
            var generatedResult = BuildShortUrl(http, config, code);
            return Results.Created($"/{code}", new { shortUrl = generatedResult, code });
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Detach the collided entity so the next iteration starts with a clean tracker
            db.Entry(entry).State = EntityState.Detached;
        }
    }

    return Results.Problem(
        title: "Short code generation failed",
        detail: "Could not generate a unique short code. Please try again.",
        statusCode: StatusCodes.Status503ServiceUnavailable);
});

// 2. Redirect and atomically increment click counter in a single round-trip
app.MapGet("/{code}", async (string code, AppDbContext db, CancellationToken ct) =>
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
        return Results.Problem(
            title: "Short URL not found",
            detail: $"No short URL exists for code '{code}'.",
            statusCode: StatusCodes.Status404NotFound);
    }

    return Results.Redirect(originalUrl);
});

// 3. View click statistics for a short URL
app.MapGet("/stats/{code}", async (string code, AppDbContext db) =>
{
    var stats = await db.ShortUrls
        .AsNoTracking()
        .Where(u => u.Code == code)
        .Select(u => new
        {
            u.Code,
            u.OriginalUrl,
            u.ClickCount,
            u.CreatedAtUtc,
            u.LastAccessedAtUtc
        })
        .FirstOrDefaultAsync();

    return stats is not null
        ? Results.Ok(stats)
        : Results.Problem(
            title: "Short URL not found",
            detail: $"No short URL exists for code '{code}'.",
            statusCode: StatusCodes.Status404NotFound);
});

app.Run();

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

public record ShortenRequest(string? Url, string? CustomAlias = null);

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