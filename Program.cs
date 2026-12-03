using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using UrlShortener.Models;

var builder = WebApplication.CreateBuilder(args);

// Register EF Core with a local SQLite file
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlite("Data Source=shortener.db"));

var app = builder.Build();

// 1. Endpoint to shorten a URL
app.MapPost("/shorten", async (ShortenRequest request, AppDbContext db, HttpContext http) =>
{
    if (!Uri.TryCreate(request.Url, UriKind.Absolute, out _))
    {
        return Results.BadRequest(new { error = "Invalid URL format." });
    }

    // Generate a random 6-character alphanumeric code
    const string chars = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";
    var code = RandomNumberGenerator.GetString(chars, 6);

    var shortUrl = new ShortUrl
    {
        OriginalUrl = request.Url,
        Code = code
    };

    db.ShortUrls.Add(shortUrl);
    await db.SaveChangesAsync();

    var resultUrl = $"{http.Request.Scheme}://{http.Request.Host}/{code}";
    return Results.Created($"/{code}", new { shortUrl = resultUrl, code });
});

// 2. Endpoint to redirect to the original URL
app.MapGet("/{code}", async (string code, AppDbContext db) =>
{
    var entry = await db.ShortUrls
        .AsNoTracking()
        .FirstOrDefaultAsync(u => u.Code == code);

    return entry is not null
        ? Results.Redirect(entry.OriginalUrl)
        : Results.NotFound();
});

app.Run();

// Request DTO using a C# record
public record ShortenRequest(string Url);