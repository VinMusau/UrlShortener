# UrlShortener

A lightweight URL shortener REST API built with **.NET 10 Minimal APIs**, **Entity Framework Core 10**, and **SQLite**.

It supports automatically generated 6-character short codes with collision retries, optional custom aliases, HTTP redirects, and atomic click analytics.

## Tech Stack

- **Runtime:** .NET 10 (`net10.0`)
- **Framework:** ASP.NET Core Minimal APIs
- **ORM:** Entity Framework Core 10 (`Microsoft.EntityFrameworkCore.Sqlite`)
- **Database:** SQLite (`shortener.db`)

## Prerequisites

Before running the application, ensure you have the following installed:

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- EF Core CLI tools (`dotnet-ef`)

Install the EF Core CLI tools globally:

```bash
dotnet tool install --global dotnet-ef
```

## Getting Started

### 1. Restore Dependencies

```bash
dotnet restore
```

### 2. Apply Database Migrations

```bash
dotnet ef database update
```

### 3. Run the Server

```bash
dotnet run
```

The API starts on the local port configured in `Properties/launchSettings.json` (`http://localhost:5130` for the `http` profile, or `https://localhost:7265` and `http://localhost:5130` for the `https` profile).

## API Endpoints

### 1. Create a Short URL

**Endpoint:** `POST /shorten`

Creates a shortened URL using an automatically generated code or a user-provided custom alias.

**Request Body (Auto-generated code):**

```json
{
  "url": "https://learn.microsoft.com/en-us/aspnet/core/"
}
```

**Request Body (Custom alias):**

```json
{
  "url": "https://dot.net",
  "customAlias": "dotnet-home"
}
```

**Custom Alias Rules:**

- Must contain between 3 and 20 characters.
- Only alphanumeric characters (`a-z`, `A-Z`, `0-9`), hyphens (`-`), and underscores (`_`) are allowed.
- Cannot collide with reserved routes (`shorten`, `stats`, `openapi`).
- Must be unique.

**Responses:**

| Status Code | Description |
|---|---|
| `201 Created` | Short URL successfully created. |
| `400 Bad Request` | Invalid URL format or invalid/reserved custom alias. |
| `409 Conflict` | Custom alias is already in use. |

**Example Response:**

```json
{
  "shortUrl": "http://localhost:5130/abc123",
  "code": "abc123"
}
```

### 2. Redirect to Original URL

**Endpoint:** `GET /{code}`

Redirects the user to the original URL associated with the provided short code.

**Behavior:**

- Returns `302 Found` and redirects to the original URL.
- Atomically increments `ClickCount`.
- Updates `LastAccessedAtUtc`.
- Returns `404 Not Found` if the short code does not exist.

### 3. View Link Statistics

**Endpoint:** `GET /stats/{code}`

Retrieves analytics for a shortened URL.

**Example Response (200 OK):**

```json
{
  "code": "dotnet-home",
  "originalUrl": "https://dot.net",
  "clickCount": 2,
  "createdAtUtc": "2026-12-03T09:00:00Z",
  "lastAccessedAtUtc": "2026-12-03T09:05:12Z"
}
```

**Response Fields:**

| Field | Description |
|---|---|
| `code` | The short code or custom alias. |
| `originalUrl` | The original destination URL. |
| `clickCount` | Total number of recorded redirects. |
| `createdAtUtc` | Date and time the short URL was created (UTC). |
| `lastAccessedAtUtc` | Date and time the URL was last accessed (UTC). |

## Project Structure

```text
UrlShortener/
├── Models/
│   ├── AppDbContext.cs      # EF Core DbContext and unique index configuration
│   └── ShortUrl.cs          # ShortUrl entity model
├── Migrations/              # EF Core database migrations
├── Properties/
│   └── launchSettings.json  # Local host/port profiles
├── Program.cs               # DI registration, Minimal API routes, and DTOs
├── UrlShortener.csproj      # Project file and pinned 10.0.* NuGet dependencies
└── shortener.db             # Local SQLite database (gitignored)
```

## Database

The application uses SQLite for persistent storage.

- Database file: `shortener.db`
- ORM: Entity Framework Core 10
- Schema management: EF Core Migrations
- Unique index configuration prevents duplicate short codes.

Run migrations whenever the database schema changes:

```bash
dotnet ef database update
```

## Features

- Automatic 6-character short code generation.
- Collision handling with retries.
- Custom URL aliases.
- URL validation.
- HTTP 302 redirects.
- Atomic click counting.
- Last-accessed timestamp tracking.
- URL statistics endpoint.
- SQLite persistence.

---

Built with **ASP.NET Core Minimal APIs**, **Entity Framework Core**, and **SQLite**.