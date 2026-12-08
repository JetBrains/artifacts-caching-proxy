using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace JetBrains.CachingProxy;

/// <summary>
/// Content-addressed storage for disk mode, after Bazel's CAS: each distinct body is kept once, at
/// <c>cas/aa/bb/&lt;sha256&gt;</c> under the cache root, and the per-URL cache file of every request that fetched
/// those bytes is a hard link to it. One archive mirrored on two hosts, or one jar in a dozen Maven
/// repositories, then costs its size once instead of once per URL.
/// <para>Hard links rather than metadata pointing into the store, for three reasons. The hit path is untouched:
/// it opens the URL's own file as before, with no extra lookup. The file system keeps the reference count, so
/// cleanup goes on deleting names by idleness and retention, and a copy is unreferenced exactly when its link
/// count is down to one - the store's own name - which cleanup checks for (see <see cref="IsUnreferenced"/>).
/// And an older build reading the same cache sees ordinary files.</para>
/// <para>Safe because nothing modifies a cache file in place: every write is a new file renamed over the old
/// name, so a body changed under one URL can never show through another. What the names do share is the
/// inode's timestamps. A shared last-access time keeps an idle URL's name alive while a twin is read, which
/// costs a directory entry, and a name newly linked to a copy must not inherit an older time than its own
/// (see <see cref="Share"/>); a shared last-write time is the first stored copy's upstream Last-Modified,
/// which is not what a HIT serves (that comes from the URL's own metadata), so it only matters to a rewritten
/// body, and those are never shared.</para>
/// </summary>
public sealed class ContentStore
{
  public const string DirectoryName = "cas";

  public enum ShareOutcome
  {
    /// <summary>The body was new to the store; the file now also lives under its digest.</summary>
    Stored,
    /// <summary>The store already held these bytes; the alias path is a new link to them.</summary>
    Reused,
    /// <summary>Not shared: the file stays a copy of its own, as without the store.</summary>
    Unshared,
  }

  /// <summary>Which path asked for the share, for the metrics.</summary>
  public enum ShareSource
  {
    Store,
    Migration,
  }

  private readonly ILogger<ContentStore> myLogger;
  private readonly Counter<long> mySharesCounter;
  private readonly Counter<long> myReusedBytesCounter;
  private int myLinkFailureLogged;

  public ContentStore(CachingProxyConfig config, CachingProxyMetrics metrics, ILogger<ContentStore> logger)
  {
    myLogger = logger;
    Root = GetRoot(config.LocalCachePath);
    // An empty body is never shared: it occupies no data blocks, so there is nothing to save.
    MinSizeBytes = Math.Max(1, config.ContentStore.MinSizeBytes);
    IsEnabled = config.ContentStore.Enabled && Probe();

    // No unit: the Prometheus exporter would append it to the name.
    mySharesCounter = metrics.Meter.CreateCounter<long>("local_cache_dedup_shares", null,
      "Bodies offered to the content store, by what came of it");
    myReusedBytesCounter = metrics.Meter.CreateCounter<long>("local_cache_dedup_reused_bytes", "bytes",
      "Bytes not stored again because the content store already held them");
    metrics.Meter.CreateObservableGauge("local_cache_dedup_enabled", () => IsEnabled ? 1 : 0, "",
      "Whether stored bodies are deduplicated through the content store");
  }

  /// <summary>The store's directory, <c>cas/</c> under the cache root.</summary>
  public string Root { get; }

  public long MinSizeBytes { get; }

  /// <summary>Configured on, and the cache volume passed the hard-link probe.</summary>
  public bool IsEnabled { get; }

  public static string GetRoot(string localCachePath) => Path.Combine(localCachePath, DirectoryName);

  /// <summary>
  /// What every path inside the store starts with, in the form <see cref="Directory.EnumerateFiles(string)"/>
  /// yields under <paramref name="localCachePath"/>, so a walk of the cache can tell store names apart.
  /// </summary>
  public static string GetRootPrefix(string localCachePath) =>
    GetRoot(localCachePath) + Path.DirectorySeparatorChar;

