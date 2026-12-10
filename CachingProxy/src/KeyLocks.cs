using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;

namespace JetBrains.CachingProxy;

/// <summary>How a request got past <see cref="KeyLocks{TPartition}"/>.</summary>
public enum KeyLockState
{
  /// <summary>The permit was free: this request does the work.</summary>
  Acquired,

  /// <summary>
  /// The permit came after waiting for the request ahead, which has done whatever upstream work there was. What it
  /// left is the answer: a fresh copy to serve, a copy still stale because it could not revalidate it (serve that
  /// rather than spend another upstream timeout), or nothing, and then the client asks again.
  /// </summary>
  AcquiredAfterWaiting,

  /// <summary>Still queued after the budget: send the client back to ask again.</summary>
  SendBack,

  /// <summary>The key has been queuing past the limit: go ahead without the permit.</summary>
  Bypass,
}

/// <summary>The outcome of <see cref="KeyLocks{TPartition}.AcquireAsync"/>; disposing it releases the permit, if any.</summary>
public readonly struct KeyLock(KeyLockState state, RateLimitLease? lease) : IDisposable
{
  public KeyLockState State => state;

  public void Dispose() => lease?.Dispose();
}

/// <summary>
/// Single-flight for cache fills: one permit per partition of the key, so one request fills while the rest queue
/// and then serve what it stored. Idle partitions are reclaimed by the limiter itself.
/// <para>A queued request has no response head to send until the fill is done, and a fill can take minutes: the
/// leader may be relaying a multi-gigabyte body to its own client as it stores it. Docker 29 and BuildKit give up
/// after 30 s without a head, Gradle after its 30 s read timeout. So the wait is bounded by the upstream head
/// budget, after which the caller sends the client back to ask again (see <see cref="RemoteProxy.RedirectToSelfAsync"/>),
/// and its own timers restart on each hop. For the same reason a request that waited never starts upstream work of
/// its own (see <see cref="KeyLockState.AcquiredAfterWaiting"/>): queue and upstream timeout back to back would be
/// twice the budget without a head.</para>
/// <para>That loop ends when the leader does. A silent upstream or a stalled client ends it soon enough, but an
/// upstream that trickles keeps the permit for as long as it trickles, and Docker 26 follows any number of
/// redirects. So once a key has been queuing for <see cref="OciPendingUpstreams.Limit"/>, its requests stop
/// queuing and fill on their own, in parallel, from the moment they arrive, until one of them finds the permit
/// free. Per instance, on the domain clock: the bound needs to be roughly right, not shared.</para>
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

  private readonly ConcurrentDictionary<string, Queuing> myQueuing = new();

  // Since when a key has been queuing past the budget, and when a request last asked for it: the first decides the
  // escape, the second whether anyone still does.
  private sealed record Queuing(DateTimeOffset Since, DateTimeOffset LastSeen);

  /// <summary>The budget is real time, not the domain clock: it is an I/O watchdog.</summary>
  public async ValueTask<KeyLock> AcquireAsync(string key, CancellationToken requestAborted)
  {
    var free = myLimiter.AttemptAcquire(key);
    if (free.IsAcquired)
    {
      myQueuing.TryRemove(key, out _);
      return new KeyLock(KeyLockState.Acquired, free);
    }
    free.Dispose();

    if (QueuedPastLimit(key))
      return new KeyLock(KeyLockState.Bypass, null);

    using var bounded = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
    bounded.CancelAfter(myBudget);
    try
    {
      var lease = await myLimiter.AcquireAsync(key, permitCount: 1, bounded.Token);
      myQueuing.TryRemove(key, out _);
      return new KeyLock(KeyLockState.AcquiredAfterWaiting, lease);
    }
    catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
    {
      var now = timeProvider.GetUtcNow();
      myQueuing.AddOrUpdate(key, static (_, now) => new Queuing(now, now), static (_, queuing, now) => queuing with { LastSeen = now }, now);
      return new KeyLock(KeyLockState.SendBack, null);
    }
  }

  private bool QueuedPastLimit(string key)
  {
    var now = timeProvider.GetUtcNow();
    if (myQueuing.Count > SweepThreshold)
      foreach (var (staleKey, queuing) in myQueuing)
        if (now - queuing.LastSeen >= OciPendingUpstreams.Limit)
          myQueuing.TryRemove(staleKey, out _);

    if (!myQueuing.TryGetValue(key, out var current) || now - current.Since < OciPendingUpstreams.Limit)
      return false;

    myQueuing.TryUpdate(key, current with { LastSeen = now }, current);
    return true;
  }
}
