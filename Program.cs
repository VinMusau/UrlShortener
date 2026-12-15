using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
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

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=shortener.db"));

var app = builder.Build();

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

// 2. Redirect and atomically increment click counter
app.MapGet("/{code}", async (string code, AppDbContext db) =>
{
    var originalUrl = await db.ShortUrls
        .Where(u => u.Code == code)
        .Select(u => u.OriginalUrl)
        .FirstOrDefaultAsync();

    if (originalUrl is null)
    {
        return Results.Problem(
            title: "Short URL not found",
            detail: $"No short URL exists for code '{code}'.",
            statusCode: StatusCodes.Status404NotFound);
    }

    // Single atomic UPDATE statement in SQLite (avoids lost updates under concurrent clicks)
    await db.ShortUrls
        .Where(u => u.Code == code)
        .ExecuteUpdateAsync(setters => setters
            .SetProperty(u => u.ClickCount, u => u.ClickCount + 1)
            .SetProperty(u => u.LastAccessedAtUtc, DateTime.UtcNow));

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