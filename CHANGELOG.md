# Changelog – cachly SDK (dotnet)

**Language:** C# / .NET  
**Package:** `Cachly.SDK` on **NuGet**

> Full cross-SDK release notes: [../CHANGELOG.md](../CHANGELOG.md)

---

## [0.2.0] – 2026-04-07

### Added

- **`MSetAsync(IEnumerable<MSetItem> items)`** – bulk set with per-key TTL via Redis pipeline
- **`MGetAsync(IEnumerable<string> keys)`** – bulk get in one round-trip; returns `IList<object?>` (null on miss)
- **`LockAsync(string key, LockOptions options)`** – distributed lock (SET NX PX + Lua release)
  - Returns `LockHandle?`; `null` when retries exhausted
  - `LockHandle.ReleaseAsync()` for early, token-fenced unlock
  - Auto-expires after TTL to prevent deadlocks
- **`StreamSetAsync(string key, IAsyncEnumerable<string> chunks, StreamSetOptions? options = null)`** – cache token stream via RPUSH
- **`StreamGetAsync(string key)`** – returns `IAsyncEnumerable<string>`; empty sequence on miss

### Fixed

- `Known limitations` section updated – bulk ops now implemented

---

## [0.1.0-beta.1] – 2026-04-07

Initial beta release.

### Added

- `SetAsync(key, value, ttl?)` – store a value with optional TTL
- `GetAsync(key)` – retrieve a value by key
- `DeleteAsync(key)` – remove a key
- `ClearAsync(namespace?)` – flush namespace or entire cache
- **Semantic cache:** `Semantic.SetAsync(...)`, `Semantic.GetAsync(...)`, `Semantic.ClearAsync()`
- Namespace support via `WithNamespace(ns)`
- API-key-based authentication
- TLS by default, EU data residency (German servers)

### Known limitations

- ~~Bulk operations (`MSetAsync` / `MGetAsync`) not yet implemented~~ ✅ resolved in v0.2.0
- Pub/Sub not yet supported

---

## [Unreleased]

See [../CHANGELOG.md](../CHANGELOG.md) for upcoming features.

