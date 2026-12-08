<h1 align="center">Jellyfin Book Reader Plugin</h1>

<p align="center">
A Jellyfin plugin that exposes a REST API for book reading apps - browse the library, download books, extract covers, and sync reading progress across devices.
</p>

<p align="center">
<img alt="Jellyfin 12.x" src="https://img.shields.io/badge/Jellyfin-12.x-00a4dc?style=flat-square&logo=jellyfin&logoColor=white"/>
<img alt=".NET 10" src="https://img.shields.io/badge/.NET-10.0-512bd4?style=flat-square&logo=dotnet&logoColor=white"/>
<img alt="License: GPLv3" src="https://img.shields.io/badge/License-GPLv3-blue?style=flat-square"/>
</p>

---

## Features

**Library Browsing** - List, search, filter, and sort your book collection. Filter by author, genre, format, reading status, or library. Paginated results with configurable page sizes.

**Book Downloads** - Stream or download full book files (EPUB, PDF, MOBI, AZW3, CBZ, CBR, FB2, TXT, DJVU) with proper MIME types and range request support for resumable downloads.

**Cover Extraction** - Automatic cover image serving with a fallback chain: Jellyfin image cache → EPUB internal extraction (supports all three OPF cover strategies) → first page of the book (CBZ, CBR, PDF). Responses include `Cache-Control` headers.

