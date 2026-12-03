using Microsoft.EntityFrameworkCore;

namespace UrlShortener.Models;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<ShortUrl> ShortUrls => Set<ShortUrl>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Enforce a unique index on the short code for fast lookups and collision safety
        modelBuilder.Entity<ShortUrl>()
            .HasIndex(u => u.Code)
            .IsUnique();
    }
}