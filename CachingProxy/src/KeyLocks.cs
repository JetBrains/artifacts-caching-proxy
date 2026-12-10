using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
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
  /// The permit came after waiting behind a request for the same key, which has done whatever upstream work there
  /// was. What it left is the answer: a fresh copy to serve, a copy still stale because it could not revalidate it
  /// (serve that rather than spend another upstream timeout), or nothing. With nothing, a client that follows a
  /// redirect to its own URL asks again, and any other fetches it itself. A wait behind only other keys of the
  /// partition ends in <see cref="Acquired"/>: nobody filled this one.
  /// </summary>
  AcquiredAfterWaiting,

  /// <summary>Still queued behind the same key after the budget: send the client back to ask again.</summary>
  SendBack,

  /// <summary>Go ahead without the permit; <see cref="KeyLock.BypassReason"/> says why.</summary>
  Bypass,
}

/// <summary>Why a request went ahead without the permit; exported as the <c>reason</c> label.</summary>
public enum KeyLockBypassReason
{
  None,

  /// <summary>The key has been queuing past <see cref="OciPendingUpstreams.Limit"/>.</summary>
  QueuedPastLimit,

  /// <summary>The budget ran out behind a fill of the same key, for a client that does not follow a redirect to
  /// its own URL: this request fetches the object a second time.</summary>
  SameKey,

  /// <summary>The budget ran out with only other keys of the partition ahead: nobody was filling this one.</summary>
  OtherKeys,
}

/// <summary>The outcome of <see cref="KeyLocks{TPartition}.AcquireAsync"/>; disposing it releases the permit, if any.</summary>
public readonly struct KeyLock(KeyLockState state, IDisposable? permit, KeyLockBypassReason bypassReason = KeyLockBypassReason.None) : IDisposable
{
  public KeyLockState State => state;

  public KeyLockBypassReason BypassReason => bypassReason;

  public void Dispose() => permit?.Dispose();
}

/// <summary>
/// Single-flight for cache fills: one permit per partition of the key, so one request fills while the rest queue
/// and then serve what it stored. Idle partitions are reclaimed by the limiter itself.
/// <para>A queued request has no response head to send until the fill is done, and a fill can take minutes: the
/// leader may be relaying a multi-gigabyte body to its own client as it stores it. Docker 29 and BuildKit give up
/// after 30 s without a head, Gradle after its 30 s read timeout. So the wait is bounded by the upstream head
/// budget, after which the caller sends an OCI client back to ask again (see <see cref="RemoteProxy.RedirectToSelfAsync"/>),
/// and its own timers restart on each hop. For the same reason an OCI request that waited never starts upstream
/// work of its own (see <see cref="KeyLockState.AcquiredAfterWaiting"/>): queue and upstream timeout back to back
/// would be twice the budget without a head.</para>
/// <para>Any other client fetches on its own instead (see <see cref="RemoteProxy.FollowsSelfRedirects"/>), and so
/// does a request queued only behind other keys of its partition, which nobody is filling: the partition bounds the
/// S3 work per prefix, and once a holder has kept it past the budget, the few requests that go around it are a
/// trickle.</para>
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

  // Requests per key that hold the permit or queue for it. A partition can span many keys (S3 locks a whole
  // prefix), so this is what tells a wait behind a fill of the same key from a wait behind other keys.
  private readonly ConcurrentDictionary<string, int> myContenders = new();

  /// <summary>The budget is real time, not the domain clock: it is an I/O watchdog.</summary>
  public async ValueTask<KeyLock> AcquireAsync(string key, bool followsSelfRedirects, CancellationToken requestAborted)
  {
    myContenders.AddOrUpdate(key, 1, static (_, n) => n + 1);
    var held = false;
    try
    {
      var free = myLimiter.AttemptAcquire(key);
      if (free.IsAcquired)
      {
        myQueuing.TryRemove(key, out _);
        held = true;
        return new KeyLock(KeyLockState.Acquired, new Permit(this, key, free));
      }
      free.Dispose();

      if (QueuedPastLimit(key))
        return new KeyLock(KeyLockState.Bypass, null, KeyLockBypassReason.QueuedPastLimit);

      // Counted only now that the permit is taken: whoever entered first, the holder may be another request for
      // this key, and that one stays counted until it lets go.
      var sameKeyAhead = myContenders.TryGetValue(key, out var contenders) && contenders > 1;
      using var bounded = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
      bounded.CancelAfter(myBudget);
      try
      {
        var lease = await myLimiter.AcquireAsync(key, permitCount: 1, bounded.Token);
        myQueuing.TryRemove(key, out _);
        held = true;
        return new KeyLock(sameKeyAhead ? KeyLockState.AcquiredAfterWaiting : KeyLockState.Acquired, new Permit(this, key, lease));
      }
      catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
      {
        if (!sameKeyAhead)
          return new KeyLock(KeyLockState.Bypass, null, KeyLockBypassReason.OtherKeys);
        if (!followsSelfRedirects)
          return new KeyLock(KeyLockState.Bypass, null, KeyLockBypassReason.SameKey);

        var now = timeProvider.GetUtcNow();
        myQueuing.AddOrUpdate(key, static (_, now) => new Queuing(now, now), static (_, queuing, now) => queuing with { LastSeen = now }, now);
        return new KeyLock(KeyLockState.SendBack, null);
      }
    }
    finally
    {
      if (!held)
        Leave(key);
    }
  }

  private sealed class Permit(KeyLocks<TPartition> owner, string key, RateLimitLease lease) : IDisposable
  {
    private int myDisposed;

    public void Dispose()
    {
      if (Interlocked.Exchange(ref myDisposed, 1) != 0)
        return;
      lease.Dispose();
      owner.Leave(key);
    }
  }

  private void Leave(string key)
  {
    while (true)
    {
      var n = myContenders[key];
      if (n == 1 ? myContenders.TryRemove(KeyValuePair.Create(key, 1)) : myContenders.TryUpdate(key, n - 1, n))
        return;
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
