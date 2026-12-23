using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Threading;
using System.Threading.RateLimiting;
using System.Threading.Tasks;
using Amazon.Runtime;
using Amazon.Runtime.Endpoints;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace JetBrains.CachingProxy;

[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global")]
public class S3CachingMiddleware(RequestDelegate requestDelegate, IAmazonS3 amazonS3, CachingProxyConfig config, RemoteProxy remoteProxy, ResponseCache responseCache, TimeProvider timeProvider, CachingProxyMetrics metrics, ILogger<S3CachingMiddleware>  logger)
{
  // User-metadata key holding our own store time (the freshness clock). We use this rather than S3's
  // LastModified, which is not under our control. Stored as a round-trippable DateTimeOffset ("O").
  private const string CreatedAtMetadataKey = "created-at";

  // User-metadata key holding the upstream's ETag for the stored bytes, quoted exactly as it arrived (so
  // a weak "W/" tag survives too), and absent for an upstream that issues none. The object's native ETag
  // is S3's own - the body's MD5 - which is not a validator any upstream knows, so the real one has to be
  // carried separately to make a conditional revalidation land. The two coincide only where the upstream
  // also tags by body MD5 (Maven Central does, which is why this went unnoticed).
  private const string UpstreamETagMetadataKey = "upstream-etag";

  // A multipart upload gets at most this many parts. An object big enough to exhaust the budget at the
  // configured part size gets larger parts instead (see PartSizeFor), because running out of parts
  // fails the upload while a bigger buffer merely costs more memory.
  private const int MaxPartCount = 10_000;

  // The bucket endpoint URL (assumed to end with '/', as AWS virtual-hosted-style endpoints do, so it
  // joins to an "aa/bb/<hash>" key with a single separator). Used both to build the redirect Location
  // and to recognise our own bucket redirects when signing them on the fly.
  private readonly string myBucketBaseUrl = amazonS3.Config.DetermineServiceOperationEndpoint(
    new ServiceOperationEndpointParameters(new GetObjectRequest { BucketName = config.S3!.BucketName })).URL;

  // The ranged-probe window: a body that fits is served inline, a larger one is redirected. Sized from
  // S3.InlineThresholdBytes (default 32 KiB). config.S3 is non-null here — the middleware is only wired
  // when S3.BucketName is set (see Program.ConfigureOurApp).
  private readonly ByteRange myPrefetchSize = new(0, config.S3!.InlineThresholdBytes - 1);

  // Null sends none.
  private readonly S3StorageClass? myStorageClass =
    config.S3!.StorageClass is { Length: > 0 } storageClass ? S3StorageClass.FindValue(storageClass) : null;

  // Single-flight coalescing of S3 misses, partitioned by the object key's "aa/bb" prefix (see
  // ManglePath) rather than by the full key. Each prefix-partition is a single-permit concurrency
  // limiter, so at most one request per prefix probes/fetches/uploads at a time while the rest wait
  // and then serve from cache; different prefixes run freely. This both de-duplicates concurrent
  // requests for the same object (same key => same prefix) AND bounds concurrent work per S3
  // prefix-partition, the unit S3 throttles on. Because the keys are sha256-spread, distinct hot
  // objects rarely share a prefix, so the coarser locking seldom serializes unrelated objects. An
  // unbounded queue means contenders wait their turn rather than being rejected; the partitioned
  // limiter reclaims idle partitions on its own. The middleware is a singleton (UseMiddleware), so
  // this single instance is shared across all requests for the app's lifetime.
  private readonly KeyLocks<int> myKeyLocks = new(PrefixPartition, config, timeProvider);

  // s3Key is "aa/bb/<lowercase-hex-hash>" (see ManglePath). Fold its two prefix bytes "aa" and "bb"
  // into a 0..65535 partition id so partitioning allocates no per-request substring.
  private static int PrefixPartition(string s3Key)
  {
    static int Nibble(char c) => c <= '9' ? c - '0' : c - 'a' + 10;
    return (Nibble(s3Key[0]) << 12) | (Nibble(s3Key[1]) << 8) | (Nibble(s3Key[3]) << 4) | Nibble(s3Key[4]);
  }


  public async Task InvokeAsync(HttpContext context)
  {
    if (RemoteServers.GetRemoteServer(context, out var remainingPath) is not {} remoteServer)
    {
      await requestDelegate(context);
      return;
    }

    var upstreamUri = await remoteProxy.ValidateRequestAsync(context, remoteServer, remainingPath);
    if (upstreamUri == null)
      return;

    // The caching-profile rule for this path decides its freshness window (revalidate when older) or
    // marks it always-redirect. A null rule (no profile / no match) means cache forever. The window is
    // also advertised to the client as Cache-Control max-age (see ResponseCache.GetCachingHeader).
    var rule = remoteServer.Profile?.Match(context.Request.Path.Value ?? "");
    if (rule?.RefreshAfter is { } window)
      context.Items[CachingProxyConstants.RefreshAfterItemKey] = window;

    // The window also caps every cache entry this request writes. It is enforced against the object's
    // stored date when the bucket is probed, and a cached entry is replayed instead of probing, so an
    // entry allowed to outlive the window is served stale for the difference - a manifest by tag held for
    // the 307's or 200's status TTL rather than its 5 minutes. Null for an immutable path: no window, no cap.
    var maxCacheDuration = rule?.RefreshAfter;

    // Tagged on every write; the bucket lifecycle rule for the tag expires the object.
    var retention = remoteServer.Retention;
    // How long a redirect to the probed object may stay cached (see LinkTimeLeft). Null for an object this
    // request wrote: its lifecycle has just restarted.
    TimeSpan? linkTimeLeft = null;

    // A content-negotiated endpoint keeps one object per requested representation (see GetCacheVariant),
    // so the variant is folded into the object key — and thereby into the in-memory keys derived from it.
    var s3Key = upstreamUri.ManglePath(RemoteProxy.GetCacheVariant(context, rule));

    // A HEAD is always answered from memory with the object's metadata (never redirected), and a
    // redirect is therefore produced only for a GET. So the verb-specific key holds, per verb, a
    // HEAD's large-object metadata head or a GET's redirect — replayed only for the verb that produced
    // it. The redirect is stored unsigned/verb-agnostic and signed on the fly per request (see the
    // finally block), so the key is verb-specific not for signing but to keep a large object's HEAD
    // metadata (200) distinct from its GET redirect (307). The shared key holds the verb-agnostic
    // values: inline bodies (plain bytes) and negative results. So a HEAD that prefetches a small
    // object warms the following GET, and a missing object is probed/cached once for both verbs.
    var verbKey = context.Request.Method + s3Key;
    var isHead = HttpMethods.IsHead(context.Request.Method);

    try
    {
      // Replay the verb-specific head: a HEAD's cached metadata, or a GET's cached redirect. Kept
      // outside the per-key lock so steady-state HITs never contend on the semaphore.
      if (await responseCache.GetCachedStatusCode(verbKey, context.RequestAborted) is { } verbEntry)
      {
        await remoteProxy.SetStatusAsync(context, CachingProxyStatus.HIT, verbEntry, rule);
        return;
      }

      // A HEAD that a cached entry can answer does not queue behind a GET's fill.
      if (isHead && RemoteProxy.IsReplayable(await responseCache.GetCachedStatusCode(s3Key, context.RequestAborted), isHead))
      {
        using var none = await remoteProxy.ProcessAsync(context, s3Key, remoteServer.CacheDuration, upstreamUri,
          remoteServer.Auth, rule, remoteServer.Profile);
        return;
      }

      // Coalesce concurrent misses: only one request per S3 prefix-partition probes S3, fetches
      // upstream and uploads, while the rest wait here and then serve from the now-populated cache —
      // this is what keeps a thundering herd from amplifying into many GetObject/PutObject calls
      // against one prefix (S3 SlowDown). Pass the verb-agnostic s3Key (the limiter partitions it down
      // to its "aa/bb" prefix) so a concurrent HEAD and GET share one probe; the only verb-specific
      // outputs (large-object HEAD head, GET redirect) are cheap local work.
      var followsSelfRedirects = RemoteProxy.FollowsSelfRedirects(remoteServer.Profile);
      using var keyLock = await myKeyLocks.AcquireAsync(s3Key,
        RemoteProxy.MayBeSentBack(context, remoteServer, timeProvider.GetUtcNow()), context.RequestAborted);
      if (keyLock.BypassReason != KeyLockBypassReason.None)
        metrics.IncrementKeyLockBypass(keyLock.BypassReason, remoteServer.ProfileName);
      if (keyLock.State == KeyLockState.SendBack)
      {
        await remoteProxy.RedirectToSelfAsync(context, rule);
        return;
      }
      var waited = keyLock.State == KeyLockState.AcquiredAfterWaiting;

      // Re-check after acquiring (double-checked locking): a prior leader may have populated the
      // verb-specific head (a large-object redirect or HEAD metadata) while we waited.
      if (await responseCache.GetCachedStatusCode(verbKey, context.RequestAborted) is { } cachedVerbEntry)
      {
        await remoteProxy.SetStatusAsync(context, CachingProxyStatus.HIT, cachedVerbEntry, rule);
        return;
      }

      if (keyLock.State == KeyLockState.Bypass)
      {
        await remoteProxy.RelayWithoutStoringAsync(context, s3Key, remoteServer.CacheDuration, upstreamUri,
          remoteServer.Auth, rule, remoteServer.Profile);
        return;
      }

      // Nothing known yet for this object: probe S3 with the ranged prefetch (HEAD and GET alike).
      // The shared-key check also serves as the post-lock re-check for the verb-agnostic values (a
      // leader's inlined small object or negative result), so waiters serve those without re-probing.
      // A HEAD miss leaves a head without a body there, which cannot answer a GET, so a GET still probes.
      if (!RemoteProxy.IsReplayable(await responseCache.GetCachedStatusCode(s3Key, context.RequestAborted), isHead) &&
          await ProbeAsync(s3Key, context.RequestAborted) is { } probed)
      {
        using var s3Object = probed;

        // Due for lifecycle expiry: store it afresh, which restarts its lifecycle, rather than link to it.
        if (LinkTimeLeft(s3Object, retention) is { } timeLeft)
        {
          if (timeLeft <= TimeSpan.Zero)
          {
            logger.LogInformation("Object {S3Key} is due for lifecycle expiry, refetching it", s3Key);
            goto fetchUpstream;
          }
          linkTimeLeft = timeLeft;
        }

        // Past its freshness window? Revalidate against the upstream (a conditional GET on the
        // validators recorded for the stored bytes - see UpstreamETag and UpstreamLastModified) before
        // serving. The freshness clock is our own "created-at" metadata, and it also stands in for a
        // date the upstream never sent; neither is S3's LastModified, which we don't control.
        // probeStatus records the
        // verdict so the serve-from-probe paths below report REVALIDATED (kept after a 304) or STALE
        // (upstream unreachable) instead of MISS. A 200 re-stores and serves fresh; a 404 deletes it.
        var probeStatus = CachingProxyStatus.MISS;
        var pastRefreshWindow = rule?.RefreshAfter is { } refreshAfter && IsPastRefreshWindow(s3Object, refreshAfter);
        if (pastRefreshWindow && waited)
          probeStatus = CachingProxyStatus.STALE;
        else if (pastRefreshWindow)
        {
          // Only the upstream's own validators, never our "created-at" in place of a missing date. Ours
          // is our clock: a 304 touch moves it past a change the upstream (or a lagging replica of it)
          // had not shown us yet, and from then on that change draws a 304 too - stale for good. That
          // froze objects stored before validators were recorded: eu-central-1 served a July
          // maven-metadata.xml in October. With neither recorded the request is unconditional, and the
          // 200 re-store records them.
          var result = await remoteProxy.RevalidateAsync(context, upstreamUri, UpstreamETag(s3Object),
            CachedResponse.UpstreamLastModified(s3Object),
            remoteServer.Auth, rule, remoteServer.Profile, context.RequestAborted);
          switch (result.Outcome)
          {
            case RevalidationOutcome.Replaced:
              using (var fresh = result.Response!)
              {
                context.Response.Clear();
                var freshContentLength = await StoreInBucketAsync(s3Key, upstreamUri, fresh, retention, context.RequestAborted);
                linkTimeLeft = null;
                // A HEAD is answered with the object's metadata and no body, so this re-upload delivered
                // nothing to the client, however much it moved.
                if (isHead)
                  await remoteProxy.SetStatusAsync(context, CachingProxyStatus.REVALIDATED,
                    await responseCache.PutStatusCode(verbKey, new CachedResponse(fresh) { StatusCode = HttpStatusCode.OK },
                      remoteServer.CacheDuration, context.RequestAborted, maxCacheDuration), rule);
                else
                  await RedirectToBucket(CachingProxyStatus.REVALIDATED, freshContentLength);
              }
              return;

            case RevalidationOutcome.Gone:
              await amazonS3.DeleteObjectAsync(new DeleteObjectRequest { BucketName = config.S3!.BucketName, Key = s3Key }, context.RequestAborted);
              await remoteProxy.SetStatusAsync(context, CachingProxyStatus.NEGATIVE_MISS,
                await responseCache.PutStatusCode(s3Key, HttpStatusCode.NotFound, remoteServer.CacheDuration, context.RequestAborted, maxCacheDuration), rule);
              return;

            case RevalidationOutcome.NotModified:
              // Still valid: bump the stored date (a metadata-only self-copy) so the window restarts,
              // then serve the object we already probed. If lifecycle expired it meanwhile, fetch it as a miss.
              if (!await TouchStoredDateAsync(s3Key, s3Object, retention, context.RequestAborted))
                goto fetchUpstream;
              // The copy is a new object to lifecycle too.
              linkTimeLeft = null;
              probeStatus = CachingProxyStatus.REVALIDATED;
              break;

            case RevalidationOutcome.UpstreamError:
              // Could not reach/validate the upstream: serve the stale object as-is.
              probeStatus = CachingProxyStatus.STALE;
              break;
          }
        }

        // Did the probe return the whole object, or only the first slice? Decide purely from
        // Content-Range ("bytes <from>-<to>/<total>"), whose semantics are unambiguous: the bytes
        // returned are (to - from + 1) and the object's full size is the total.
        // When the returned range spans the whole object it fit the window, so
        // inline it (shared by both verbs); otherwise we only got a slice and must redirect. An empty
        // object comes unranged (see ProbeAsync).
        var contentRange = ContentRangeHeaderValue.TryParse(s3Object.ContentRange, out var parsedRange) ? parsedRange : null;
        long? wholeLength = contentRange is { HasRange: true, HasLength: true } && contentRange.To - contentRange.From + 1 == contentRange.Length
          ? contentRange.Length
          : s3Object.ContentRange == null && s3Object.ContentLength == 0 ? 0 : null;
        if (wholeLength is { } length)
        {
          var body = new byte[length];
          await s3Object.ResponseStream.ReadExactlyAsync(body, 0, body.Length, context.RequestAborted);

          var cachingResponse = new CachedResponse(s3Object) { StatusCode = HttpStatusCode.OK, Body = body };

          await remoteProxy.SetStatusAsync(context, probeStatus,
            await responseCache.PutStatusCode(s3Key, cachingResponse, remoteServer.CacheDuration, context.RequestAborted, maxCacheDuration), rule);
          return;
        }

        // Too large to inline. A HEAD is answered from memory with the object's metadata: the body
        // is omitted but Content-Length is the full object size from Content-Range (not the
        // prefetched slice). A GET is redirected to S3.
        if (isHead && contentRange is { HasLength: true })
        {
          var head = new CachedResponse(s3Object)
          {
            StatusCode = HttpStatusCode.OK,
            Headers =
            {
              ContentLength = contentRange.Length
            }
          };
          await remoteProxy.SetStatusAsync(context, probeStatus,
            await responseCache.PutStatusCode(verbKey, head, remoteServer.CacheDuration, context.RequestAborted, maxCacheDuration), rule);
          return;
        }

        // The object's own size comes from Content-Range's total, like the HEAD above: the response's
        // Content-Length is the prefetched slice, which would report every large object as one inline
        // window's worth of bytes.
        await RedirectToBucket(probeStatus, contentRange?.Length);
        return;
      }

      // No head yet for the body: whether this request streams it or replaces the response with a
      // redirect is decided below, from a size only the upstream head can tell us, and the head has to
      // match that decision.
      fetchUpstream:
      if (waited && followsSelfRedirects && !RemoteProxy.IsReplayable(await responseCache.GetCachedStatusCode(s3Key, context.RequestAborted), isHead))
      {
        await remoteProxy.RedirectToSelfAsync(context, rule);
        return;
      }
      linkTimeLeft = null;
      using var response = await remoteProxy.ProcessAsync(context, s3Key, remoteServer.CacheDuration, upstreamUri,
        auth: remoteServer.Auth, rule: rule, profile: remoteServer.Profile, writeBodyHead: false);

      // A non-null response is a GET MISS body for us to stream and persist; otherwise it is handled.
      if (response == null) return;

      context.Response.Clear();

      // Store-then-redirect leaves the client with nothing on the wire until the whole object is fetched
      // AND uploaded, and a load balancer closes an idle connection long before that finishes for a
      // multi-gigabyte artifact - a 60s ALB idle timeout against the several minutes a 5.68 GiB archive
      // takes, which is MRI-5371's second half. So an object big enough to be uploaded in parts is
      // relayed to the client as those parts go up: bytes move from the first part on, and the object is
      // still stored for the next request to redirect to.
      //
      // A null ContentLength (chunked upstream) compares false and keeps the spool-then-store path
      // below: without a declared size there is nothing to promise the client up front and no way to
      // size the parts.
      if (response.Content.Headers.ContentLength >= config.S3!.MultipartThresholdBytes)
      {
        await StreamAndStoreAsync(context, s3Key, upstreamUri, response, rule, retention);
        return;
      }

      var contentLength = await StoreInBucketAsync(s3Key, upstreamUri, response, retention, context.RequestAborted);

      await RedirectToBucket(CachingProxyStatus.MISS, contentLength);
    }
    catch (OperationCanceledException)
    {
      context.Abort();
    }
    catch (Exception e)
    {
      if (context.Response.HasStarted)
        // The streaming path (StreamAndStoreAsync) has already put a 200 and part of the body on the
        // wire, so there is no status left to turn into an error. Drop the connection: a client that
        // sees a truncated transfer retries, whereas completing a short body against the declared
        // Content-Length would hand it a corrupt artifact it believes is whole.
        context.Abort();
      else if (IsThrottling(e))
      {
        // S3 throttles a hot prefix (SlowDown) on the probe or the store alike. That says come back
        // later, not that the store is broken, so answer like a rate-limited upstream (see
        // RemoteProxy.ClientFacingStatus): 429, which Maven and Gradle retry with backoff, and no-store
        // so no cache downstream replays it.
        context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        context.Response.Headers.RetryAfter = "1";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = MediaTypeNames.Text.Plain;
        await context.Response.WriteAsync("Storage is throttling requests, retry later");
      }
      else
      {
        // The artifact exists upstream; we just failed to store or redirect it. Respond 503 (and do
        // NOT cache a negative result) so the client retries and a transient S3 problem recovers on
        // the next request, instead of serving a "not found" for an artifact that is actually available.
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        context.Response.ContentType = MediaTypeNames.Text.Plain;
        await context.Response.WriteAsync("Failed to cache response");
      }

      switch (e)
      {
        case AmazonServiceException ase:
          // Pass the exception, not just its message: without it Sentry has no stack trace and the
          // throttled call (probe GetObject / PutObject / the CopyObject touch / DeleteObject) is
          // indistinguishable.
          // The request IDs are what AWS support asks for; the SDK keeps only the last attempt's.
          logger.LogError(Event.FailedToCacheInS3, ase, "Failed to cache {RequestPath} with S3 error {s3ErrorCode} (request {s3RequestId}, host {s3HostId}): {s3ErrorMessage}", context.Request.Path, ase.ErrorCode, ase.RequestId, (ase as AmazonS3Exception)?.AmazonId2, ase.Message);
          break;
        default:
          logger.LogError(Event.FailedToCacheInS3, e, "Failed to cache {RequestPath}", context.Request.Path);
          break;
      }
    }
    finally
    {
      // Sign the redirect on the fly. The cached redirect Location is stored unsigned (verb-agnostic),
      // so a single cached entry is re-signed per request — every client (including cache HITs served
      // from L2) gets a fresh, full-TTL presigned URL instead of a possibly expired cached one.
      if (config.S3!.SignedLinks &&
          context.Response.StatusCode == StatusCodes.Status307TemporaryRedirect &&
          context.Response.Headers.Location is [{} location] &&
          location.StartsWith(myBucketBaseUrl, StringComparison.Ordinal) &&
          location.AsSpan(myBucketBaseUrl.Length).StartsWith(s3Key, StringComparison.Ordinal))
      {
        try
        {
          context.Response.Headers.Location = await amazonS3.GetPreSignedURLAsync(new GetPreSignedUrlRequest
          {
            BucketName = config.S3.BucketName,
            Key = s3Key,
            Verb = isHead ? HttpVerb.HEAD : HttpVerb.GET,
            Expires = timeProvider.GetUtcNow().UtcDateTime + config.S3.SignedLinkTTL,
            ResponseHeaderOverrides = new ResponseHeaderOverrides
            {
              CacheControl = CachedResponse.GetCachingHeader(context)
            }
          });
        }
        catch (Exception e)
        {
          logger.LogError(e, "Failed to get pre-signed URL for {S3Key}", s3Key);
        }
      }
    }

    return;

    async ValueTask RedirectToBucket(CachingProxyStatus status, long? contentLength)
    {
      var cachingResponse = new CachedResponse(HttpStatusCode.RedirectKeepVerb, new HeaderDictionary())
      {
        Headers = { Location = myBucketBaseUrl + s3Key }
      };
      // A redirect carries no body of its own, so the size of what it points at rides along as internal
      // bookkeeping for the byte metric (stripped again before the response goes out, see
      // CachedResponse.InvokeAsync). Omitted when the size is unknown, so nothing counts a guess.
      if (contentLength is >= 0)
        cachingResponse.Headers[CachingProxyConstants.CachedContentLengthHeader] =
          contentLength.Value.ToString(CultureInfo.InvariantCulture);
      // Only a GET redirects (a HEAD is served from memory), so the redirect always belongs under the
      // verb-specific key and is never replayed to a HEAD.
      var cap = linkTimeLeft is { } left && (maxCacheDuration is not { } max || left < max) ? left : maxCacheDuration;
      await remoteProxy.SetStatusAsync(context, status,
        await responseCache.PutStatusCode(verbKey, cachingResponse, remoteServer.CacheDuration, context.RequestAborted, cap), rule);
    }
  }

  /// <summary>
  /// The ranged prefetch of an object, or null when there is none in the bucket.
  /// </summary>
  private async Task<GetObjectResponse?> ProbeAsync(string s3Key, CancellationToken cancellationToken)
  {
    try
    {
      try
      {
        return await amazonS3.GetObjectAsync(new GetObjectRequest
        {
          BucketName = config.S3!.BucketName,
          Key = s3Key,
          ByteRange = myPrefetchSize
        }, cancellationToken);
      }
      // S3 refuses any range of an empty object (an empty Go @v/list), so read it whole.
      catch (AmazonServiceException ex) when (ex.StatusCode is HttpStatusCode.RequestedRangeNotSatisfiable)
      {
        return await amazonS3.GetObjectAsync(new GetObjectRequest { BucketName = config.S3!.BucketName, Key = s3Key }, cancellationToken);
      }
    }
    catch (AmazonServiceException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
    {
      return null;
    }
  }

  /// <summary>
  /// How long a redirect to a probed object may still be cached. S3 lifecycle deletes the object without
  /// telling us, and a cached redirect keeps sending clients to it, each with a link valid for
  /// SignedLinkTTL more. So: until lifecycle may delete it, less SignedLinkTTL. S3's LastModified is the
  /// lifecycle clock, restarted by every PutObject and CopyObject. Null when S3 sent none.
  /// The prefix's current retention stands in for the object's tag, which the probe does not return.
  /// </summary>
  private TimeSpan? LinkTimeLeft(GetObjectResponse s3Object, RetentionPolicy? retention) =>
    s3Object.LastModified is { } lastModified
      ? RetentionPolicy.S3ExpiresAt(new DateTimeOffset(lastModified.ToUniversalTime()), retention)
        - config.S3!.SignedLinkTTL - timeProvider.GetUtcNow()
      : null;

  /// <summary>Null leaves the object untagged, under the bucket's default rule.</summary>
  private static List<Tag>? RetentionTags(RetentionPolicy? retention) =>
    retention == null ? null : [new Tag { Key = RetentionPolicy.TagKey, Value = retention.Name }];

  /// <summary>
  /// The upstream's own ETag for a probed object's bytes, or null when none was recorded - an upstream
  /// that issues none, or an object stored before this was recorded. Null rather than the object's own S3
  /// ETag: that is a checksum of the bytes, not a tag any upstream handed out, and an If-None-Match the
  /// origin cannot match makes it skip If-Modified-Since and answer 200 (RFC 9110 13.2.2). So a
  /// fabricated tag does not merely fail to help, it suppresses the date-based 304 that would have
  /// landed. Revalidating on the stored date alone is what those objects get; a 200 then records the
  /// real tag, if there is one, for the next round.
  /// </summary>
  private static string? UpstreamETag(GetObjectResponse s3Object) =>
    s3Object.Metadata[UpstreamETagMetadataKey] is { Length: > 0 } etag ? etag : null;

  // S3 throttles with 503 SlowDown; a 429 is how S3-compatible stores answer the same thing.
  private static bool IsThrottling(Exception e) =>
    e is AmazonServiceException { ErrorCode: "SlowDown" } or AmazonServiceException { StatusCode: HttpStatusCode.TooManyRequests };

  /// <summary>
  /// Whether a probed object has outlived <paramref name="refreshAfter"/>. A missing or unparsable
  /// "created-at" counts as past any window rather than eternally fresh: the key is younger than the
  /// bucket, so objects predating it carry none, and a
  /// mutable one (maven-metadata.xml, a manifest by tag) would otherwise never leave a window it cannot
  /// be measured against. Revalidating heals it - both outcomes that keep the object write the key, a
  /// 304 via <see cref="TouchStoredDateAsync"/> and a 200 via <see cref="StoreInBucketAsync"/> - so this
  /// costs one revalidation per such object, once. Unconditional, at that: an object old enough to lack
  /// the date lacks the recorded upstream ETag too, so there is no precondition to send and the answer is
  /// a full body.
  /// </summary>
  private bool IsPastRefreshWindow(GetObjectResponse s3Object, TimeSpan refreshAfter) =>
    !DateTimeOffset.TryParse(s3Object.Metadata[CreatedAtMetadataKey], CultureInfo.InvariantCulture,
      DateTimeStyles.RoundtripKind, out var storedAt)
    || timeProvider.GetUtcNow() - storedAt > refreshAfter;

  /// <summary>
  /// Resets a stored object's "created-at" metadata (the freshness clock) without re-downloading it,
  /// via a metadata-only self-copy. CopyObject onto the same key is only legal with
  /// <see cref="S3MetadataDirective.REPLACE"/>, so the existing content type, content encoding and
  /// user metadata (read off the probe response) are re-applied to preserve them; only "created-at"
  /// is bumped to now. The tags are replaced too, with the prefix's current retention: copying them would
  /// keep a retention the prefix has since dropped.
  /// Returns false when the object is gone.
  /// </summary>
  private async Task<bool> TouchStoredDateAsync(string s3Key, GetObjectResponse probe, RetentionPolicy? retention, CancellationToken cancellationToken)
  {
    var copy = new CopyObjectRequest
    {
      SourceBucket = config.S3!.BucketName,
      SourceKey = s3Key,
      DestinationBucket = config.S3!.BucketName,
      DestinationKey = s3Key,
      // A copy without one lands in STANDARD, whatever the source's.
      StorageClass = myStorageClass,
      MetadataDirective = S3MetadataDirective.REPLACE,
      ContentType = probe.Headers.ContentType,
      Headers =
      {
        ContentEncoding = probe.Headers.ContentEncoding
      }
    };
    foreach (var key in probe.Metadata.Keys)
      copy.Metadata[key] = probe.Metadata[key];
    copy.Metadata[CreatedAtMetadataKey] = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);
    copy.TaggingDirective = TaggingDirective.REPLACE;
    copy.TagSet = RetentionTags(retention);

    try
    {
      await amazonS3.CopyObjectAsync(copy, cancellationToken);
      return true;
    }
    catch (AmazonServiceException ex) when (ex.StatusCode is HttpStatusCode.NotFound)
    {
      return false;
    }
  }

  /// <summary>
  /// Streams the upstream response body into the bucket. S3 PutObject needs a definite
  /// Content-Length: when the upstream declared one we stream the (non-seekable) body straight
  /// through; when it did not (e.g. chunked transfer) we first spool the body to a temp file so the
  /// SDK gets a real length and does not buffer the whole body in memory. An object too big for a
  /// single PUT goes out as a multipart upload instead (S3Config.MultipartThresholdBytes).
  /// </summary>
  private async Task<long> StoreInBucketAsync(string s3Key, Uri requestUri, HttpResponseMessage response,
    RetentionPolicy? retention, CancellationToken cancellationToken)
  {
    await using var body = await response.Content.ReadAsStreamAsync(cancellationToken);
    var contentLength = response.Content.Headers.ContentLength;

    var uploadStream = Stream.Null;
    try
    {
      if (contentLength is null)
      {
        var tmpPath = Path.Combine(Path.GetTempPath(), "s3-upload-" + Guid.NewGuid());
        uploadStream = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        await body.CopyToAsync(uploadStream, cancellationToken);
        uploadStream.Position = 0;
        contentLength = uploadStream.Length;
      }
      else
      {
        uploadStream = body;
      }

      if (contentLength.Value >= config.S3!.MultipartThresholdBytes)
      {
        await StoreInBucketMultipartAsync(s3Key, requestUri, response, uploadStream, contentLength.Value,
          relayTo: null, retention, cancellationToken);
        return contentLength.Value;
      }

      var put = new PutObjectRequest
      {
        BucketName = config.S3!.BucketName,
        Key = s3Key,
        Headers = { ContentLength = contentLength.Value },
        InputStream = uploadStream,
        TagSet = RetentionTags(retention),
        StorageClass = myStorageClass,
      };
      ApplyObjectMetadata(put.Headers, put.Metadata, requestUri, response);

      await amazonS3.PutObjectAsync(put, cancellationToken);

      // The length that was uploaded, taken from the request: PutObjectResponse carries the length of
      // the (empty) HTTP response, not of the object.
      return contentLength.Value;
    }
    finally
    {
      await uploadStream.DisposeAsync();
    }
  }

  /// <summary>
  /// Streams the upstream body to the client while storing it, for an object big enough that storing it
  /// first would keep the connection idle past a load balancer's timeout (MRI-5371). The client gets an
  /// ordinary streamed-MISS 200, not the redirect a smaller object's MISS returns; the next request
  /// finds the object in the bucket and is redirected as usual.
  ///
  /// Known trade-off: the caller still holds this object's prefix lease for the whole relay, and the
  /// loop now advances at the slower of the upstream and the client, so a slow client both paces the
  /// upload and keeps other objects in its prefix partition queued for longer than the store alone
  /// would have. Store-then-redirect held the lease for minutes too, so this is a widening rather than
  /// a new problem, but decoupling the relay from the upload is the follow-up.
  /// </summary>
  private async Task StreamAndStoreAsync(HttpContext context, string s3Key, Uri requestUri,
    HttpResponseMessage response, CachingRule? rule, RetentionPolicy? retention)
  {
    var contentLength = response.Content.Headers.ContentLength!.Value;

    // Before a single byte of the body, so the client sees a response head immediately - the whole point
    // of this path. Identical to the head ProcessAsync writes for any other streamed MISS.
    await remoteProxy.WriteBodyHeadAsync(context, response, rule);

    await using var body = await response.Content.ReadAsStreamAsync(context.RequestAborted);
    await StoreInBucketMultipartAsync(s3Key, requestUri, response, body, contentLength,
      relayTo: context.Response.Body, retention, context.RequestAborted);

    // Exactly contentLength bytes reached the client: the parts loop reads with ReadExactlyAsync, so an
    // upstream that ends early throws there rather than completing a short body. The head declared that
    // length and counted none of it (countContentBytes: false), so this is the request's one report.
    remoteProxy.AddContentBytes(context, CachingProxyStatus.MISS, contentLength);
  }

  /// <summary>
  /// Uploads the body in parts, for an object at or over S3Config.MultipartThresholdBytes. Parts go
  /// out one at a time: the body is a single forward-only stream, so there is nothing to parallelise
  /// over, and sequential parts keep the memory cost at one part buffer per upload. When
  /// <paramref name="relayTo"/> is set, each part is also written there as it is uploaded.
  /// </summary>
  private async Task StoreInBucketMultipartAsync(string s3Key, Uri requestUri, HttpResponseMessage response,
    Stream body, long contentLength, Stream? relayTo, RetentionPolicy? retention, CancellationToken cancellationToken)
  {
    // CompleteMultipartUpload takes no tags.
    var initiate = new InitiateMultipartUploadRequest
    {
      BucketName = config.S3!.BucketName,
      Key = s3Key,
      TagSet = RetentionTags(retention),
      StorageClass = myStorageClass,
    };
    ApplyObjectMetadata(initiate.Headers, initiate.Metadata, requestUri, response);

    var uploadId = (await amazonS3.InitiateMultipartUploadAsync(initiate, cancellationToken)).UploadId;
    try
    {
      var parts = await UploadPartsAsync(s3Key, uploadId, body, contentLength, relayTo, cancellationToken);

      await amazonS3.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest
      {
        BucketName = config.S3.BucketName,
        Key = s3Key,
        UploadId = uploadId,
        PartETags = parts,
      }, cancellationToken);
    }
    catch
    {
      // An upload left open keeps billing for the parts already stored and is invisible to an object
      // listing, so abandon it here rather than relying on a bucket lifecycle rule this app does not
      // own. CancellationToken.None because the usual reason we are here is that the token tripped.
      try
      {
        await amazonS3.AbortMultipartUploadAsync(new AbortMultipartUploadRequest
        {
          BucketName = config.S3.BucketName,
          Key = s3Key,
          UploadId = uploadId,
        }, CancellationToken.None);
      }
      catch (Exception abortFailure)
      {
        // Swallowed: the upload failure below is what the caller has to see, and this one only costs
        // storage. It is logged because that cost is otherwise silent.
        logger.LogWarning(Event.FailedToCacheInS3, abortFailure,
          "Failed to abort multipart upload {UploadId} of {S3Key} (S3 request {s3RequestId}, host {s3HostId})", uploadId, s3Key,
          (abortFailure as AmazonServiceException)?.RequestId, (abortFailure as AmazonS3Exception)?.AmazonId2);
      }

      throw;
    }
  }

  private async Task<List<PartETag>> UploadPartsAsync(string s3Key, string uploadId, Stream body,
    long contentLength, Stream? relayTo, CancellationToken cancellationToken)
  {
    var partSize = PartSizeFor(contentLength, config.S3!.MultipartPartSizeBytes);
    // Reused across parts: each UploadPartAsync is awaited before the next read overwrites the buffer,
    // and the SDK's own retries of a part happen inside that await.
    var buffer = new byte[partSize];
    var parts = new List<PartETag>();

    var partNumber = 1;
    for (long uploaded = 0; uploaded < contentLength; partNumber++)
    {
      var partLength = (int)Math.Min(partSize, contentLength - uploaded);
      await body.ReadExactlyAsync(buffer, 0, partLength, cancellationToken);

      // A MemoryStream over the buffer, not the body itself: a part has to be re-readable for the SDK
      // to retry it, which a forward-only response body is not.
      var upload = amazonS3.UploadPartAsync(new UploadPartRequest
      {
        BucketName = config.S3!.BucketName,
        Key = s3Key,
        UploadId = uploadId,
        PartNumber = partNumber,
        PartSize = partLength,
        InputStream = new MemoryStream(buffer, 0, partLength, writable: false),
      }, cancellationToken);

      // Both reads of the same buffer, run together rather than one after the other so the client's copy
      // is not serialized behind the S3 round trip. Neither may outlive the await: the next iteration
      // overwrites the buffer, so awaiting both here is what makes reusing it safe.
      if (relayTo != null)
        await Task.WhenAll(upload, relayTo.WriteAsync(buffer, 0, partLength, cancellationToken));

      var part = await upload;

      parts.Add(new PartETag(partNumber, part.ETag));
      uploaded += partLength;
    }

    return parts;
  }

  /// <summary>
  /// The content headers and user metadata to store with the object, shared by the single-PUT and the
  /// multipart path so a stored object reads back the same either way.
  /// </summary>
  private void ApplyObjectMetadata(HeadersCollection headers, MetadataCollection metadata,
    Uri requestUri, HttpResponseMessage response)
  {
    headers.ContentType = response.Content.Headers.ContentType?.ToString();
    headers.ContentEncoding = response.Content.Headers.ContentEncoding.FirstOrDefault();

    metadata["uri"] = requestUri.ToString();
    metadata[CreatedAtMetadataKey] = timeProvider.GetUtcNow().ToString("O", CultureInfo.InvariantCulture);

    // An OCI client resolves a manifest by this digest, and it cannot be recomputed from the bytes we
    // store, so it has to travel with the object (see CachedResponse). Only set when the upstream sent
    // one, so non-registry objects gain no metadata.
    if (response.Headers.TryGetValues(CachedResponse.DockerContentDigestHeader, out var digests) &&
        digests.FirstOrDefault() is { Length: > 0 } digest)
      metadata[CachedResponse.DockerContentDigestMetadataKey] = digest;

    // The upstream's validators for these bytes, for the next revalidation to be conditional on (see
    // UpstreamETag and CachedResponse.UpstreamLastModified). The date is also what a HIT then serves;
    // the ETag is not, S3 answering a 307'd client by matching its own.
    if (response.Headers.ETag?.ToString() is { Length: > 0 } upstreamETag)
      metadata[UpstreamETagMetadataKey] = upstreamETag;

    if (response.Content.Headers.LastModified is { } upstreamLastModified)
      metadata[CachedResponse.UpstreamLastModifiedMetadataKey] =
        upstreamLastModified.ToString("O", CultureInfo.InvariantCulture);

    if (response.Content is RewrittenContent)
      metadata[CachedResponse.RewrittenMetadataKey] = "1";
  }

  /// <summary>
  /// The smallest part that still fits <paramref name="contentLength"/> into S3's part budget, floored
  /// at <paramref name="partSizeFloor"/> (S3Config.MultipartPartSizeBytes). Public so the part
  /// arithmetic can be unit-tested without pushing gigabytes through the middleware.
  /// </summary>
  public static int PartSizeFor(long contentLength, int partSizeFloor)
  {
    // Ceiling division. S3's own 5 TiB object ceiling keeps the result under 550 MiB, so the cast
    // cannot overflow for anything S3 would have accepted in the first place.
    var needed = (contentLength + MaxPartCount - 1) / MaxPartCount;
    return (int)Math.Max(partSizeFloor, needed);
  }
}