  public static string GetBlobPath(string localCachePath, string sha256) =>
    Path.Combine(GetRoot(localCachePath), sha256[..2], sha256[2..4], sha256);

  /// <summary>A lowercase hex SHA-256, the only digest form the store names files by.</summary>
  public static bool IsDigest(string value)
  {
    if (value.Length != 64) return false;
    foreach (var c in value)
    {
      if (c is not (>= '0' and <= '9' or >= 'a' and <= 'f'))
        return false;
    }
    return true;
  }

  public bool ShouldShare(long length) => IsEnabled && length >= MinSizeBytes;

  /// <summary>
  /// Puts <paramref name="file"/>, whose bytes hash to <paramref name="sha256"/>, under the store.
  /// <list type="bullet">
  /// <item><see cref="ShareOutcome.Stored"/>: the digest was new, and <paramref name="file"/> is now linked
  /// under it as well.</item>
  /// <item><see cref="ShareOutcome.Reused"/>: the store already held the digest, and
  /// <paramref name="aliasPath"/> is a fresh link to that copy, for the caller to rename over the URL's
  /// cache file; <paramref name="file"/> is then the caller's to delete.</item>
  /// <item><see cref="ShareOutcome.Unshared"/>: nothing was linked, and <paramref name="file"/> is to be
  /// used as is.</item>
  /// </list>
  /// <para>A reused copy's last-access time is the one all its names share, and a link does not move it, so
  /// the alias would otherwise inherit whatever the copy had - possibly days older than
  /// <paramref name="lastAccessUtc"/>, the alias's own, and enough for cleanup to evict a URL in use. The
  /// shared time is raised to it instead, never lowered.</para>
  /// Synchronous on purpose: a link is a metadata operation of microseconds with no asynchronous form on any
  /// platform, so offloading it would only move the wait to another pool thread.
  /// </summary>
  public ShareOutcome Share(string file, string sha256, long length, string aliasPath, DateTime lastAccessUtc,
    ShareSource source)
  {
    var outcome = TryShare(file, sha256, length, aliasPath);
    if (outcome == ShareOutcome.Reused)
      KeepLastAccess(aliasPath, lastAccessUtc);
    mySharesCounter.Add(1,
      new KeyValuePair<string, object?>("outcome", outcome switch
      {
        ShareOutcome.Stored => "stored",
        ShareOutcome.Reused => "reused",
        _ => "unshared",
      }),
      new KeyValuePair<string, object?>("source", source == ShareSource.Store ? "store" : "migration"));
    if (outcome == ShareOutcome.Reused)
      myReusedBytesCounter.Add(length, new KeyValuePair<string, object?>("source", source == ShareSource.Store ? "store" : "migration"));
    return outcome;
  }

  private ShareOutcome TryShare(string file, string sha256, long length, string aliasPath)
  {
    if (!IsEnabled || !IsDigest(sha256))
      return ShareOutcome.Unshared;

    var blob = Path.Combine(Root, sha256[..2], sha256[2..4], sha256);
    try
    {
      Directory.CreateDirectory(Path.GetDirectoryName(blob)!);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      LogLinkFailure(e, blob, 0);
      return ShareOutcome.Unshared;
    }

    // A second attempt for the one race worth retrying: the copy found under the digest is swept by cleanup
    // (it went idle together with all its names) between being found and being linked from.
    for (var attempt = 0; attempt < 2; attempt++)
    {
      switch (HardLink.TryCreate(file, blob, out var error))
      {
        case HardLink.Result.Created:
          return ShareOutcome.Stored;

        case HardLink.Result.Failed:
          LogLinkFailure(null, blob, error);
          return ShareOutcome.Unshared;
      }

      long storedLength;
      try
      {
        storedLength = new FileInfo(blob).Length;
      }
      catch (FileNotFoundException)
      {
        continue;
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException)
      {
        LogLinkFailure(e, blob, 0);
        return ShareOutcome.Unshared;
      }

      // Equal digests with unequal lengths cannot be a collision; it is a damaged store copy. Serving it under
      // a new URL would spread the damage, so keep this body to itself and leave the copy to age out.
      if (storedLength != length)
      {
        myLogger.LogWarning("Content store copy {Blob} is {StoredLength} bytes, but a body with its digest is {Length}; not sharing it",
          blob, storedLength, length);
        return ShareOutcome.Unshared;
      }

      switch (HardLink.TryCreate(blob, aliasPath, out error))
      {
        case HardLink.Result.Created:
          return ShareOutcome.Reused;

        case HardLink.Result.Failed when !File.Exists(blob):
          continue;

        default:
          // Most likely the copy's link-count limit (1024 names on NTFS, 65000 on ext4).
          LogLinkFailure(null, aliasPath, error);
          return ShareOutcome.Unshared;
      }
    }

    return ShareOutcome.Unshared;
  }

