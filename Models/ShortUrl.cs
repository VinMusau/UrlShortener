using System.ComponentModel.DataAnnotations;

namespace UrlShortener.Models;

public class ShortUrl
{
    public int Id { get; set; }

    [MaxLength(2048)]
    public required string OriginalUrl { get; set; }

    [MaxLength(20)]
    public required string Code { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public int ClickCount { get; set; } = 0;
    public DateTime? LastAccessedAtUtc { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
}