**Page Streaming** - Read a book page-by-page without downloading the whole file. Clients call `/manifest` once to learn the page count, then fetch individual pages. Supported for CBZ, CBR, PDF (see [Supported Formats](#supported-formats)) and EPUB, where each "page" is one spine item.

**Adaptive Page Cache** - Extracted pages are cached in memory for small books and on disk for large ones (threshold configurable). A background worker pre-extracts the first pages when a reading session starts and prefetches ahead after any cache miss, so normal forward reading never hits two cold reads in a row. Page responses carry an `X-Cache: HIT|MISS` header.

**Reading Progress Sync** - Three-tier progress model that works across all book formats:
- **Tier 1 (universal):** percentage, position (opaque CFI/offset token), isFinished
- **Tier 2 (page-based):** currentPage, totalPages
- **Tier 3 (chapter-based, EPUB/FB2):** chapterIndex, chapterTitle, pageInChapter, totalPagesInChapter

Includes offline sync support with conflict detection - if a client sends a stale `lastReadAt`, the server returns a `409 Conflict` with the current server state so the client can merge.

**Batch Progress Sync** - Bulk-update up to 100 books in a single request (`PUT /progress/batch`), ideal for offline-first clients reconnecting after being away.

**Reading Sessions** - Track active reading sessions with start/heartbeat/end lifecycle. Stale sessions are auto-closed by a scheduled task (configurable timeout, default 30 min).

**Reading Statistics** - Per-user stats including total reading time, session counts, books finished, daily averages, current/longest reading streaks, last-30-day breakdown, and per-book time tracking.

**Collection Stats** - Library-wide statistics: total books, total authors, format breakdown, total file size, and recently added books.

**Client Data Blobs** - A per-user, per-book opaque JSON blob for anything the server has no opinion about: bookmarks, highlights, quotes, client-side settings. Stored verbatim and never inspected, with the same `updatedAt` conflict detection as progress sync, plus a batch variant for offline catch-up.

---

## Installation

> **Requires Jellyfin 12.0 or newer.** Version `2.0.0.0` targets .NET 10 and will not load
> on 10.11.x. Those servers should stay on `1.2.0.1`, the last release of the 10.11 branch.

### From Plugin Repository (recommended)

1. In Jellyfin, go to **Dashboard → Plugins → Repositories**
2. Click the **+** button and add:
   - **Name:** `Book Reader`
   - **URL:** `https://raw.githubusercontent.com/codevardhan/jellyfin-plugin-bookreader/main/manifest.json`
3. Go to **Catalog**, find **Book Reader** under the General category, and click **Install**
4. **Restart Jellyfin**

### Manual Installation

1. Download the latest release `.zip` from the [Releases](https://github.com/codevardhan/jellyfin-plugin-bookreader/releases) page
2. Extract into your Jellyfin plugins directory:
   - **Linux:** `/var/lib/jellyfin/plugins/BookReader/`
   - **Docker:** Mount or copy into the container's plugin path
   - **Windows:** `%ProgramData%\Jellyfin\Server\plugins\BookReader\`
3. **Restart Jellyfin**

### Build from Source

```bash
git clone https://github.com/codevardhan/jellyfin-plugin-bookreader.git
cd jellyfin-plugin-bookreader
make package
# Output: jellyfin-book-reader.zip
```

Then follow the manual installation steps with the resulting zip.

---

## API Reference

All endpoints require authentication via Jellyfin's standard auth (`X-Emby-Token` header or API key).

Base path: `/api/BookReader`

### Library

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/books` | List books (supports `?search=`, `?author=`, `?genre=`, `?format=`, `?status=`, `?libraryId=`, `?sort=`, `?sortOrder=`, `?limit=`, `?offset=`) |
| `GET` | `/books/{id}` | Single book details with progress |
| `GET` | `/authors` | All authors with book counts |
| `GET` | `/stats` | Collection-level statistics |

### File Serving

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/books/{id}/file` | Download the book file (supports range requests) |
| `GET` | `/books/{id}/cover` | Cover image (Jellyfin cache → EPUB extraction) |

### Reading Progress

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/books/{id}/progress` | Get progress for a book |
| `PUT` | `/books/{id}/progress` | Create/update progress (conflict detection via `lastReadAt`) |
| `DELETE` | `/books/{id}/progress` | Clear progress (mark unread) |
| `PUT` | `/progress/batch` | Bulk sync up to 100 books |

### Reading Sessions

| Method | Endpoint | Description |
|--------|----------|-------------|
| `POST` | `/sessions/start` | Begin a session (auto-closes previous for same book) |
| `POST` | `/sessions/heartbeat` | Keep-alive ping |
| `POST` | `/sessions/end` | End session with optional pages/percentage stats |
| `GET` | `/sessions/stats` | Reading statistics (admin can query `?userId=`) |

### Page Streaming

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/books/{id}/manifest` | Page count and whether the format is streamable |
| `GET` | `/books/{id}/pages/{pageNumber}` | A single page by **zero-based** index |

`/manifest` always returns `200` for a book that exists, with `isStreamable: false` and
`totalPages: 0` for download-only formats. `/pages/{n}` returns the page bytes with the
page's own content type — an image for comics and scanned PDFs, HTML for text EPUB spine
items — and sets `X-Cache: HIT|MISS`. It returns `422` if the format cannot be streamed at
all, and `404` if the format is streamable but that particular page carries no content
(for example a text page in an otherwise scanned PDF).

### Client Data

| Method | Endpoint | Description |
|--------|----------|-------------|
| `GET` | `/books/{id}/client-data` | Get this user's blob for a book (`404` if never set) |
| `PUT` | `/books/{id}/client-data` | Create/update the blob (conflict detection via `updatedAt`) |
| `DELETE` | `/books/{id}/client-data` | Delete the blob |
| `PUT` | `/client-data/batch` | Bulk sync up to 100 books |

The blob is stored exactly as sent and never parsed by the server. A single blob is capped
at 256 KB, and a batch request body at 32 MB.

---

## Configuration

After installation, configuration is available at **Dashboard → Plugins → Book Reader**:

| Setting | Default | Description |
|---------|---------|-------------|
| Stale Session Timeout Minutes | 30 | Minutes before an idle session is auto-closed |
| Default Page Size | 20 | Books returned per page when `limit` is not specified |
| Max Page Size | 100 | Maximum allowed value for the `limit` parameter |
| Large Book Threshold Mb | 50 | Books at or above this size, in MB, use the disk page cache instead of memory. A 300-page scanned comic at ~3 MB/page would otherwise sit in RAM |
| Warm-Up Initial Pages | 10 | Pages pre-extracted in the background when a reading session starts |
| Warm-Up Prefetch Window | 5 | Pages queued for prefetch after a cache miss |
| Warm-Up Channel Capacity | 20 | Maximum queued warm-up requests before the oldest are dropped |

---

## Supported Formats

Every format below can be listed, downloaded, and tracked for progress. Page streaming and
cover extraction are only available where marked.

| Format | Extension | MIME Type | Page streaming | Cover extraction |
|--------|-----------|-----------|----------------|------------------|
| EPUB | `.epub` | `application/epub+zip` | Yes — one spine item per page | Yes — from the OPF |
| PDF | `.pdf` | `application/pdf` | Partial — see below | Yes — first page image |
| CBZ | `.cbz` | `application/x-cbz` | Yes | Yes — first page |
| CBR | `.cbr` | `application/x-cbr` | Yes | Yes — first page |
| MOBI | `.mobi` | `application/x-mobipocket-ebook` | No — download only | Jellyfin cache only |
| AZW3 | `.azw3` | `application/x-mobi8-ebook` | No — download only | Jellyfin cache only |
| AZW | `.azw` | `application/x-mobipocket-ebook` | No — download only | Jellyfin cache only |
| FB2 | `.fb2` | `application/x-fictionbook+xml` | No — download only | Jellyfin cache only |
| TXT | `.txt` | `text/plain` | No — download only | Jellyfin cache only |
| DJVU | `.djvu` | `image/vnd.djvu` | No — download only | Jellyfin cache only |

### The PDF caveat

PDF page streaming extracts the images **already embedded** in a page; it does not
rasterise. That means **scanned books and comics stream perfectly, but born-digital text
PDFs carry no page image and are effectively download-only.** `/manifest` still reports
such a book as streamable with its real page count — it is a real book that happens to have
no page images — and `/pages/{n}` returns `404` for each page with nothing to extract.

Rasterising would mean shipping per-architecture PDFium native binaries, which is tens of
megabytes per platform and a hard crash on any host not covered. The current PDF reader is
pure managed code with no native dependencies.

---

## Library Structure

This plugin uses Jellyfin's standard book library. The recommended folder structure is:

```
Books/
├── Author Name/
│   ├── Book Title/
│   │   └── book.epub
│   └── Another Book/
│       └── book.pdf
└── Another Author/
    └── Their Book/
        └── book.mobi
```

The plugin extracts author names from the parent folder (Jellyfin's recommended convention), falling back to the Studios metadata field.

---

## Development

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) — the exact version is
  pinned in `global.json`
- A running Jellyfin 12.x server (for integration testing)

### Build & Test

```bash
# Build
make build

# Run unit tests
dotnet test JellyfinBookReader.Tests/

# Build + deploy to local Jellyfin (requires sudo)
make deploy

# Quick smoke test against running server
make smoke

# Package for distribution
make package
```

### Project Structure

```
├── Api/                    # REST controller
├── Configuration/          # Plugin settings
├── Data/                   # SQLite repositories (WAL mode)
├── Dto/                    # Request/response models
├── Services/               # Business logic
├── Tasks/                  # Scheduled tasks
├── Utils/                  # Helpers
├── JellyfinBookReader.Tests/  # xUnit test suite
├── build.yaml              # JPRM metadata
├── manifest.json           # Plugin repository manifest
└── Makefile                # Build automation
```

---

## License

This plugin is licensed under the [GNU General Public License v3.0](LICENSE), as required by the Jellyfin plugin ecosystem.