using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace JetBrains.CachingProxy;

public static class UpstreamBody
{
  private const int BufferSize = 81920;

  /// <summary>
  /// Copies an upstream body to the client and, when <paramref name="store"/> is given, to the cache at the same
  /// time. Returns the number of bytes copied, so the caller can validate Content-Length without stat'ing.
  /// <para>Enforces CachingProxyConfig.IdleReadTimeoutSec on the upstream reads: the timer is armed for each read
  /// and disarmed once bytes arrive, so it measures silence rather than total duration and a gigabyte-scale
  /// layer transfers for as long as it keeps making progress. This is the only bound on a body transfer -
  /// see the config comment for why HttpClient.Timeout is not one.</para>
  /// <para>Both ways the upstream can fail to deliver the body - going silent, or ending it early - surface as
  /// <see cref="IncompleteUpstreamBodyException"/>, so the caller can tell them from the OperationCanceledException a
  /// departing client raises and from an IOException its own disk writes raise. The writes stay on the
  /// caller's token: a client too slow to drain is Kestrel's to time out (MinResponseDataRate), and counting
  /// that as an upstream stall would blame the wrong side.</para>
  /// </summary>
  public static async Task<long> CopyAsync(Stream source, Stream client, Stream? store, IncrementalHash? hash,
    TimeSpan idleReadTimeout, CancellationToken cancellationToken)
  {
    using var buffer = MemoryPool<byte>.Shared.Rent(BufferSize);
    var memory = buffer.Memory;
    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
    long total = 0;
    while (true)
    {
      int length;
      idleCts.CancelAfter(idleReadTimeout);
      try
      {
        length = await source.ReadAsync(memory, idleCts.Token).ConfigureAwait(false);
      }
      catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
      {
        // Our own token fired while the caller's did not, so this is the idle timer and not a disconnect.
        throw new IncompleteUpstreamBodyException(
          $"Upstream sent no data for {idleReadTimeout.TotalSeconds:0}s after {total} bytes");
      }
      catch (IOException e)
      {
        // The upstream ended the body short of its Content-Length, or its connection died. No timer catches
        // this - the read fails rather than hangs - so it gets the stall's treatment. Caught around the read
        // alone: the same type comes out of our own cache-file writes, where it means a bad disk and must surface.
        throw new IncompleteUpstreamBodyException($"Upstream ended the body after {total} bytes: {e.Message}", e);
      }
      finally
      {
        idleCts.CancelAfter(Timeout.InfiniteTimeSpan);
      }

      if (length == 0)
        break;

      await client.WriteAsync(memory[..length], cancellationToken).ConfigureAwait(false);
      if (store != null)
        await store.WriteAsync(memory[..length], cancellationToken).ConfigureAwait(false);
      hash?.AppendData(memory.Span[..length]);
      total += length;
    }

    return total;
  }
}

// The upstream did not deliver the body it promised: it went silent, or it ended early. One type because
// the two get one treatment, and its own type so the caller can tell them from a disk failure.
public sealed class IncompleteUpstreamBodyException(string message, Exception? innerException = null)
  : Exception(message, innerException);
