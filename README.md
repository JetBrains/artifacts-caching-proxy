# A caching proxy for immutable artifacts

[![JetBrains team project](http://jb.gg/badges/team.svg)](https://confluence.jetbrains.com/display/ALL/JetBrains+on+GitHub) [![Build Status](https://github.com/JetBrains/artifacts-caching-proxy/actions/workflows/dotnet.yml/badge.svg)](https://github.com/JetBrains/artifacts-caching-proxy/actions)

## Building

This is a standard .NET Core project. 

- Install [.NET Core SDK](https://www.microsoft.com/net)
- Open .sln in your favourite IDE or run `dotnet build`

We recommend [JetBrains Rider](https://www.jetbrains.com/rider)

## Running

```
dotnet run --project CachingProxy/CachingProxy.csproj -- LocalCachePath=/tmp Prefixes:0:Prefix=/plugins.gradle.org/m2 Prefixes:1:Prefix=/repo1.maven.org/maven2
```

Then try `curl -v http://127.0.0.1:5000/plugins.gradle.org/m2/de/undercouch/gradle-download-task/3.4.2/gradle-download-task-3.4.2.pom`

## Prefixes

`Prefixes:N:Prefix` is `/<path>`, served from `https://<path>/`, or `/<alias>=<upstream>` to serve another upstream
(`https://` is implied unless the upstream names its scheme).

A prefix may be a template with whole-segment `{name}` placeholders, as in an ASP.NET route:
`/github.com/{owner}/{repo}/releases/download` serves every repository's release assets, each from its own upstream
URL. The alias and the upstream must name the same placeholders, and none may be in the upstream host. A value
must be one path segment of `A-Z a-z 0-9 . _ ~ -` and not `.` or `..`; anything else is a 400. A literal prefix
inside a template's space wins over it.

A template gets the `UpstreamAuth` credential whose `UrlPrefixes` cover its literal head, the part before the first
placeholder, and is gated like any credentialed prefix. It serves whatever that credential can read under the
head, so keep the head as narrow as the credential's intended reach (`github.com/JetBrains/{repo}`, not
`github.com/{owner}/{repo}`). A request that resolves into another entry's scope is a 400. A template takes no
`DefaultNamespace` and no profile that rewrites URLs.
## Content store (disk mode)

In disk mode, a body reached under several URLs is stored once. One archive mirrored on two hosts, or one jar in a
dozen Maven repositories, keeps a single copy at `cas/<aa>/<bb>/<sha256>` under `LocalCachePath`, and each URL's
cache file is a hard link to it. A cache hit reads the URL's own file, as without the store.

| Setting | Default | |
|---|---|---|
| `ContentStore:Enabled` | `true` | Also needs a volume that can hard-link; a startup probe turns the store off otherwise. |
| `ContentStore:MinSizeBytes` | `65536` | Smaller bodies stay unshared. `0` shares every non-empty body. |
| `ContentStore:MigrateExisting` | `true` | Once per start, hash and share bodies stored before the store. |
| `ContentStore:MigrationDelay` | `00:10:00` | Wait before migrating, so a rolling deploy finishes first. |
| `ContentStore:MigrationBytesPerSecond` | `67108864` | Read budget of the migration; `0` is unlimited. |

Metrics: `local_cache_dedup_enabled`, `local_cache_dedup_saved_bytes` (measured by cleanup),
`local_cache_dedup_shares_total{outcome,source}`, `local_cache_dedup_reused_bytes_total` and
`local_cache_dedup_migration_hashed_bytes_total`. With the store on, `local_cache_size_bytes` counts a shared body once.
