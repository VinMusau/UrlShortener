namespace UrlShortener.Models;

public class ShortUrl
{
    public int Id { get; set; }
    public required string OriginalUrl { get; set; }
    public required string Code { get; set; }
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}