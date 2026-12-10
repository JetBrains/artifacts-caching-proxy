using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using OpenTelemetry.Metrics;
using Xunit;
using Xunit.Abstractions;

namespace JetBrains.CachingProxy.Tests;

/// <summary>
/// The content store: links on a real volume of each OS the tests run on, the proxy's store path sharing bodies
/// across URLs, the migration of bodies stored before it, and cleanup counting a shared body once.
/// </summary>
public class ContentStoreTest(ITestOutputHelper output, UpstreamTestServer upstreamServer)
  : IClassFixture<UpstreamTestServer>, IAsyncLifetime
{
  private readonly List<string> myTempDirectories = [];
  private readonly List<IHost> myHosts = [];

  [Fact]
  public void Probe_Enables_The_Store_And_Leaves_Nothing_Behind()
  {
    var store = NewStore(NewConfig());

    Assert.True(store.IsEnabled);
    Assert.True(Directory.Exists(store.Root));
    Assert.Empty(Directory.EnumerateFileSystemEntries(store.Root));
  }

  [Fact]
  public void A_Disabled_Store_Shares_Nothing()
  {
    var config = NewConfig(enabled: false);
    var store = NewStore(config);
    var file = WriteFile(config, "body.bin", 100);

    Assert.False(store.IsEnabled);
    Assert.False(store.ShouldShare(1L << 30));
    Assert.Equal(ContentStore.ShareOutcome.Unshared,
      store.Share(file, Sha256(File.ReadAllBytes(file)), 100, file + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    Assert.False(Directory.Exists(store.Root) && Directory.EnumerateFileSystemEntries(store.Root).Any());
  }

  [Fact]
  public void An_Empty_Body_Is_Never_Shared()
  {
    var store = NewStore(NewConfig(minSizeBytes: 0));

    Assert.Equal(1, store.MinSizeBytes);
    Assert.False(store.ShouldShare(0));
    Assert.True(store.ShouldShare(1));
  }

  [Fact]
  public void A_New_Body_Is_Stored_And_The_Next_Copy_Reuses_It()
  {
    var config = NewConfig();
    var store = NewStore(config);
    var first = WriteFile(config, "first.bin", 1000);
    var second = WriteFile(config, "second.bin", 1000);
    var digest = Sha256(File.ReadAllBytes(first));
    var blob = ContentStore.GetBlobPath(config.LocalCachePath, digest);

    Assert.Equal(ContentStore.ShareOutcome.Stored,
      store.Share(first, digest, 1000, first + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    Assert.True(AreLinked(first, blob));
    Assert.False(File.Exists(first + ".alias"));

    var alias = second + ".alias";
    Assert.Equal(ContentStore.ShareOutcome.Reused,
      store.Share(second, digest, 1000, alias, DateTime.UtcNow, ContentStore.ShareSource.Store));
    Assert.True(AreLinked(alias, blob));
    // The caller's own copy is untouched: renaming the alias over the cache file and deleting it is the caller's.
    Assert.False(AreLinked(second, blob));
  }

  [Fact]
  public void A_Damaged_Store_Copy_Is_Not_Spread()
  {
    var config = NewConfig();
    var store = NewStore(config);
    var file = WriteFile(config, "body.bin", 1000);
    var digest = Sha256(File.ReadAllBytes(file));
    var blob = ContentStore.GetBlobPath(config.LocalCachePath, digest);
    Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
    File.WriteAllBytes(blob, new byte[10]);

    var alias = file + ".alias";
    Assert.Equal(ContentStore.ShareOutcome.Unshared, store.Share(file, digest, 1000, alias, DateTime.UtcNow, ContentStore.ShareSource.Store));
    Assert.False(File.Exists(alias));
    Assert.Equal(10, new FileInfo(blob).Length);
  }

  [Fact]
  public async Task Two_Urls_With_The_Same_Body_Share_One_Copy()
  {
    var config = NewConfig();
    var server = await StartProxyAsync(config);

    // Two upstream URLs that serve the same bytes, so two cache keys for one body.
    await AssertBody(server, "/dedup/name with spaces.jar", "zzz.jar", CachingProxyStatus.MISS);
    var digest = Sha256("zzz.jar"u8.ToArray());
    var blob = ContentStore.GetBlobPath(config.LocalCachePath, digest);
    // The copy has not been read in days; the URL stored next is being read right now.
    File.SetLastAccessTimeUtc(blob, DateTime.UtcNow - TimeSpan.FromDays(6));
    var beforeSecond = DateTime.UtcNow - TimeSpan.FromMinutes(1);
    await AssertBody(server, "/dedup/name+with+plus.jar", "zzz.jar", CachingProxyStatus.MISS);
    Assert.True(File.GetLastAccessTimeUtc(blob) > beforeSecond);

    var entries = CacheEntries(config);
    Assert.Equal(2, entries.Count);
    Assert.All(entries, entry =>
    {
      Assert.True(AreLinked(entry, blob));
      Assert.Equal(digest, ReadMetadata(entry).Sha256);
    });
    // One copy in the store, and no temp file or alias left over anywhere.
    Assert.Equal(new[] { blob }, StoreFiles(config));
    Assert.DoesNotContain(Directory.EnumerateFiles(config.LocalCachePath, "*", SearchOption.AllDirectories),
      static f => f.Contains(".tmp.", StringComparison.Ordinal));

    await AssertBody(server, "/dedup/name with spaces.jar", "zzz.jar", CachingProxyStatus.HIT);
    await AssertBody(server, "/dedup/name+with+plus.jar", "zzz.jar", CachingProxyStatus.HIT);
  }

  [Fact]
  public async Task A_Body_Below_The_Threshold_Stays_Unshared()
  {
    var config = NewConfig(minSizeBytes: 1024);
    var server = await StartProxyAsync(config);

    await AssertBody(server, "/dedup/name with spaces.jar", "zzz.jar", CachingProxyStatus.MISS);

    Assert.Empty(StoreFiles(config));
    Assert.Null(ReadMetadata(Assert.Single(CacheEntries(config))).Sha256);
  }

  [Fact]
  public async Task A_Disabled_Store_Leaves_The_Proxy_As_It_Was()
  {
    var config = NewConfig(enabled: false);
    var server = await StartProxyAsync(config);

    await AssertBody(server, "/dedup/name with spaces.jar", "zzz.jar", CachingProxyStatus.MISS);
    await AssertBody(server, "/dedup/name+with+plus.jar", "zzz.jar", CachingProxyStatus.MISS);

    Assert.Empty(StoreFiles(config));
    var entries = CacheEntries(config);
    Assert.Equal(2, entries.Count);
    Assert.False(AreLinked(entries[0], entries[1]));
  }

  [Fact]
  public void Migration_Shares_Bodies_Stored_Before_The_Store()
  {
    var config = NewConfig(minSizeBytes: 64);
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(500);
    var storedAt = DateTime.UtcNow - TimeSpan.FromDays(1);
    var first = StoreEntry(config, "first", body, new CacheEntryMetadata(storedAt, "application/java-archive"));
    var second = StoreEntry(config, "second", body, new CacheEntryMetadata(storedAt, "application/octet-stream"));
    var rewritten = StoreEntry(config, "rewritten", body, new CacheEntryMetadata(storedAt, RewrittenETag: "\"rw-1\""));
    var small = StoreEntry(config, "small", body[..10], new CacheEntryMetadata(storedAt));
    var lastAccess = DateTime.UtcNow - TimeSpan.FromDays(3);
    File.SetLastAccessTimeUtc(first, lastAccess);
    File.SetLastAccessTimeUtc(second, lastAccess);

    var migration = NewMigration(config, store);
    var summary = migration.MigrateAll(CancellationToken.None);

    Assert.Equal(new ContentStoreMigration.Summary(Stored: 1, Reused: 1, Unshared: 0, Changed: 0, HashedBytes: 1000), summary);

    // Hashing is not a client's read. Not asserted on macOS, where an indexer reads newly written files on its
    // own and moves the time regardless (the same reason the cleanup tests that set it are unreliable there).
    if (!OperatingSystem.IsMacOS())
      Assert.InRange(File.GetLastAccessTimeUtc(first), lastAccess - TimeSpan.FromSeconds(1), lastAccess + TimeSpan.FromSeconds(1));

    var blob = ContentStore.GetBlobPath(config.LocalCachePath, Sha256(body));
    Assert.True(AreLinked(first, blob));
    Assert.True(AreLinked(second, blob));
    // Each URL keeps its own head; only the digest is added.
    Assert.Equal(new CacheEntryMetadata(storedAt, "application/java-archive", Sha256: Sha256(body)), ReadMetadata(first));
    Assert.Equal(new CacheEntryMetadata(storedAt, "application/octet-stream", Sha256: Sha256(body)), ReadMetadata(second));
    Assert.False(AreLinked(rewritten, blob));
    Assert.Null(ReadMetadata(rewritten).Sha256);
    Assert.Null(ReadMetadata(small).Sha256);

    // A second pass finds nothing left to do, and reads nothing to find that out.
    Assert.Equal(default(ContentStoreMigration.Summary), migration.MigrateAll(CancellationToken.None));
  }

  [Theory]
  [InlineData(1)] // the first entry recorded, stored as the copy of its digest
  [InlineData(2)] // its twin, replaced by a link to that copy
  public void Migration_Drops_An_Entry_Whose_Store_Landed_Before_The_Digest_Was_Recorded(int landOnRecord)
  {
    // The digest is recorded after a check that the metadata is still the one read, by a rename that cannot be
    // conditional on it. A store landing in between has its head replaced by the migration's, over a body the
    // migration never hashed: the entry has to go, or that body is served under the validators of the old one.
    var config = NewConfig(minSizeBytes: 64);
    var store = NewStore(config);
    var oldBody = RandomNumberGenerator.GetBytes(500);
    var newBody = RandomNumberGenerator.GetBytes(500);
    var storedAt = DateTime.UtcNow - TimeSpan.FromDays(1);
    var first = StoreEntry(config, "first", oldBody, new CacheEntryMetadata(storedAt, "application/java-archive"));
    var second = StoreEntry(config, "second", oldBody, new CacheEntryMetadata(storedAt, "application/java-archive"));
    var newMetadata = new CacheEntryMetadata(storedAt + TimeSpan.FromHours(1), "application/java-archive");

    string? landed = null;
    var records = 0;
    var migration = new ContentStoreMigration(new FakeTimeProvider(DateTimeOffset.UtcNow), config, store, NewMetrics(config),
      NullLogger<ContentStoreMigration>.Instance)
    {
      BeforeRecord = path =>
      {
        if (++records != landOnRecord)
          return;
        landed = path;
        LandAStore(path, newBody, newMetadata);
      },
    };
    var summary = migration.MigrateAll(CancellationToken.None);

    Assert.NotNull(landed);
    Assert.Equal(1, summary.Changed);
    Assert.False(File.Exists(landed));
    Assert.False(File.Exists(CacheFileProvider.GetMetadataPath(landed)));

    var kept = landed == first ? second : first;
    Assert.Equal(oldBody, File.ReadAllBytes(kept));
    Assert.Equal(Sha256(oldBody), ReadMetadata(kept).Sha256);
    Assert.Equal(oldBody, File.ReadAllBytes(ContentStore.GetBlobPath(config.LocalCachePath, Sha256(oldBody))));
  }

  [Fact]
  public void Migration_Leaves_Entries_Alone_Where_File_Identities_Cannot_Be_Read()
  {
    // The check after the digest is recorded compares file identities; without them it would pass whatever landed.
    var config = NewConfig(minSizeBytes: 64);
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(500);
    var metadata = new CacheEntryMetadata(DateTime.UtcNow - TimeSpan.FromDays(1), "application/java-archive");
    var entry = StoreEntry(config, "entry", body, metadata);

    var migration = new ContentStoreMigration(new FakeTimeProvider(DateTimeOffset.UtcNow), config, store, NewMetrics(config),
      NullLogger<ContentStoreMigration>.Instance)
    {
      GetIdentity = _ => null,
    };

    Assert.Equal(default(ContentStoreMigration.Summary), migration.MigrateAll(CancellationToken.None));
    Assert.Equal(body, File.ReadAllBytes(entry));
    Assert.Equal(metadata, ReadMetadata(entry));
  }

  // What CachingProxy.DownloadToDiskAsync does: the old head goes, a whole new file is renamed into place, then its
  // own head is written.
  private static void LandAStore(string path, byte[] body, CacheEntryMetadata metadata)
  {
    var tempPath = path + ".tmp.test";
    File.WriteAllBytes(tempPath, body);
    File.Delete(CacheFileProvider.GetMetadataPath(path));
    File.Move(tempPath, path, overwrite: true);
    File.WriteAllText(CacheFileProvider.GetMetadataPath(path), metadata.Format());
  }

  [Fact]
  public void Migration_Never_Stores_A_Body_That_Replaced_The_One_It_Hashed()
  {
    // A store can rename a newer body onto the entry after the migration's last check. Sharing the path then would
    // put that body in the store under the digest of the one hashed, and every URL reusing the digest would serve it.
    var config = NewConfig(minSizeBytes: 64);
    var store = NewStore(config);
    var oldBody = RandomNumberGenerator.GetBytes(500);
    var newBody = RandomNumberGenerator.GetBytes(500);
    var storedAt = DateTime.UtcNow - TimeSpan.FromDays(1);
    var entry = StoreEntry(config, "entry", oldBody, new CacheEntryMetadata(storedAt, "application/java-archive"));
    var newMetadata = new CacheEntryMetadata(storedAt + TimeSpan.FromHours(1), "application/java-archive");

    var migration = new ContentStoreMigration(new FakeTimeProvider(DateTimeOffset.UtcNow), config, store, NewMetrics(config),
      NullLogger<ContentStoreMigration>.Instance)
    {
      BeforeShare = path => LandAStore(path, newBody, newMetadata),
    };
    migration.MigrateAll(CancellationToken.None);

    var blob = ContentStore.GetBlobPath(config.LocalCachePath, Sha256(oldBody));
    Assert.Equal(oldBody, File.ReadAllBytes(blob));
    Assert.False(File.Exists(ContentStore.GetBlobPath(config.LocalCachePath, Sha256(newBody))));
    Assert.Equal(newBody, File.ReadAllBytes(entry));
    Assert.Equal(newMetadata, ReadMetadata(entry));
    Assert.Empty(Directory.EnumerateFiles(config.LocalCachePath, "*.tmp.*", SearchOption.AllDirectories));
  }

  [Fact]
  public void Migration_Keeps_The_Newer_Last_Access_Of_Two_Twins()
  {
    var config = NewConfig();
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(500);
    var storedAt = DateTime.UtcNow - TimeSpan.FromDays(10);
    var recent = StoreEntry(config, "recent", body, new CacheEntryMetadata(storedAt));
    var idle = StoreEntry(config, "idle", body, new CacheEntryMetadata(storedAt));
    var recentAccess = DateTime.UtcNow - TimeSpan.FromHours(1);
    File.SetLastAccessTimeUtc(recent, recentAccess);
    File.SetLastAccessTimeUtc(idle, DateTime.UtcNow - TimeSpan.FromDays(6.9));

    var summary = NewMigration(config, store).MigrateAll(CancellationToken.None);

    Assert.Equal(1, summary.Stored);
    Assert.Equal(1, summary.Reused);
    // Whichever twin the walk met first became the copy, the two names now share one last-access time, and it
    // must be the recent one: the idle twin's would have cleanup evict a URL read an hour ago. Not asserted on
    // macOS, where an indexer reading newly written files moves the time on its own.
    if (!OperatingSystem.IsMacOS())
    {
      Assert.InRange(File.GetLastAccessTimeUtc(recent), recentAccess - TimeSpan.FromSeconds(1), recentAccess + TimeSpan.FromSeconds(1));
      Assert.InRange(File.GetLastAccessTimeUtc(idle), recentAccess - TimeSpan.FromSeconds(1), recentAccess + TimeSpan.FromSeconds(1));
    }
    Assert.True(AreLinked(recent, idle));
  }

  [Fact]
  public void A_Store_Copy_Is_Unreferenced_Once_Its_Last_Url_Is_Gone()
  {
    var config = NewConfig();
    var store = NewStore(config);
    var file = WriteFile(config, "body.bin", 1000);
    var digest = Sha256(File.ReadAllBytes(file));
    var blob = ContentStore.GetBlobPath(config.LocalCachePath, digest);
    Assert.Equal(ContentStore.ShareOutcome.Stored, store.Share(file, digest, 1000, file + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));

    // Reads the platform's link count: statx on Linux, stat on macOS, GetFileInformationByHandle on Windows.
    Assert.False(ContentStore.IsUnreferenced(blob));
    File.Delete(file);
    Assert.True(ContentStore.IsUnreferenced(blob));
    // Only a copy named by its digest counts, so nothing else under the store can be mistaken for one.
    var other = Path.Combine(store.Root, "not-a-digest");
    File.WriteAllBytes(other, [1]);
    Assert.False(ContentStore.IsUnreferenced(other));
  }

  [Fact]
  public void Migration_Skips_Files_That_Are_Not_Cache_Entries()
  {
    var config = NewConfig(minSizeBytes: 1);
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(100);
    var entry = StoreEntry(config, "entry", body, new CacheEntryMetadata(DateTime.UtcNow));
    // An in-flight download, and something else living in the cache directory.
    File.WriteAllBytes(entry + ".tmp." + Guid.NewGuid(), body);
    File.WriteAllText(CacheFileProvider.GetMetadataPath(entry + ".tmp.x"), new CacheEntryMetadata(DateTime.UtcNow).Format());
    var keyRing = Path.Combine(config.LocalCachePath, ".dataprotection-keys", "key-1.xml");
    Directory.CreateDirectory(Path.GetDirectoryName(keyRing)!);
    File.WriteAllBytes(keyRing, body);

    var summary = NewMigration(config, store).MigrateAll(CancellationToken.None);

    Assert.Equal(1, summary.Stored);
    Assert.Equal(100, summary.HashedBytes);
    Assert.Equal(new[] { ContentStore.GetBlobPath(config.LocalCachePath, Sha256(body)) }, StoreFiles(config));
  }

  [Fact]
  public async Task Cleanup_Counts_A_Shared_Body_Once()
  {
    var config = NewConfig(cleanupInterval: "* * * * *");
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(1000);
    var digest = Sha256(body);
    var now = DateTime.UtcNow;
    var first = StoreEntry(config, "first", body, new CacheEntryMetadata(now, Sha256: digest));
    var second = StoreEntry(config, "second", body, new CacheEntryMetadata(now, Sha256: digest));
    Assert.Equal(ContentStore.ShareOutcome.Stored, store.Share(first, digest, 1000, first + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    Assert.Equal(ContentStore.ShareOutcome.Reused, store.Share(second, digest, 1000, second + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    File.Move(second + ".alias", second, overwrite: true);
    var metadataBytes = new FileInfo(CacheFileProvider.GetMetadataPath(first)).Length +
                        new FileInfo(CacheFileProvider.GetMetadataPath(second)).Length;

    var measured = await MeasureAfterCleanupAsync(config);

    Assert.Equal(1000 + metadataBytes, measured["local_cache_size_bytes"]);
    // Entries and their metadata; the store's own name is not an entry.
    Assert.Equal(4, measured["local_cache_files"]);
    Assert.Equal(1000, measured["local_cache_dedup_saved_bytes"]);
  }

  [Fact]
  public async Task Cleanup_Counts_Links_Whatever_Their_Metadata_Says()
  {
    var config = NewConfig(cleanupInterval: "* * * * *");
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(1000);
    var digest = Sha256(body);
    // Linked, but with metadata that does not record the digest yet: what a walk sees of the bodies a migration
    // shares while it runs, which writes the digest only after the link. The savings must not wait for it.
    var entries = new[] { "first", "second", "third" }
      .Select(key => StoreEntry(config, key, body, new CacheEntryMetadata(DateTime.UtcNow)))
      .ToArray();
    Assert.Equal(ContentStore.ShareOutcome.Stored, store.Share(entries[0], digest, 1000, entries[0] + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    foreach (var entry in entries.Skip(1))
    {
      Assert.Equal(ContentStore.ShareOutcome.Reused, store.Share(entry, digest, 1000, entry + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
      File.Move(entry + ".alias", entry, overwrite: true);
    }
    var metadataBytes = entries.Sum(static e => new FileInfo(CacheFileProvider.GetMetadataPath(e)).Length);

    var measured = await MeasureAfterCleanupAsync(config);

    // Three URLs on one body: two bodies saved, one held.
    Assert.Equal(1000 + metadataBytes, measured["local_cache_size_bytes"]);
    Assert.Equal(2000, measured["local_cache_dedup_saved_bytes"]);
  }

  [Fact]
  public async Task A_Store_Copy_Outlives_The_Retention_Of_One_Of_Its_Urls()
  {
    var config = NewConfig(cleanupInterval: "* * * * *");
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(1000);
    var digest = Sha256(body);
    var now = DateTime.UtcNow;
    var expiring = StoreEntry(config, "expiring", body,
      new CacheEntryMetadata(now - TimeSpan.FromDays(5), Retention: RetentionPolicy.ThreeDays, Sha256: digest));
    var kept = StoreEntry(config, "kept", body, new CacheEntryMetadata(now - TimeSpan.FromDays(5), Sha256: digest));
    Assert.Equal(ContentStore.ShareOutcome.Stored, store.Share(expiring, digest, 1000, expiring + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    Assert.Equal(ContentStore.ShareOutcome.Reused, store.Share(kept, digest, 1000, kept + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    File.Move(kept + ".alias", kept, overwrite: true);
    // Written long ago, which is what lets retention look at the metadata at all; the names share it.
    File.SetLastWriteTimeUtc(kept, now - TimeSpan.FromDays(30));

    // The orphaned metadata may only go on the pass after its entry: within one pass it is exempt while the
    // entry is still there, whichever of the two the walk visits first.
    var measured = await MeasureAfterCleanupAsync(config,
      until: () => !File.Exists(expiring) && !File.Exists(CacheFileProvider.GetMetadataPath(expiring)));

    Assert.False(File.Exists(expiring));
    var blob = ContentStore.GetBlobPath(config.LocalCachePath, digest);
    Assert.True(AreLinked(kept, blob));
    Assert.Equal(1000 + new FileInfo(CacheFileProvider.GetMetadataPath(kept)).Length, measured["local_cache_size_bytes"]);
    Assert.Equal(0, measured["local_cache_dedup_saved_bytes"]);
  }

  [Fact]
  public async Task A_Store_Copy_Goes_With_The_Retention_Of_Its_Last_Url()
  {
    var config = NewConfig(cleanupInterval: "* * * * *");
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(1000);
    var digest = Sha256(body);
    var now = DateTime.UtcNow;
    var expiring = StoreEntry(config, "expiring", body,
      new CacheEntryMetadata(now - TimeSpan.FromDays(5), Retention: RetentionPolicy.ThreeDays, Sha256: digest));
    Assert.Equal(ContentStore.ShareOutcome.Stored, store.Share(expiring, digest, 1000, expiring + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    File.SetLastWriteTimeUtc(expiring, now - TimeSpan.FromDays(30));
    var blob = ContentStore.GetBlobPath(config.LocalCachePath, digest);

    // Read just now, so idleness alone would keep the copy for a whole CleanupPeriod after its URL is gone. The
    // copies are walked after the cache files, so the run that removes the URL removes the copy too, and what it
    // reports is what is left: at most the orphaned metadata, which goes on the run after its entry.
    var measured = await MeasureAfterCleanupAsync(config);

    Assert.False(File.Exists(expiring));
    Assert.False(File.Exists(blob));
    Assert.Equal(LengthIfAny(CacheFileProvider.GetMetadataPath(expiring)), measured["local_cache_size_bytes"]);
    Assert.Equal(0, measured["local_cache_dedup_saved_bytes"]);
  }

  [Fact]
  public async Task A_Url_Removed_By_Retention_Is_Not_Counted_As_Saved_In_The_Same_Run()
  {
    var config = NewConfig(cleanupInterval: "* * * * *");
    var store = NewStore(config);
    var body = RandomNumberGenerator.GetBytes(1000);
    var digest = Sha256(body);
    var now = DateTime.UtcNow;
    var expiring = StoreEntry(config, "expiring", body,
      new CacheEntryMetadata(now - TimeSpan.FromDays(5), Retention: RetentionPolicy.ThreeDays, Sha256: digest));
    var kept = new[] { "kept-1", "kept-2" }
      .Select(key => StoreEntry(config, key, body, new CacheEntryMetadata(now - TimeSpan.FromDays(5), Sha256: digest)))
      .ToArray();
    Assert.Equal(ContentStore.ShareOutcome.Stored, store.Share(expiring, digest, 1000, expiring + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
    foreach (var entry in kept)
    {
      Assert.Equal(ContentStore.ShareOutcome.Reused, store.Share(entry, digest, 1000, entry + ".alias", DateTime.UtcNow, ContentStore.ShareSource.Store));
      File.Move(entry + ".alias", entry, overwrite: true);
    }
    File.SetLastWriteTimeUtc(expiring, now - TimeSpan.FromDays(30));

    // One run, whichever order it meets the copy and the expiring URL in: the copy's count is read after the URL
    // is gone, so it names the two URLs that stay and saves one body, not two.
    var measured = await MeasureAfterCleanupAsync(config);

    Assert.False(File.Exists(expiring));
    var keptMetadata = kept.Sum(static e => new FileInfo(CacheFileProvider.GetMetadataPath(e)).Length);
    Assert.Equal(1000 + keptMetadata + LengthIfAny(CacheFileProvider.GetMetadataPath(expiring)), measured["local_cache_size_bytes"]);
    Assert.Equal(1000, measured["local_cache_dedup_saved_bytes"]);
  }

  private static long LengthIfAny(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

  // The instruments the store and the migration declare, as the README documents them for Prometheus.
  private static readonly (string Instrument, string? Unit, string Exposed)[] ourDedupInstruments =
  [
    ("local_cache_dedup_enabled", "", "local_cache_dedup_enabled"),
    ("local_cache_dedup_shares", null, "local_cache_dedup_shares_total"),
    ("local_cache_dedup_reused_bytes", "bytes", "local_cache_dedup_reused_bytes_total"),
    ("local_cache_dedup_migration_hashed_bytes", "bytes", "local_cache_dedup_migration_hashed_bytes_total"),
  ];

  [Fact]
  public void Instruments_Are_Declared_With_The_Units_The_Exposition_Assumes()
  {
    var config = NewConfig();
    var metrics = NewMetrics(config);
    var declared = new List<(string, string?)>();
    using var listener = new MeterListener
    {
      InstrumentPublished = (instrument, _) =>
      {
        if (ReferenceEquals(instrument.Meter, metrics.Meter) && instrument.Name.StartsWith("local_cache_dedup", StringComparison.Ordinal))
          declared.Add((instrument.Name, string.IsNullOrEmpty(instrument.Unit) ? null : instrument.Unit));
      }
    };
    listener.Start();

    var store = new ContentStore(config, metrics, NullLogger<ContentStore>.Instance);
    _ = new ContentStoreMigration(new FakeTimeProvider(), config, store, metrics, NullLogger<ContentStoreMigration>.Instance);

    Assert.Equal(
      ourDedupInstruments.Select(static i => (i.Instrument, string.IsNullOrEmpty(i.Unit) ? null : i.Unit)).Order(),
      declared.Order());
  }

  [Fact]
  public async Task Instruments_Are_Exposed_Under_The_Documented_Names()
  {
    // A meter only this test uses, so the scrape holds nothing else (see CacheDiskMetricsTest).
    const string probeMeterName = $"{nameof(ContentStoreTest)}.NameProbe";
    using var probe = new Meter(probeMeterName);
    var counters = new List<Counter<long>>();
    foreach (var (instrument, unit, _) in ourDedupInstruments)
    {
      if (instrument == "local_cache_dedup_enabled")
        probe.CreateObservableGauge(instrument, static () => 1, unit);
      else
        counters.Add(probe.CreateCounter<long>(instrument, unit));
    }

    var host = await new HostBuilder()
      .ConfigureWebHost(webHost => webHost
        .UseTestServer()
        .ConfigureServices(services => services
          .AddOpenTelemetry()
          .WithMetrics(builder => builder.AddMeter(probeMeterName)
            .AddPrometheusExporter(static options => options.TargetInfoEnabled = false)))
        .Configure(app => app.UseOpenTelemetryPrometheusScrapingEndpoint()))
      .StartAsync();
    myHosts.Add(host);
    // A counter is only exposed once it has a measurement, and one taken before the exporter subscribed is lost.
    foreach (var counter in counters)
      counter.Add(1);

    var exposition = await host.GetTestClient().GetStringAsync("/metrics");
    output.WriteLine(exposition);
    var exposed = exposition.Split('\n')
      .Select(static l => l.Trim())
      .Where(static l => l.Length > 0 && l[0] != '#')
      .Select(static l => l.Split('{', ' ')[0])
      .Distinct()
      .Order(StringComparer.Ordinal);

    Assert.Equal(ourDedupInstruments.Select(static i => i.Exposed).Order(StringComparer.Ordinal), exposed);
  }

  // Runs the cleanup loop until its first walk has measured the cache (and until the condition holds), then
  // reads the footprint gauges.
  private async Task<Dictionary<string, long>> MeasureAfterCleanupAsync(CachingProxyConfig config, Func<bool>? until = null)
  {
    var timeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
    var metrics = NewMetrics(config);
    using var cleanup = new CleanupService(timeProvider, config, metrics, NullLogger<CleanupService>.Instance);
    await cleanup.StartAsync(CancellationToken.None);
    try
    {
      for (var attempt = 0; attempt < 10; attempt++)
      {
        timeProvider.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < 20; i++) await Task.Delay(10);
        var measured = Measure(metrics);
        if (measured.ContainsKey("local_cache_size_bytes") && (until == null || until()))
          return measured;
      }
      throw new TimeoutException("The cleanup walk never ran");
    }
    finally
    {
      await cleanup.StopAsync(CancellationToken.None);
    }
  }

  private Dictionary<string, long> Measure(CachingProxyMetrics metrics)
  {
    var measured = new Dictionary<string, long>();
    using var listener = new MeterListener
    {
      InstrumentPublished = (instrument, l) =>
      {
        if (ReferenceEquals(instrument.Meter, metrics.Meter)) l.EnableMeasurementEvents(instrument);
      }
    };
    listener.SetMeasurementEventCallback<long>((instrument, value, _, _) => measured[instrument.Name] = value);
    listener.SetMeasurementEventCallback<int>((instrument, value, _, _) => measured[instrument.Name] = value);
    listener.Start();
    listener.RecordObservableInstruments();
    foreach (var (name, value) in measured.OrderBy(static p => p.Key, StringComparer.Ordinal))
      output.WriteLine($"{name} {value}");
    return measured;
  }

  private async Task<TestServer> StartProxyAsync(CachingProxyConfig settings)
  {
    var config = new CachingProxyConfig
    {
      LocalCachePath = settings.LocalCachePath,
      ContentStore = settings.ContentStore,
      Prefixes = [$"/dedup={upstreamServer.Url}"],
      MinimumFreeDiskSpaceMb = 2,
    };
    var host = new HostBuilder()
      .ConfigureWebHost(webHostBuilder => webHostBuilder
        .UseTestServer()
        .ConfigureAppConfiguration(cfg => cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config))))
        .ConfigureOurServices()
        .ConfigureServices(services => services
          .AddSingleton(config)
          .Replace(ServiceDescriptor.Singleton<TimeProvider>(new FakeTimeProvider(DateTimeOffset.UtcNow))))
        .Configure((context, builder) => builder.ConfigureOurApp(context.Configuration)))
      .Build();
    myHosts.Add(host);
    await host.StartAsync();
    return host.GetTestServer();
  }

  private async Task AssertBody(TestServer server, string url, string expected, CachingProxyStatus status)
  {
    using var response = await server.CreateRequest(url).GetAsync();
    var body = await response.Content.ReadAsStringAsync();
    output.WriteLine($"GET {url}: {(int)response.StatusCode} {body}");
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(expected, body);
    Assert.Equal(status.ToString(), response.Headers.GetValues(CachingProxyConstants.StatusHeader).Single());
  }

  private CachingProxyConfig NewConfig(bool enabled = true, long minSizeBytes = 1, string? cleanupInterval = null)
  {
    var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(path);
    myTempDirectories.Add(path);
    return new CachingProxyConfig
    {
      LocalCachePath = path,
      CleanupInterval = cleanupInterval,
      CleanupPeriod = TimeSpan.FromDays(7),
      ContentStore = new CachingProxyConfig.ContentStoreConfig
      {
        Enabled = enabled,
        MinSizeBytes = minSizeBytes,
        // Tests drive the migration themselves.
        MigrateExisting = false,
        MigrationBytesPerSecond = 0,
      },
    };
  }

  private static CachingProxyMetrics NewMetrics(CachingProxyConfig config) => new ServiceCollection()
    .AddMetrics()
    .AddSingleton(config)
    .AddSingleton<CachingProxyMetrics>()
    .BuildServiceProvider()
    .GetRequiredService<CachingProxyMetrics>();

  private static ContentStore NewStore(CachingProxyConfig config) =>
    new(config, NewMetrics(config), NullLogger<ContentStore>.Instance);

  private static ContentStoreMigration NewMigration(CachingProxyConfig config, ContentStore store) =>
    new(new FakeTimeProvider(DateTimeOffset.UtcNow), config, store, NewMetrics(config), NullLogger<ContentStoreMigration>.Instance);

  private static string WriteFile(CachingProxyConfig config, string name, int length)
  {
    var path = Path.Combine(config.LocalCachePath, name);
    File.WriteAllBytes(path, RandomNumberGenerator.GetBytes(length));
    return path;
  }

  // A cache entry where the proxy would put one for the given key, with its metadata.
  private static string StoreEntry(CachingProxyConfig config, string key, byte[] body, CacheEntryMetadata metadata)
  {
    var hash = Sha256(Encoding.UTF8.GetBytes(key));
    var path = Path.Combine(config.LocalCachePath, hash[..2], hash[2..4], hash + ".jar");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    File.WriteAllBytes(path, body);
    File.WriteAllText(CacheFileProvider.GetMetadataPath(path), metadata.Format());
    return path;
  }

  private static CacheEntryMetadata ReadMetadata(string entry) =>
    CacheEntryMetadata.TryParse(File.ReadAllText(CacheFileProvider.GetMetadataPath(entry)))!;

  private static List<string> CacheEntries(CachingProxyConfig config) =>
    Directory.EnumerateFiles(config.LocalCachePath, "*", SearchOption.AllDirectories)
      .Where(f => !f.StartsWith(ContentStore.GetRootPrefix(config.LocalCachePath), StringComparison.Ordinal) &&
                  !CacheFileProvider.IsMetadata(f) && !f.Contains(".dataprotection-keys"))
      .Order(StringComparer.Ordinal)
      .ToList();

  private static List<string> StoreFiles(CachingProxyConfig config) =>
    Directory.Exists(ContentStore.GetRoot(config.LocalCachePath))
      ? Directory.EnumerateFiles(ContentStore.GetRoot(config.LocalCachePath), "*", SearchOption.AllDirectories).ToList()
      : [];

  /// <summary>
  /// Whether two names are links to one file. There is no portable call that says so, so write through one
  /// name and read through the other, then put the byte back.
  /// </summary>
  private static bool AreLinked(string a, string b)
  {
    var original = File.ReadAllBytes(a);
    if (original.Length == 0 || !File.Exists(b) || new FileInfo(b).Length != original.Length)
      return false;

    // b must show a's byte before the write and the flipped one after it: an unrelated file of random bytes shows
    // the flipped value by chance one time in 256, but never both, since nothing wrote to it.
    var before = File.ReadAllBytes(b)[0];
    WriteFirstByte(a, (byte)~original[0]);
    var seen = File.ReadAllBytes(b)[0];
    WriteFirstByte(a, original[0]);
    return before == original[0] && seen == (byte)~original[0];

    static void WriteFirstByte(string path, byte value)
    {
      using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
      stream.WriteByte(value);
    }
  }

  private static string Sha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

  public Task InitializeAsync() => Task.CompletedTask;

  public async Task DisposeAsync()
  {
    foreach (var host in myHosts)
      await host.StopAsync();
    foreach (var path in myTempDirectories)
    {
      try { Directory.Delete(path, recursive: true); }
      catch (IOException) { }
    }
  }
}
