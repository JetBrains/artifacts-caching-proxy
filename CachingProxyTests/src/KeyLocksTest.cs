using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

public class KeyLocksTest
{
  private readonly FakeTimeProvider myTimeProvider = new(DateTimeOffset.UtcNow);
  private readonly KeyLocks<string> myLocks;

  public KeyLocksTest() =>
    myLocks = new KeyLocks<string>(static key => key, new CachingProxyConfig { RequestTimeoutSec = 1 }, myTimeProvider);

  [Fact]
  public async Task A_Free_Key_Is_Acquired_And_A_Held_One_Waited_For()
  {
    using (var first = await myLocks.AcquireAsync("k", CancellationToken.None))
    {
      Assert.Equal(KeyLockState.Acquired, first.State);
      var second = myLocks.AcquireAsync("k", CancellationToken.None).AsTask();
      await Task.Delay(100);
      Assert.False(second.IsCompleted);
      first.Dispose();
      using var waited = await second;
      Assert.Equal(KeyLockState.AcquiredAfterWaiting, waited.State);
    }
  }

  [Fact]
  public async Task A_Wait_Behind_Only_Other_Keys_Of_The_Partition_Ends_As_A_Free_Permit()
  {
    var locks = new KeyLocks<int>(static _ => 0, new CachingProxyConfig { RequestTimeoutSec = 1 }, myTimeProvider);
    var first = await locks.AcquireAsync("a", CancellationToken.None);
    var other = locks.AcquireAsync("b", CancellationToken.None).AsTask();
    var same = locks.AcquireAsync("b", CancellationToken.None).AsTask();
    await Task.Delay(100);
    Assert.False(other.IsCompleted);

    first.Dispose();
    var otherLock = await other;
    Assert.Equal(KeyLockState.Acquired, otherLock.State);
    otherLock.Dispose();
    using var sameLock = await same;
    Assert.Equal(KeyLockState.AcquiredAfterWaiting, sameLock.State);
  }

  [Fact]
  public async Task A_Key_Queuing_Past_The_Limit_Survives_A_Sweep_And_Escapes_On_Arrival()
  {
    // The sweep is for keys nobody asks for any more. A key still being asked for keeps the time it started
    // queuing, or a burst of other contended keys would restart its clock and it would never escape.
    using var stuck = await myLocks.AcquireAsync("stuck", CancellationToken.None);
    Assert.Equal(KeyLockState.SendBack, (await myLocks.AcquireAsync("stuck", CancellationToken.None)).State);

    myTimeProvider.Advance(OciPendingUpstreams.Limit - TimeSpan.FromMinutes(1));
    Assert.Equal(KeyLockState.SendBack, (await myLocks.AcquireAsync("stuck", CancellationToken.None)).State);
    myTimeProvider.Advance(TimeSpan.FromMinutes(1));

    // More than the sweep threshold of other keys queuing now.
    var holders = await Task.WhenAll(Enumerable.Range(0, 1100)
      .Select(i => myLocks.AcquireAsync($"other-{i}", CancellationToken.None).AsTask()));
    var others = await Task.WhenAll(Enumerable.Range(0, 1100)
      .Select(i => myLocks.AcquireAsync($"other-{i}", CancellationToken.None).AsTask()));
    Assert.All(others, other => Assert.Equal(KeyLockState.SendBack, other.State));

    Assert.Equal(KeyLockState.Bypass, (await myLocks.AcquireAsync("stuck", CancellationToken.None)).State);
    foreach (var holder in holders) holder.Dispose();
  }

  [Fact]
  public async Task Getting_The_Permit_Ends_The_Escape()
  {
    var stuck = await myLocks.AcquireAsync("k", CancellationToken.None);
    Assert.Equal(KeyLockState.SendBack, (await myLocks.AcquireAsync("k", CancellationToken.None)).State);
    myTimeProvider.Advance(OciPendingUpstreams.Limit);
    Assert.Equal(KeyLockState.Bypass, (await myLocks.AcquireAsync("k", CancellationToken.None)).State);

    stuck.Dispose();
    using (var free = await myLocks.AcquireAsync("k", CancellationToken.None))
      Assert.Equal(KeyLockState.Acquired, free.State);

    using var holder = await myLocks.AcquireAsync("k", CancellationToken.None);
    Assert.Equal(KeyLockState.SendBack, (await myLocks.AcquireAsync("k", CancellationToken.None)).State);
  }
}
