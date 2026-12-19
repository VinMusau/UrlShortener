using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using UrlShortener.Models;

namespace UrlShortener.Tests;

public sealed class ShortenerAppFactory
    : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly int _permitLimit;
    private readonly string _dbPath = Path.Combine(
        Path.GetTempPath(),
        $"urlshortener-tests-{Guid.NewGuid():N}.db");

    public ShortenerAppFactory() : this(1000) { }

    private ShortenerAppFactory(int permitLimit)
    {
        _permitLimit = permitLimit;
    }

    internal static ShortenerAppFactory CreateWithPermitLimit(int permitLimit) => new(permitLimit);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = $"Data Source={_dbPath}",
                ["RateLimiting:PermitLimit"] = _permitLimit.ToString(),
                ["RateLimiting:WindowSeconds"] = "60"
            });
        });
    }

    public async Task InitializeAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        SqliteConnection.ClearAllPools();

        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }
}

public class ShortenerApiTests : IClassFixture<ShortenerAppFactory>
{
    private readonly ShortenerAppFactory _factory;
    private readonly HttpClient _client;

    public ShortenerApiTests(ShortenerAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });
    }

    [Fact]
    public async Task Health_ReturnsOkHealthy()
    {
        var response = await _client.GetAsync("/health");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", body);
    }

    [Fact]
    public async Task OpenApiDocument_InDevelopment_IncludesExpectedPaths()
    {
        var response = await _client.GetAsync("/openapi/v1.json");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var paths = doc.RootElement.GetProperty("paths");

        Assert.True(paths.TryGetProperty("/shorten", out _));
        Assert.True(paths.TryGetProperty("/{code}", out _));
        Assert.True(paths.TryGetProperty("/stats/{code}", out _));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-a-url")]
    [InlineData("javascript:alert(1)")]
    [InlineData("file:///etc/passwd")]
    [InlineData("ftp://example.com/resource")]
    public async Task Shorten_InvalidOrNonHttpUrl_ReturnsBadRequestProblem(string invalidUrl)
    {
        var response = await _client.PostAsJsonAsync("/shorten", new ShortenRequest(invalidUrl));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Shorten_OversizedUrl_ReturnsBadRequestProblem()
    {
        var oversizedUrl = "https://example.com/" + new string('a', 2040);
        var response = await _client.PostAsJsonAsync("/shorten", new ShortenRequest(oversizedUrl));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Shorten_ValidUrlWithWhitespace_TrimsAndGeneratesSixCharCode()
    {
        var response = await _client.PostAsJsonAsync("/shorten", new ShortenRequest("  https://dot.net/docs  "));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<ShortenResponse>();
        Assert.NotNull(payload);
        Assert.Equal(6, payload.Code.Length);
        Assert.EndsWith($"/{payload.Code}", payload.ShortUrl);

        var stats = await _client.GetFromJsonAsync<UrlStatsResponse>($"/stats/{payload.Code}");
        Assert.NotNull(stats);
        Assert.Equal("https://dot.net/docs", stats.OriginalUrl);
    }

    [Theory]
    [InlineData("ab")]
    [InlineData("this-alias-is-far-too-long")]
    [InlineData("bad/alias")]
    [InlineData("shorten")]
    [InlineData("SHORTEN")]
    [InlineData("stats")]
    [InlineData("openapi")]
    [InlineData("health")]
    [InlineData("HEALTH")]
    public async Task Shorten_InvalidOrReservedCustomAlias_ReturnsBadRequestProblem(string alias)
    {
        var response = await _client.PostAsJsonAsync("/shorten", new ShortenRequest("https://dot.net", alias));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Shorten_DuplicateCustomAlias_ReturnsConflictProblem()
    {
        var alias = $"dup-{Guid.NewGuid():N}"[..16];

        var first = await _client.PostAsJsonAsync("/shorten", new ShortenRequest("https://dot.net", alias));
        var second = await _client.PostAsJsonAsync("/shorten", new ShortenRequest("https://example.com", alias));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        Assert.Equal("application/problem+json", second.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Redirect_And_Stats_TracksConcurrentClicksAccurately()
    {
        var alias = $"conc-{Guid.NewGuid():N}"[..16];
        var createResponse = await _client.PostAsJsonAsync(
            "/shorten",
            new ShortenRequest("https://learn.microsoft.com/en-us/aspnet/core/", alias));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        const int concurrentClicks = 20;
        var tasks = Enumerable.Range(0, concurrentClicks)
            .Select(_ => _client.GetAsync($"/{alias}"));

        var responses = await Task.WhenAll(tasks);

        foreach (var response in responses)
        {
            Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
            Assert.Equal("https://learn.microsoft.com/en-us/aspnet/core/", response.Headers.Location?.ToString());
        }

        var stats = await _client.GetFromJsonAsync<UrlStatsResponse>($"/stats/{alias}");
        Assert.NotNull(stats);
        Assert.Equal(concurrentClicks, stats.ClickCount);
        Assert.NotNull(stats.LastAccessedAtUtc);
    }

    [Fact]
    public async Task Redirect_UnknownCode_ReturnsNotFoundProblem()
    {
        var response = await _client.GetAsync($"/missing-{Guid.NewGuid():N}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Shorten_PastExpiration_ReturnsBadRequestProblem()
    {
        var response = await _client.PostAsJsonAsync(
            "/shorten",
            new ShortenRequest("https://dot.net", ExpiresAtUtc: DateTime.UtcNow.AddMinutes(-5)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Redirect_ExpiredLink_ReturnsNotFound_WithoutIncrementingClicks()
    {
        var alias = $"exp-{Guid.NewGuid():N}"[..16];
        var futureExpiry = DateTime.UtcNow.AddHours(1);
        var createResponse = await _client.PostAsJsonAsync(
            "/shorten",
            new ShortenRequest("https://dot.net", alias, futureExpiry));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ShortUrls
                .Where(u => u.Code == alias)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.ExpiresAtUtc, DateTime.UtcNow.AddSeconds(-10)));
        }

        var redirectResponse = await _client.GetAsync($"/{alias}");
        Assert.Equal(HttpStatusCode.NotFound, redirectResponse.StatusCode);

        var stats = await _client.GetFromJsonAsync<UrlStatsResponse>($"/stats/{alias}");
        Assert.NotNull(stats);
        Assert.Equal(0, stats.ClickCount);
    }

    [Fact]
    public async Task Delete_RemovesLink_AndSubsequentRequestsReturnNotFound()
    {
        var alias = $"del-{Guid.NewGuid():N}"[..16];
        var createResponse = await _client.PostAsJsonAsync(
            "/shorten",
            new ShortenRequest("https://dot.net", alias));
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var deleteResponse = await _client.DeleteAsync($"/{alias}");
        Assert.Equal(HttpStatusCode.NoContent, deleteResponse.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/{alias}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.GetAsync($"/stats/{alias}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _client.DeleteAsync($"/{alias}")).StatusCode);
    }

    [Fact]
    public async Task Shorten_ExceedingRateLimit_Returns429Problem()
    {
        await using var limitedFactory = ShortenerAppFactory.CreateWithPermitLimit(2);
        await limitedFactory.InitializeAsync();
        using var client = limitedFactory.CreateClient();

        var first = await client.PostAsJsonAsync("/shorten", new ShortenRequest("https://dot.net"));
        var second = await client.PostAsJsonAsync("/shorten", new ShortenRequest("https://example.com"));
        var third = await client.PostAsJsonAsync("/shorten", new ShortenRequest("https://learn.microsoft.com"));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(HttpStatusCode.Created, second.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.Equal("application/problem+json", third.Content.Headers.ContentType?.MediaType);

        var problem = await third.Content.ReadFromJsonAsync<ProblemDetails>();
        Assert.NotNull(problem);
        Assert.Equal(429, problem.Status);
    }
}
