---

### `AGENTS.md`

```markdown
# AGENTS.md

Instructions and conventions for AI coding agents working in the `UrlShortener` repository.

## Project Overview

- **Language & Framework:** C# / .NET 10 (`net10.0`) using ASP.NET Core Minimal APIs.
- **Database:** SQLite (`shortener.db`) via Entity Framework Core (`10.0.*`).
- **Architecture:** Single-project Minimal API without MVC controllers. Route handlers and request/response `record` DTOs live in `Program.cs`, while EF Core entities and `AppDbContext` live in `Models/`.

## Build, Run, and Database Commands

- **Build:** `dotnet build`
- **Run (dev):** `dotnet run`
- **Clean artifacts:** `dotnet clean`
- **Add migration:** `dotnet ef migrations add <MigrationName>`
- **Apply migrations:** `dotnet ef database update`

*(Ensure `~/.dotnet/tools` is on `PATH` before invoking `dotnet ef`.)*

## Coding & Dependency Rules

1. **Pin NuGet versions to .NET 10:** When adding `Microsoft.EntityFrameworkCore.*` or `Microsoft.AspNetCore.*` packages, always specify `--version "10.0.*"` so NuGet does not pull `11.0.0+` packages incompatible with `net10.0`.
2. **Atomic updates over read-modify-write:** Keep click counters and high-frequency metric mutations using EF Core `ExecuteUpdateAsync` rather than loading entities into the change tracker.
3. **Database constraint handling:** Rely on the unique index on `ShortUrl.Code` (`IX_ShortUrls_Code`) and catch `DbUpdateException` (`SqliteException.SqliteExtendedErrorCode == 2067`) for collisions rather than doing check-then-insert queries. Detach collided entities (`EntityState.Detached`) before retrying.
4. **Route collisions:** Any new top-level static route segment added to `Program.cs` must also be added to `reservedPaths` so users cannot register a `customAlias` that shadows an API endpoint.
5. **Top-level statements:** Keep type declarations (`record`, helper classes) at the bottom of `Program.cs` below `app.Run()`, or extract them into `Models/` / `Dtos/`.
6. **Generated files:** Never commit `bin/`, `obj/`, or `*.db*` SQLite files.