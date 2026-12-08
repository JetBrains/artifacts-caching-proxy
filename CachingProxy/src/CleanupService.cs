using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cronos;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace JetBrains.CachingProxy;

[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global")]
public class CleanupService(TimeProvider timeProvider, CachingProxyConfig config, CachingProxyMetrics metrics, ILogger<CleanupService> logger) : BackgroundService
{
  private readonly Counter<long> myFilesDeletedCounter = metrics.Meter.CreateCounter<long>(
    "file_cleanup_deleted_files_total", "files", "Total number of files deleted by cleanup");

  private readonly Counter<long> myBytesDeletedCounter = metrics.Meter.CreateCounter<long>(
    "file_cleanup_deleted_bytes_total", "bytes", "Total bytes deleted by cleanup");

  private readonly Histogram<double> myRunDurationHistogram = metrics.Meter.CreateHistogram<double>(
    "file_cleanup_run_duration_seconds", "s", "Duration of a cleanup run in seconds");

  // What the cache itself holds, as opposed to what is free on its volume
  // (local_cache_disk_free_bytes). Both are needed on a shared host path: only the pair distinguishes
  // "the cache filled the disk" from "something else on the node did", and they imply different fixes.
  //
  // Measured from the enumeration below instead of a walk of its own, so it costs nothing and cannot
  // disagree with what cleanup saw. That ties its freshness to CleanupInterval - hourly in production -
  // which suits a number that only moves at cache scale.
  //
  // With the content store on, the bytes are what is physically held: a body linked under several URLs, and
  // under its digest in cas/, counts once. The files are cache entries and their metadata, without the
  // store's own names.
  private long myCacheBytes = -1;
  private long myCacheFiles = -1;
  private long myDedupSavedBytes = long.MinValue;

  protected override async Task ExecuteAsync(CancellationToken stoppingToken)
  {
    if (config.CleanupInterval is not { Length: > 0 } cleanupInterval)
    {
      logger.LogInformation("File cleanup interval is not configured.");
      return;
    }

    try
    {
      var cron = CronExpression.Parse(cleanupInterval, CronFormat.Standard);

      // Registered here rather than in a field initializer, which cannot reference the `this` the callbacks
      // read through. So the two instruments appear once the loop starts, not at construction - immaterial,
      // since they measure nothing until the first walk either way.
      metrics.Meter.CreateObservableGauge("local_cache_size_bytes",
        () => ObserveMeasured(Volatile.Read(ref myCacheBytes)),
        "bytes", "Bytes held by the local cache as of the last cleanup run");

      metrics.Meter.CreateObservableGauge("local_cache_files",
        () => ObserveMeasured(Volatile.Read(ref myCacheFiles)),
        "files", "Files held by the local cache as of the last cleanup run");

      // What the cache would hold without the content store, less what it does. A store copy all of whose
      // URLs are gone and that cleanup failed to delete counts against it, so a small negative value is possible.
      metrics.Meter.CreateObservableGauge("local_cache_dedup_saved_bytes",
        () => config.ContentStore.Enabled ? ObserveMeasured(Volatile.Read(ref myDedupSavedBytes), allowNegative: true) : [],
        "bytes", "Bytes the content store saves, as of the last cleanup run");

      while (!stoppingToken.IsCancellationRequested)
      {
        var from = timeProvider.GetUtcNow();
        if (cron.GetNextOccurrence(from, TimeZoneInfo.Utc) is not { } to)
        {
          logger.LogWarning("Cron expression {Cron} has no future occurrences; stopping cleanup loop.", cron);
          return;
        }
        await Task.Delay(to - from, timeProvider, stoppingToken);
        // The walk is synchronous file I/O for its whole length: a dedicated thread, not a pool one.
        await Task.Factory.StartNew(() => CleanupOnce(stoppingToken), stoppingToken,
          TaskCreationOptions.LongRunning, TaskScheduler.Default);
      }
    }
    catch (OperationCanceledException) { }
    catch (Exception e)
    {
      logger.LogError(e, "Unexpected error occurred while cleaning up.");
    }
  }

  /// <summary>
  /// Publishes a footprint field only once a cleanup run has filled it in. Nothing rather than zero before
  /// the first run: an empty cache is a real value that a fresh node genuinely reports, so a
  /// not-yet-measured one must not be able to forge it.
  /// </summary>
  private static IEnumerable<Measurement<long>> ObserveMeasured(long value, bool allowNegative = false)
  {
    if (value >= 0 || allowNegative && value != long.MinValue)
      yield return new Measurement<long>(value);
  }

  private void CleanupOnce(CancellationToken cancellationToken)
  {
    var localCachePath = config.LocalCachePath;
    if (string.IsNullOrWhiteSpace(localCachePath) || !Directory.Exists(localCachePath))
    {
      logger.LogWarning("Cleanup root path '{RootPath}' does not exist", localCachePath);
      return;
    }

    var nowUtc = timeProvider.GetUtcNow();
    var cutoffUtc = nowUtc - config.CleanupPeriod;
    // A file written since is within every retention: its metadata is not read.
    var retentionFloorUtc = nowUtc - RetentionPolicy.All.Min(static p => p.Period);
    logger.LogInformation("File cleanup started. Deleted files older than {Cutoff}", cutoffUtc);

    var stopwatch = Stopwatch.StartNew();
    var deletedCount = 0;
    long deletedBytes = 0;
    var keptCount = 0;
    long keptBytes = 0;
    // What the content store saves, read off each copy in cas/: a copy with N names holds one body for the N - 1
    // cache files linked to it, which would otherwise take N - 1 bodies, so it saves N - 2 of them. The copies
    // are walked after every cache file, so each count is read once this run has deleted what it deletes, and
    // names exactly the cache files counted as kept. Crediting the cache files as they were walked instead, by
    // the digest in their metadata, would charge the copies of bodies a migration links behind the walk.
    var storePrefix = ContentStore.GetRootPrefix(localCachePath);
    long savedBytes = 0;
    foreach (var filePath in Directory.EnumerateFiles(localCachePath, "*", SearchOption.AllDirectories))
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (filePath.StartsWith(storePrefix, StringComparison.Ordinal) || FileInfoOf(filePath) is not { } fileInfo)
        continue;
      // A metadata file is exempt from the access-time cutoff: evicting it from under a busy artifact
      // would strand bytes with no media type to serve them as, forcing a refetch. It lives and dies
      // with its artifact instead, so the only one worth deleting here is an orphan.
      if (CacheFileProvider.IsMetadata(filePath))
      {
        if (!File.Exists(CacheFileProvider.GetMetadataOwnerPath(filePath)) && TryDelete(fileInfo))
          continue;
        CountKept(fileInfo);
        continue;
      }

      CacheEntryMetadata? metadata = null;
      var metadataRead = false;

      if ((fileInfo.LastAccessTimeUtc < cutoffUtc || IsPastRetention(fileInfo, Metadata)) && TryDelete(fileInfo))
        continue;

      CountKept(fileInfo);
      continue;

      CacheEntryMetadata? Metadata()
      {
        if (!metadataRead)
        {
          metadata = ReadMetadata(filePath);
          metadataRead = true;
        }
        return metadata;
      }
    }

    // A store copy shares its inode, and so its last-access time, with every cache file linked to it: it goes idle
    // exactly when the last of them does, and the same run removes them all. It has no metadata and no retention
    // of its own - retention ends a URL's name, and bytes still linked elsewhere stay. But once no cache file links
    // to it, it goes whether idle or not: its last URL went by retention, a revalidation or a 404, so it was likely
    // read just before, and idleness alone would keep its bytes for another CleanupPeriod. Walked after the cache
    // files, a copy whose last URL this run removed goes in this run too. A Share racing this deletion either
    // linked the copy first, and so still holds the bytes, or finds it gone and stores the body anew.
    // The times are read per path, not off the listing, which matters on NTFS: a listing there only refreshes them
    // for the name a file was last used through.
    var storeRoot = ContentStore.GetRoot(localCachePath);
    var storeFiles = Directory.Exists(storeRoot)
      ? Directory.EnumerateFiles(storeRoot, "*", SearchOption.AllDirectories)
      : [];
    foreach (var filePath in storeFiles)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (FileInfoOf(filePath) is not { } fileInfo)
        continue;
      var names = ContentStore.GetLinkCount(filePath);
      if ((fileInfo.LastAccessTimeUtc < cutoffUtc || names == 1) && TryDelete(fileInfo))
        continue;
      // Where the count cannot be read the copy is taken to serve one URL, saving nothing and costing nothing.
      if (names is { } n && LengthOf(fileInfo) is { } stored)
        savedBytes += ((long)n - 2) * stored;
    }

    var durationSeconds = stopwatch.Elapsed.TotalSeconds;

    // Update metrics
    myFilesDeletedCounter.Add(deletedCount);
    myBytesDeletedCounter.Add(deletedBytes);
    myRunDurationHistogram.Record(durationSeconds);
    // Every cache file counted at its full length, which counts each shared body once per URL; the store's copies
    // were not counted, so taking off the N - 2 extra bodies per copy leaves each shared body counted once.
    Volatile.Write(ref myCacheBytes, keptBytes - savedBytes);
    Volatile.Write(ref myCacheFiles, keptCount);
    Volatile.Write(ref myDedupSavedBytes, savedBytes);

    if (deletedCount > 0)
    {
      logger.LogInformation(
        "File cleanup completed. Deleted {Count} files, {Bytes} bytes (approx {Megabytes:F2} MB) older than {Cutoff} in {Duration:F2}s",
        deletedCount,
        deletedBytes,
        deletedBytes / (1024.0 * 1024.0),
        cutoffUtc,
        durationSeconds);
    }
    else
    {
      logger.LogDebug("File cleanup completed. No files older than {Cutoff}. Duration {Duration:F2}s",
        cutoffUtc, durationSeconds);
    }

    return;

    // Counted from when the file was stored or last revalidated, as S3 lifecycle counts from the object's
    // last write, so a busy file still goes. Only shortens: an idle file goes after CleanupPeriod regardless.
    bool IsPastRetention(FileInfo file, Func<CacheEntryMetadata?> readMetadata) =>
      file.LastWriteTimeUtc < retentionFloorUtc &&
      readMetadata() is { Retention: { } retention } metadata &&
      metadata.StoredAtUtc < (nowUtc - retention.Period).UtcDateTime;

    bool TryDelete(FileInfo file)
    {
      try
      {
        var size = file.Length;
        file.Delete();
        deletedCount++;
        deletedBytes += size;
        return true;
      }
      // Already gone: during a rolling deploy the old and new task share the host volume and both sweep it.
      catch (FileNotFoundException)
      {
        return true;
      }
      catch (Exception ex)
      {
        logger.LogWarning(ex, "Failed to delete {Path}", file.FullName);
        return false;
      }
    }

    // A file that failed to delete is still on disk, so it counts as kept. Returns the length counted, or
    // null for a file that raced us out of existence.
    long? CountKept(FileInfo file)
    {
      if (LengthOf(file) is not { } size)
        return null;

      keptCount++;
      keptBytes += size;
      return size;
    }

    FileInfo? FileInfoOf(string path)
    {
      try
      {
        return new FileInfo(path);
      }
      catch (Exception ex)
      {
        logger.LogDebug(ex, "Failed to get FileInfo for {Path}", path);
        return null;
      }
    }

    // Length can throw where the time fields only return a sentinel; a file racing us out of existence is
    // normal, so treat it as gone.
    long? LengthOf(FileInfo file)
    {
      try
      {
        return file.Length;
      }
      catch (Exception ex)
      {
        logger.LogDebug(ex, "Failed to read length of {Path}", file.FullName);
        return null;
      }
    }
  }

  private CacheEntryMetadata? ReadMetadata(string cacheFilePath)
  {
    try
    {
      return CacheEntryMetadata.TryParse(File.ReadAllText(CacheFileProvider.GetMetadataPath(cacheFilePath)));
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
      logger.LogDebug(ex, "No readable metadata for {Path}", cacheFilePath);
      return null;
    }
  }
}
