using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;

namespace JetBrains.CachingProxy;

/// <summary>
/// Single-flight for cache fills: one permit per partition of the key, so one request fills while the rest queue
/// and then serve what it stored. Idle partitions are reclaimed by the limiter itself.
/// <para>A queued request has no response head to send until the fill is done, and a fill can take minutes: the
/// leader may be relaying a multi-gigabyte body to its own client as it stores it. Docker 29 and BuildKit give up
/// after 30 s without a head, Gradle after its 30 s read timeout. So the wait is bounded by the upstream head
/// budget, after which the caller sends the client back to ask again (see <see cref="RemoteProxy.RedirectToSelfAsync"/>),
/// and its own timers restart on each hop.</para>
/// <para>That loop ends when the leader does. A silent upstream or a stalled client ends it soon enough, but an
/// upstream that trickles keeps the permit for as long as it trickles, and Docker 26 follows any number of
/// redirects. So once a key has been queuing for <see cref="OciPendingUpstreams.Limit"/>, its waiters stop waiting
/// and fill on their own, in parallel, until one of them gets the permit again. Per instance, on the domain clock:
/// the bound needs to be roughly right, not shared.</para>
/// </summary>
public sealed class KeyLocks<TPartition>(Func<string, TPartition> partitionOf, CachingProxyConfig config, TimeProvider timeProvider)
  where TPartition : notnull
{
  // Entries are dropped when their key gets the permit; this only bounds keys nobody asks for again.
  private const int SweepThreshold = 1024;

  private readonly PartitionedRateLimiter<string> myLimiter = PartitionedRateLimiter.Create<string, TPartition>(
    key => RateLimitPartition.GetConcurrencyLimiter(partitionOf(key), static _ => new ConcurrencyLimiterOptions
    {
      PermitLimit = 1,
      QueueLimit = int.MaxValue,
      QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
    }));

  private readonly TimeSpan myBudget = config.RequestTimeoutSec > 0
    ? TimeSpan.FromSeconds(config.RequestTimeoutSec)
    : Timeout.InfiniteTimeSpan;

  private readonly ConcurrentDictionary<string, DateTimeOffset> myQueuingSince = new();

  /// <summary>
  /// Null when the budget runs out while still queued. A lease that is not <see cref="RateLimitLease.IsAcquired"/>
  /// when the key has been queuing past the limit: the caller goes ahead without the permit. The budget is real
  /// time, not the domain clock: it is an I/O watchdog.
  /// </summary>
  public async ValueTask<RateLimitLease?> AcquireAsync(string key, CancellationToken requestAborted)
  {
    using var bounded = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
    bounded.CancelAfter(myBudget);
    try
    {
      var lease = await myLimiter.AcquireAsync(key, permitCount: 1, bounded.Token);
      myQueuingSince.TryRemove(key, out _);
      return lease;
    }
    catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
    {
      return QueuingPastLimit(key) ? NotAcquired.Instance : null;
    }
  }

  private bool QueuingPastLimit(string key)
  {
    var now = timeProvider.GetUtcNow();
    if (myQueuingSince.Count > SweepThreshold)
      foreach (var (staleKey, since) in myQueuingSince)
        if (now - since >= OciPendingUpstreams.Limit)
          myQueuingSince.TryRemove(staleKey, out _);

    return now - myQueuingSince.GetOrAdd(key, now) >= OciPendingUpstreams.Limit;
  }

  private sealed class NotAcquired : RateLimitLease
  {
    public static readonly NotAcquired Instance = new();

    public override bool IsAcquired => false;
    public override IEnumerable<string> MetadataNames => [];

    public override bool TryGetMetadata(string metadataName, out object? metadata)
    {
      metadata = null;
      return false;
    }
  }
}
