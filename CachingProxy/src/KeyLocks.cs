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
/// does a request queued only behind other keys of its partition, which nobody is filling. A request that goes
/// around the lock relays the upstream body and stores nothing (see <see cref="RemoteProxy.RelayWithoutStoringAsync"/>),
/// so the partition still bounds the S3 work per prefix.</para>
/// <para>That loop ends when the leader does. A silent upstream or a stalled client ends it soon enough, but an
/// upstream that trickles keeps the permit for as long as it trickles, and Docker 26 follows any number of
/// redirects. So once a key has been queuing for <see cref="OciPendingUpstreams.Limit"/>, its requests stop
/// queuing and fetch on their own, in parallel, from the moment they arrive, until one of them finds the permit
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

  // Per key, while any request holds its permit or queues for it. A partition can span many keys (S3 locks a whole
  // prefix), so this is what tells a wait behind a fill of the same key from a wait behind other keys: whether this
  // key holds the permit when the budget runs out, and whether a holder of it let go while the request waited.
  private readonly ConcurrentDictionary<string, Contention> myContention = new();

  private sealed class Contention
  {
    // -1 once removed from the map: a request that finds it so enters a fresh one.
    public int Contenders;
    public bool Held;
    public long Fills;
  }

  /// <summary>The budget is real time, not the domain clock: it is an I/O watchdog.</summary>
  public async ValueTask<KeyLock> AcquireAsync(string key, bool followsSelfRedirects, CancellationToken requestAborted)
  {
    var contention = Enter(key);
    var held = false;
    try
    {
      var free = myLimiter.AttemptAcquire(key);
      if (free.IsAcquired)
      {
        myQueuing.TryRemove(key, out _);
        held = true;
        return new KeyLock(KeyLockState.Acquired, new Permit(this, key, contention, free));
      }
      free.Dispose();

      if (QueuedPastLimit(key))
        return new KeyLock(KeyLockState.Bypass, null, KeyLockBypassReason.QueuedPastLimit);

      long fillsBefore;
      lock (contention)
        fillsBefore = contention.Fills;
      using var bounded = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
      bounded.CancelAfter(myBudget);
      try
      {
        var lease = await myLimiter.AcquireAsync(key, permitCount: 1, bounded.Token);
        myQueuing.TryRemove(key, out _);
        held = true;
        bool filled;
        lock (contention)
          filled = contention.Fills != fillsBefore;
        return new KeyLock(filled ? KeyLockState.AcquiredAfterWaiting : KeyLockState.Acquired,
          new Permit(this, key, contention, lease));
      }
      catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
      {
        bool sameKeyHolds;
        lock (contention)
          sameKeyHolds = contention.Held;
        if (!sameKeyHolds)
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
        Leave(key, contention);
    }
  }

  private sealed class Permit : IDisposable
  {
    private readonly KeyLocks<TPartition> myOwner;
    private readonly string myKey;
    private readonly Contention myContention;
    private readonly RateLimitLease myLease;
    private int myDisposed;

    public Permit(KeyLocks<TPartition> owner, string key, Contention contention, RateLimitLease lease)
    {
      myOwner = owner;
      myKey = key;
      myContention = contention;
      myLease = lease;
      lock (contention)
        contention.Held = true;
    }

    public void Dispose()
    {
      if (Interlocked.Exchange(ref myDisposed, 1) != 0)
        return;
      // Before the lease goes: the next request for this key may get it at once, and has to see this fill.
      lock (myContention)
      {
        myContention.Held = false;
        myContention.Fills++;
      }
      myLease.Dispose();
      myOwner.Leave(myKey, myContention);
    }
  }

  private Contention Enter(string key)
  {
    while (true)
    {
      var contention = myContention.GetOrAdd(key, static _ => new Contention());
      lock (contention)
      {
        if (contention.Contenders < 0)
          continue;
        contention.Contenders++;
        return contention;
      }
    }
  }

  private void Leave(string key, Contention contention)
  {
    lock (contention)
    {
      if (--contention.Contenders > 0)
        return;
      contention.Contenders = -1;
      myContention.TryRemove(KeyValuePair.Create(key, contention));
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
