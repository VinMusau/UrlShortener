using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using UrlShortener.Models;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=shortener.db"));

var app = builder.Build();

var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "shorten", "stats" };
var aliasPattern = new Regex("^[a-zA-Z0-9_-]{3,20}$", RegexOptions.Compiled);

// 1. Create short URL (supports optional custom alias + collision retries)
app.MapPost("/shorten", async (ShortenRequest request, AppDbContext db, HttpContext http) =>
{
    if (!Uri.TryCreate(request.Url, UriKind.Absolute, out _))
        return Results.BadRequest(new { error = "Invalid URL format." });

    // Handle optional custom alias
    if (!string.IsNullOrWhiteSpace(request.CustomAlias))
    {
        var alias = request.CustomAlias.Trim();

        if (!aliasPattern.IsMatch(alias) || reservedPaths.Contains(alias))
            return Results.BadRequest(new { error = "Alias must be 3-20 alphanumeric/hyphen/underscore characters and not a reserved route." });

        var entry = new ShortUrl { OriginalUrl = request.Url, Code = alias };
        db.ShortUrls.Add(entry);

        try
        {
            await db.SaveChangesAsync();
            var customResult = $"{http.Request.Scheme}://{http.Request.Host}/{alias}";
            return Results.Created($"/{alias}", new { shortUrl = customResult, code = alias });
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            return Results.Conflict(new { error = $"The alias '{alias}' is already in use." });
        }
    }

    // Auto-generate 6-char code with up to 5 collision retries
    const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    const int maxRetries = 5;

    for (int attempt = 1; attempt <= maxRetries; attempt++)
    {
        var code = RandomNumberGenerator.GetString(chars, 6);
        var entry = new ShortUrl { OriginalUrl = request.Url, Code = code };
        db.ShortUrls.Add(entry);

        try
        {
            await db.SaveChangesAsync();
            var generatedResult = $"{http.Request.Scheme}://{http.Request.Host}/{code}";
            return Results.Created($"/{code}", new { shortUrl = generatedResult, code });
        }
        catch (DbUpdateException ex) when (IsUniqueConstraintViolation(ex))
        {
            // Detach the collided entity so the next iteration starts with a clean tracker
            db.Entry(entry).State = EntityState.Detached;
        }
    }

    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
});

// 2. Redirect and atomically increment click counter
app.MapGet("/{code}", async (string code, AppDbContext db) =>
{
    var originalUrl = await db.ShortUrls
        .Where(u => u.Code == code)
        .Select(u => u.OriginalUrl)
        .FirstOrDefaultAsync();

    if (originalUrl is null)
        return Results.NotFound();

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

    return stats is not null ? Results.Ok(stats) : Results.NotFound();
});

app.Run();

static bool IsUniqueConstraintViolation(DbUpdateException ex) =>
    ex.InnerException is SqliteException { SqliteExtendedErrorCode: 2067 }; // SQLITE_CONSTRAINT_UNIQUE

public record ShortenRequest(string Url, string? CustomAlias = null);