  private void KeepLastAccess(string aliasPath, DateTime lastAccessUtc)
  {
    try
    {
      if (File.GetLastAccessTimeUtc(aliasPath) < lastAccessUtc)
        File.SetLastAccessTimeUtc(aliasPath, lastAccessUtc);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
      myLogger.LogDebug(e, "Could not carry the last-access time over to {Path}", aliasPath);
    }
  }

  /// <summary>
  /// Whether <paramref name="path"/>, a file under the store, is a copy no cache file links to any more: named
  /// by a digest, and down to that one name. Its last URL was removed by retention, a revalidation or a 404
  /// rather than by idleness, so it was likely read recently and would otherwise hold its bytes for a whole
  /// CleanupPeriod. False where the link count cannot be read, which leaves the copy to idleness alone.
  /// </summary>
  public static bool IsUnreferenced(string path) => GetLinkCount(path) == 1;

  /// <summary>
  /// How many names <paramref name="path"/>, a copy under the store, has: its own under the digest, and one per
  /// cache file linked to it. Null for a file that is not named by a digest, or where the count cannot be read.
  /// </summary>
  public static uint? GetLinkCount(string path) =>
    IsDigest(Path.GetFileName(path)) ? HardLink.GetLinkCount(path) : null;

  // The first failure is a warning, since it may mean the volume stopped supporting links; the rest are debug,
  // so a link-count limit hit by one popular body cannot flood the log.
  private void LogLinkFailure(Exception? exception, string path, int error)
  {
    var level = Interlocked.Exchange(ref myLinkFailureLogged, 1) == 0 ? LogLevel.Warning : LogLevel.Debug;
    myLogger.Log(level, exception, "Could not link {Path} into the content store (error {Error}); keeping the body unshared",
      path, error);
  }

  /// <summary>
  /// Whether hard links work under <see cref="Root"/>. Probed once, at startup, rather than discovered per
  /// store, so a volume without them costs one log line instead of a failing call on every miss.
  /// </summary>
  private bool Probe()
  {
    var probe = Path.Combine(Root, $".probe-{Guid.NewGuid():N}");
    var link = probe + ".link";
    try
    {
      Directory.CreateDirectory(Root);
      File.WriteAllBytes(probe, [1]);
      if (HardLink.TryCreate(probe, link, out var error) == HardLink.Result.Created)
        return true;

      myLogger.LogWarning("The cache volume at {Root} cannot hard-link (error {Error}); stored bodies are not deduplicated",
        Root, error);
      return false;
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException)
    {
      myLogger.LogWarning(e, "Could not probe hard links at {Root}; stored bodies are not deduplicated", Root);
      return false;
    }
    finally
    {
      TryDelete(link);
      TryDelete(probe);
    }

    static void TryDelete(string path)
    {
      try
      {
        File.Delete(path);
      }
      catch (Exception e) when (e is IOException or UnauthorizedAccessException)
      {
        // Left behind, it is swept by cleanup like any idle file.
      }
    }
  }
}
