using System;
using System.Buffers;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JetBrains.CachingProxy;

/// <summary>
/// Brings bodies stored before the <see cref="ContentStore"/> existed into it: once per process start, after
/// <see cref="CachingProxyConfig.ContentStoreConfig.MigrationDelay"/>, every unshared cache file of at least
/// <see cref="ContentStore.MinSizeBytes"/> is hashed and either becomes the store's copy of its digest or is
/// replaced by a link to the copy already there. Without it a cache would only converge as entries were
/// refetched, and the busiest duplicates - the ones worth the most - are exactly the ones that never are.
/// <para>It runs while the proxy serves, and on a host volume possibly while another instance does too (a
/// rolling deploy on ECS), so it never trusts what it saw before hashing: a file is only swapped for a link
/// if its size, write time and metadata are unchanged right before, and an entry whose metadata changed by the
/// time the swap landed is deleted, since the body under it might be the older one. That costs one refetch,
/// against serving a body with another version's validators.</para>
/// </summary>
public sealed class ContentStoreMigration(
  TimeProvider timeProvider,
  CachingProxyConfig config,
  ContentStore store,
  CachingProxyMetrics metrics,
  ILogger<ContentStoreMigration> logger) : BackgroundService
{
  private const int BufferSize = 1 << 20;

  private readonly Counter<long> myHashedBytesCounter = metrics.Meter.CreateCounter<long>(
    "local_cache_dedup_migration_hashed_bytes", "bytes", "Bytes read by the content store migration to hash stored bodies");

  public readonly record struct Summary(int Stored, int Reused, int Unshared, int Changed, long HashedBytes);

  /// <summary>Called after the last check and before the share. Public for tests, which land a concurrent store here.</summary>
  public Action<string>? BeforeShare { get; init; }

  /// <summary>Called after the metadata check and before the digest is recorded. Public for tests, like <see cref="BeforeShare"/>.</summary>
  public Action<string>? BeforeRecord { get; init; }

  /// <summary><see cref="HardLink.GetIdentity"/>. Public for tests, which take it away.</summary>
  public Func<string, string?> GetIdentity { get; init; } = HardLink.GetIdentity;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (!store.IsEnabled || !config.ContentStore.MigrateExisting)
      return;

    try
    {
      if (config.ContentStore.MigrationDelay > TimeSpan.Zero)
        await Task.Delay(config.ContentStore.MigrationDelay, timeProvider, stoppingToken);

      // Synchronous file I/O for its whole length, like the cleanup walk: a dedicated thread, not a pool one.
      await Task.Factory.StartNew(() => MigrateAll(stoppingToken), stoppingToken,
        TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }
    catch (OperationCanceledException) { }
    catch (Exception e)
    {
      logger.LogError(e, "Content store migration failed");
    }
  }

  /// <summary>One pass over the cache. Public for tests; the service runs it once per start.</summary>
  public Summary MigrateAll(CancellationToken cancellationToken)
  {
    var localCachePath = config.LocalCachePath;
    var storePrefix = ContentStore.GetRootPrefix(localCachePath);
    var throttle = new Throttle(config.ContentStore.MigrationBytesPerSecond);
    var stopwatch = Stopwatch.StartNew();
    int stored = 0, reused = 0, unshared = 0, changed = 0;
    long hashedBytes = 0;

    logger.LogInformation("Content store migration started");
    foreach (var path in Directory.EnumerateFiles(localCachePath, "*", SearchOption.AllDirectories))
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (path.StartsWith(storePrefix, StringComparison.Ordinal) || !IsCacheFile(path))
        continue;

      try
      {
        switch (MigrateOne(path, throttle, ref hashedBytes, cancellationToken))
        {
          case Outcome.Stored: stored++; break;
          case Outcome.Reused: reused++; break;
          case Outcome.Unshared: unshared++; break;
          case Outcome.Changed: changed++; break;
        }
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException)
      {
        // Most often the file went away under us: cleanup, a revalidation, a 404. Its next store shares it.
        logger.LogDebug(e, "Content store migration skipped {Path}", path);
      }
    }

    logger.LogInformation(
      "Content store migration completed in {Duration:F0}s: {Stored} bodies stored, {Reused} replaced by links to an existing copy, {Unshared} left unshared, {Changed} changed under the migration; {HashedBytes} bytes hashed",
      stopwatch.Elapsed.TotalSeconds, stored, reused, unshared, changed, hashedBytes);
    return new Summary(stored, reused, unshared, changed, hashedBytes);
  }

  private enum Outcome
  {
    NotEligible,
    Stored,
    Reused,
    Unshared,
    Changed,
  }

  private Outcome MigrateOne(string path, Throttle throttle, ref long hashedBytes, CancellationToken cancellationToken)
  {
    var info = new FileInfo(path);
    if (!info.Exists || !store.ShouldShare(info.Length))
      return Outcome.NotEligible;

    var metadataPath = CacheFileProvider.GetMetadataPath(path);
    if (ReadText(metadataPath) is not { } metadataText ||
        CacheEntryMetadata.TryParse(metadataText) is not { } metadata ||
        metadata.Sha256 != null ||
        // Served under the file's own write time (see CachingProxy.ServeFileAsync), so never shared.
        metadata.RewrittenETag != null)
      return Outcome.NotEligible;

    var length = info.Length;
    var lastWrite = info.LastWriteTimeUtc;
    var lastAccess = info.LastAccessTimeUtc;

    // Hashed and shared through a name of our own rather than the path, which a store can rename another body
    // onto at any moment: sharing the path would hand the store whatever body is there by then, under the digest
    // of the one we read, and every URL that later reuses that digest would serve it. A store only ever renames a
    // whole new file into place, never writes into one, so the bytes behind our name stay the ones we hashed.
    // Without file identities a store landing as the digest is recorded would go unnoticed (see the check after
    // the write), so leave the entry as it is; its next store shares it.
    if (GetIdentity(path) == null)
      return Outcome.NotEligible;

    var snapshotPath = path + ".tmp." + Guid.NewGuid();
    if (HardLink.TryCreate(path, snapshotPath, out _) != HardLink.Result.Created)
      return Outcome.NotEligible;

    var aliasPath = path + ".tmp." + Guid.NewGuid();
    try
    {
      var digest = Hash(snapshotPath, throttle, cancellationToken);
      hashedBytes += length;
      myHashedBytesCounter.Add(length);

      // Our read is not a client's: put the last-access time back, or this pass would make every idle body
      // look freshly used to cleanup.
      try
      {
        File.SetLastAccessTimeUtc(snapshotPath, lastAccess);
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException)
      {
        logger.LogDebug(e, "Could not restore the last-access time of {Path}", path);
      }

      if (!Unchanged())
        return Outcome.Changed;

      BeforeShare?.Invoke(path);

      Outcome outcome;
      // The file the entry's name should end up on, for the check after the digest is recorded.
      string? recorded = null;
      switch (store.Share(snapshotPath, digest, length, aliasPath, lastAccess, ContentStore.ShareSource.Migration))
      {
        case ContentStore.ShareOutcome.Stored:
          // The cache file itself is now the store's copy, unless a store replaced it meanwhile, which also
          // replaced the metadata checked below.
          recorded = GetIdentity(snapshotPath);
          outcome = Outcome.Stored;
          break;

        case ContentStore.ShareOutcome.Reused:
          if (!Unchanged())
            return Outcome.Changed;

          recorded = GetIdentity(aliasPath);
          File.Move(aliasPath, path, overwrite: true);

          // Changed between the check and the rename: the body just replaced may have been the newer one,
          // so drop the entry rather than leave it under metadata that might not describe it.
          if (ReadText(metadataPath) != metadataText)
          {
            File.Delete(path);
            File.Delete(metadataPath);
            return Outcome.Changed;
          }

          outcome = Outcome.Reused;
          break;

        default:
          return Outcome.Unshared;
      }

      // Recorded only if nothing rewrote the metadata meanwhile; if something did, the file is still linked
      // and the next pass simply hashes it again.
      if (ReadText(metadataPath) != metadataText)
        return outcome;

      BeforeRecord?.Invoke(path);
      CacheFileProvider.WriteMetadataAsync(path, (metadata with { Sha256 = digest }).Format()).GetAwaiter().GetResult();

      // A store that landed between that check and this write has had its head replaced by ours, over a body that
      // is not the one we hashed. Drop the entry rather than leave it under a head that does not describe it.
      if (recorded == null || GetIdentity(path) != recorded)
      {
        File.Delete(path);
        File.Delete(metadataPath);
        return Outcome.Changed;
      }
      return outcome;
    }
    finally
    {
      if (File.Exists(aliasPath))
        File.Delete(aliasPath);
      if (File.Exists(snapshotPath))
        File.Delete(snapshotPath);
    }

    bool Unchanged()
    {
      var current = new FileInfo(path);
      return current.Exists && current.Length == length && current.LastWriteTimeUtc == lastWrite &&
             ReadText(metadataPath) == metadataText;
    }
  }

  // A cache file is named by the 64 hex digits of its key (see CacheFileProvider.ManglePath), with an
  // extension and encoding suffix after them. That leaves out in-flight temp files, metadata companions and
  // whatever else shares the directory (the Data Protection key ring, for one).
  private static bool IsCacheFile(string path)
  {
    var name = Path.GetFileName(path.AsSpan());
    return name.Length >= 64 && ContentStore.IsDigest(name[..64].ToString()) &&
           !CacheFileProvider.IsMetadata(path) && !name.Contains(".tmp.", StringComparison.Ordinal);
  }

  private static string? ReadText(string path)
  {
    try
    {
      return File.ReadAllText(path);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      return null;
    }
  }

  private static string Hash(string path, Throttle throttle, CancellationToken cancellationToken)
  {
    using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
    // FileShare.Delete so that on Windows a concurrent rename or delete of the entry is not blocked by us.
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
      FileShare.ReadWrite | FileShare.Delete, BufferSize, FileOptions.SequentialScan);
    var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
    try
    {
      int read;
      while ((read = stream.Read(buffer, 0, BufferSize)) > 0)
      {
        hash.AppendData(buffer, 0, read);
        throttle.Consume(read, cancellationToken);
      }
    }
    finally
    {
      ArrayPool<byte>.Shared.Return(buffer);
    }

    return Convert.ToHexStringLower(hash.GetHashAndReset());
  }

  // Holds the average read rate of the whole pass to a budget, sleeping whenever it runs ahead.
  private sealed class Throttle(long bytesPerSecond)
  {
    private readonly Stopwatch myStopwatch = Stopwatch.StartNew();
    private long myBytes;

    public void Consume(int bytes, CancellationToken cancellationToken)
    {
      if (bytesPerSecond <= 0)
      {
        cancellationToken.ThrowIfCancellationRequested();
        return;
      }

      myBytes += bytes;
      var ahead = TimeSpan.FromSeconds((double)myBytes / bytesPerSecond) - myStopwatch.Elapsed;
      if (ahead > TimeSpan.Zero)
        cancellationToken.WaitHandle.WaitOne(ahead);
      cancellationToken.ThrowIfCancellationRequested();
    }
  }
}
