using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Mime;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Extensions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Net.Http.Headers;
using Sentry;
using CacheControlHeaderValue = System.Net.Http.Headers.CacheControlHeaderValue;
using EntityTagHeaderValue = System.Net.Http.Headers.EntityTagHeaderValue;

namespace JetBrains.CachingProxy;

/// <summary>
/// Remote upstream layer: resolves the remote server for a request, applies redirect/blacklist
/// rules, serves from and stores into the in-memory <see cref="ResponseCache"/>, performs the
/// upstream HTTP request and validates its response. It has no knowledge of local (disk) storage:
/// for a successful GET it hands the open upstream response back to the caller so the body can be
/// streamed and persisted elsewhere.
/// </summary>
[SuppressMessage("ReSharper", "ClassNeverInstantiated.Global")]
public partial class RemoteProxy(
  CachingProxyConfig config,
  ProxyHttpClient httpClient,
  ResponseCache responseCache,
  CachingProxyMetrics metrics,
  ILogger<RemoteProxy> logger,
  OciPendingUpstreams pendingUpstreams,
  IUpstreamAuthorizationProvider? authProvider = null,
  RegistryTokenProvider? registryTokenProvider = null,
  S3RequestSigner? s3Signer = null)
{
  // ':' is for OCI digest references ("/blobs/sha256:<hex>"), '(', ')' and '$' for TeamCity artifact names.
  [GeneratedRegex(@"^([\x20a-zA-Z_\-0-9./+@:!~()$]|%[0-9a-fA-F]{2})+$", RegexOptions.Compiled)]
  private static partial Regex OurGoodPathChars { get; }

  // An escaped ALPHA, DIGIT, '-', '.', '_' or '~'. Kestrel has already decoded the path once, so one left here
  // was double-encoded by the client. System.Uri decodes it again when it builds the upstream URI and the
  // cache key, while every rule below (the ".." check, RejectedPaths, the caching profile) matches this
  // form: "maven-metadata%2exml" slips past a rule for "maven-metadata.xml" and is still fetched as that
  // (MRI-6098). Reserved characters stay escaped in both forms, so "%2F" and "%40" are fine.
  [GeneratedRegex("%(?:2[DE]|3[0-9]|4[1-9A-F]|5[0-9AF]|6[1-9A-F]|7[0-9AE])", RegexOptions.IgnoreCase)]
  private static partial Regex OurEscapedUnreserved { get; }

  private readonly Regex? myBlacklistRegex = !string.IsNullOrWhiteSpace(config.BlacklistUrlRegex) ?
    new Regex(config.BlacklistUrlRegex, RegexOptions.Compiled) : null;

  private TimeSpan IdleReadTimeout => config.IdleReadTimeoutSec > 0
    ? TimeSpan.FromSeconds(config.IdleReadTimeoutSec)
    : Timeout.InfiniteTimeSpan;

  // Stored unrewritten, so its clients go to the upstream directly. No index is near the cap today (MRI-5318:
  // the largest pypi.org one is ~3 MB), so this means the cap needs raising.
  private void LogRewriteTooLarge(Uri upstreamUri) =>
    logger.LogWarning(Event.RewriteTooLarge,
      "{UpstreamUri} is over the {MaxBodyBytes}-byte rewrite cap; stored with its upstream links", upstreamUri,
      UpstreamUrlRewrite.MaxBodyBytes);

  /// <summary>
  /// Validates the request method (only GET/HEAD are allowed), the path (no traversal, only safe
  /// characters), that the prefix is entitled to the shape asked for (see <see cref="RejectedPath"/>) and
  /// that the path resolves to a target inside the prefix's configured upstream. On a
  /// failure it writes the appropriate response (405 or 400 BAD_REQUEST) and returns <c>null</c>. Both this
  /// layer and storage middlewares (disk, S3) call it before doing any upstream/storage work so the checks
  /// are applied uniformly.
  /// </summary>
  /// <returns>The upstream URI, or <c>null</c> when the request was rejected and already answered.</returns>
  public async ValueTask<Uri?> ValidateRequestAsync(HttpContext context, RemoteServers.RemoteServer remoteServer, string? remainingPath)
  {
    // Lets Sentry fingerprint rules group upstream failures per domain: {{ tags.remote_host }}. Set here
    // because every storage middleware passes through, so disk and S3 events group alike.
    SentrySdk.ConfigureScope(scope => scope.SetTag("remote_host", remoteServer.RemoteUri.Host));

    if (!HttpMethods.IsHead(context.Request.Method) && !HttpMethods.IsGet(context.Request.Method))
    {
      await SetStatusAsync(context, CachingProxyStatus.BAD_REQUEST, CachedResponse.MethodNotAllowed);
      return null;
    }

    var requestPath = context.Request.Path.Value!;
    if (requestPath.Contains("..", StringComparison.Ordinal) || !OurGoodPathChars.IsMatch(requestPath) ||
        OurEscapedUnreserved.IsMatch(requestPath))
    {
      await SetStatusAsync(context, CachingProxyStatus.BAD_REQUEST, CachedResponse.InvalidPath);
      return null;
    }

    // Before any cache lookup or upstream fetch, and cached neither way: the verdict is about the alias,
    // not the artifact, and must not outlive the prefix gaining the profile. See RejectedPath.
    if (remoteServer.RejectionFor(requestPath) is { } rejection)
    {
      await SetStatusAsync(context, CachingProxyStatus.BAD_REQUEST, rejection.Response);
      return null;
    }

    // The remainder after the prefix is an RFC-3986 reference resolved against the upstream base, so it can
    // name a target outside this prefix: another prefix's path, another host, another scheme. GetUpstreamUri
    // returns null for every such remainder, and for a template value it cannot use, and there is no
    // upstream left to ask.
    if (remoteServer.GetUpstreamUri(remainingPath, context.Request.RouteValues) is not { } upstreamUri)
    {
      await SetStatusAsync(context, CachingProxyStatus.BAD_REQUEST, CachedResponse.InvalidPath);
      return null;
    }

    return upstreamUri;
  }

  /// <summary>
  /// The extra cache-key dimension for this request, or <c>null</c> for the usual path-only key. Only a
  /// content-negotiated rule (<see cref="CachingRule.VaryByAccept"/>) has one; it is the client's
  /// <c>Accept</c>, canonicalized so that two clients asking for the same set of media types share one
  /// entry: media types lower-cased, parameters (notably <c>q=</c>) dropped, de-duplicated and sorted.
  /// <para>Callers must fold it into every derived key — the in-memory key, the stored file name and the
  /// S3 object key — via the <c>variant</c> argument of <c>Uri.ManglePath</c>, or a client that asked for
  /// one representation could be served another's cached copy.</para>
  /// <para>A rewritten endpoint (see <see cref="UpstreamUrlRewrite.FoldIntoVariant"/>) gets one too.</para>
  /// </summary>
  public static string? GetCacheVariant(HttpContext context, CachingRule? rule)
  {
    var accept = GetAcceptVariant(context, rule);
    return RemoteServers.GetRemoteServer(context)?.UrlRewriteFor(rule, context) is { } rewrite ? rewrite.FoldIntoVariant(accept) : accept;
  }

  private static string? GetAcceptVariant(HttpContext context, CachingRule? rule)
  {
    if (rule is not { VaryByAccept: true }) return null;

    var mediaTypes = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var header in context.Request.Headers.Accept)
    {
      foreach (var range in (header ?? "").Split(','))
      {
        // Everything from the first ';' on is parameters; only the media type identifies the entry.
        var mediaType = range.Split(';', 2)[0].Trim();
        if (mediaType.Length > 0) mediaTypes.Add(mediaType.ToLowerInvariant());
      }
    }

    // An empty string, not null, when the client sent no Accept at all: that is still a distinct
    // representation request, and ManglePath keeps it distinct from "this endpoint does not vary".
    return string.Join(',', mediaTypes);
  }

  // 404 and authentication / access errors are surfaced to the client verbatim (we do not mask
  // them); every other non-success status is masked to 404. Used for both negative cache hits and
  // misses so a replayed entry returns the same status the live response did.
  //
  // 429 is relayed too. Masked, a rate-limited POM looked missing, and Maven resolves a missing POM as
  // an artifact without dependencies, so builds silently lost transitive jars; Maven and Gradle retry
  // a 429 with backoff instead.
  private static HttpStatusCode ClientFacingStatus(HttpStatusCode upstream) => upstream switch
  {
    HttpStatusCode.NotFound or
      HttpStatusCode.Unauthorized or
      HttpStatusCode.PaymentRequired or
      HttpStatusCode.Forbidden or
      HttpStatusCode.MethodNotAllowed or
      HttpStatusCode.ProxyAuthenticationRequired or
      HttpStatusCode.TooManyRequests or
      HttpStatusCode.UnavailableForLegalReasons => upstream,
    _ => HttpStatusCode.NotFound,
  };

  // Artifactory answers a SNAPSHOT path asked of a release-only repository with a 409 ("conflict in
  // the snapshot release handling policy"), not a 404. It still means "not here": a client fans a
  // resolve out over every repository on its list, so these arrive in bulk and say nothing about the
  // upstream. Masked to a 404 like any other non-success, but not worth a warning.
  private static bool IsExpectedNegative(HttpStatusCode upstream) => upstream is HttpStatusCode.Conflict;

  /// <summary>
  /// Processes a request against the given remote server: handles redirects, in-memory cache
  /// hits, the upstream request and its validation (including Content-Encoding). Writes the full
  /// response head — status, metadata headers (Content-Length, Last-Modified), representation
  /// headers (Content-Type, Content-Encoding) and the proxy bookkeeping headers — to
  /// <paramref name="context"/>. The Content-Type is the upstream's own, which both storage backends
  /// keep with the stored copy so a later HIT serves the very same one. For a successful GET the open
  /// upstream response is returned so the caller can stream and persist the body (reading its
  /// Content-Encoding off the response) and must dispose it; in every other case the request is
  /// fully handled, the response (if any) is disposed internally, and <c>null</c> is returned.
  /// </summary>
  /// <param name="writeBodyHead">Whether the head for a returned body is this method's to write. False for
  /// a caller that discards it and writes its own (the S3 backend redirects to the bucket instead), which
  /// is also what keeps such a request from being counted twice.</param>
  public async Task<HttpResponseMessage?> ProcessAsync(HttpContext context, string cacheKey, CacheDuration cacheDuration, Uri upstreamUri, UpstreamAuth? auth = null, CachingRule? rule = null, CachingProfile? profile = null, bool writeBodyHead = true)
  {
    var isHead = HttpMethods.IsHead(context.Request.Method);

    // A cached entry is replayed without re-asking the upstream, so none of them may outlive the rule's
    // freshness window - see ResponseCache.PutStatusCode. Null for an immutable path, which has no window.
    var maxCacheDuration = rule?.RefreshAfter;

    var cachedResponse = await responseCache.GetCachedStatusCode(cacheKey, context.RequestAborted);
    if (IsReplayable(cachedResponse, isHead))
    {
      if (cachedResponse.StatusCode >= HttpStatusCode.BadRequest)
        await SetStatusAsync(context, CachingProxyStatus.NEGATIVE_HIT,
          cachedResponse with { StatusCode = ClientFacingStatus(cachedResponse.StatusCode) }, rule);
      else
        await SetStatusAsync(context, CachingProxyStatus.HIT, cachedResponse, rule);
      return null;
    }

    var requestPath = context.Request.Path.Value!;
    if (myBlacklistRegex != null && myBlacklistRegex.IsMatch(requestPath))
    {
      await SetStatusAsync(context, CachingProxyStatus.BLACKLISTED, CachedResponse.Blacklisted, rule);
      return null;
    }

    // A caching profile rule may mark a path as always-redirected: it is bounced to the origin with
    // 307 (RedirectKeepVerb) instead of being cached. This holds for authenticated upstreams too: a
    // 307 preserves the method and the client reuses its own credentials for the origin, so there is
    // no need to proxy these through (which would wrongly cache dynamic/non-cacheable content for
    // protected sources). With no matching rule the path is cached, never redirected.
    //
    // The query string rides along, and only here. Every endpoint that gets a Redirect rule is
    // query-shaped - npm's search and security audit, an OCI _catalog page - and the routed path does not
    // carry one, so a Location built from the path alone asks for an unfiltered search and the first page
    // of a catalogue whatever the client wanted, with a 307 and no error to show for it. Safe here and
    // not on a cached path because nothing is keyed on it: the response is written straight out and a 307
    // is not cacheable by default. And it cannot move the target - GetUpstreamUri has already pinned
    // scheme, host and path, none of which a query reaches. Minus the redirector's cr_exp/cr_sig: those
    // are a credential for us, and sending them on would both hand our signature to the origin and leave
    // it replayable here until it expires.
    if (rule is { Redirect: true })
    {
      await SetStatusAsync(context, CachingProxyStatus.ALWAYS_REDIRECT,
        new CachedResponse(HttpStatusCode.RedirectKeepVerb, new HeaderDictionary())
        {
          Headers =
          {
            Location =
              $"{upstreamUri}{RedirectSignatureAuthenticationHandler.QueryWithoutSignatureParams(context.Request)}"
          }
        }, rule);
      return null;
    }

    logger.LogDebug("Downloading from {UpstreamUri}", upstreamUri);

    using var request = new HttpRequestMessage(isHead ? HttpMethod.Head : HttpMethod.Get, upstreamUri);
    ForwardAccept(context, request, rule);

    HttpResponseMessage response;
    try
    {
      var credentials = authProvider != null && auth != null ?
        await authProvider.GetAuthorizationHeaderAsync(auth, context.RequestAborted) : null;
      response = await SendAsync(request, upstreamUri, auth, profile, credentials, context.RequestAborted);
      if (profile is { Oci: true })
        pendingUpstreams.Resolved(cacheKey);
    }
    catch (OperationCanceledException canceledException)
    {
      if (canceledException.CancellationToken == context.RequestAborted) throw;

      // Canceled by internal token means timeout

      if (profile is { Oci: true } && pendingUpstreams.KeepWaiting(cacheKey))
      {
        logger.LogInformation(Event.UpstreamPending, "No answer from {UpstreamUri} in time; sending the client back to ask again", upstreamUri);
        await RedirectToSelfAsync(context, rule);
        return null;
      }

      logger.LogWarning(Event.Timeout, "Timeout requesting {UpstreamUri}", upstreamUri);

      var entry = await responseCache.PutStatusCode(cacheKey, HttpStatusCode.GatewayTimeout, cacheDuration, context.RequestAborted, maxCacheDuration);
      await SetStatusAsync(context, CachingProxyStatus.NEGATIVE_MISS, entry with { StatusCode = HttpStatusCode.NotFound }, rule);
      return null;
    }
    catch (InvalidOperationException e)
    {
      return await InternalServerError(context, Event.RemoteProxy, "Remote proxy error", e);
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Exception requesting {UpstreamUri}: {Message}", upstreamUri, e.Message);

      var entry = await responseCache.PutStatusCode(cacheKey, HttpStatusCode.ServiceUnavailable, cacheDuration, context.RequestAborted, maxCacheDuration);
      await SetStatusAsync(context, CachingProxyStatus.NEGATIVE_MISS, entry with { StatusCode = HttpStatusCode.NotFound }, rule);
      return null;
    }

    var transferOwnership = false;
    try
    {
      if (!response.IsSuccessStatusCode)
      {
        var negative = new CachedResponse(response.StatusCode, new HeaderDictionary());
        // Tells the client when to ask again. A 429 is not cached unless a CacheDuration says otherwise, so
        // this is the live value.
        if (response.StatusCode == HttpStatusCode.TooManyRequests && response.Headers.RetryAfter is { } retryAfter)
          negative.Headers.RetryAfter = retryAfter.ToString();
        var entry = await responseCache.PutStatusCode(cacheKey, negative, cacheDuration, context.RequestAborted, maxCacheDuration);
        if (ClientFacingStatus(response.StatusCode) is var statusCode && statusCode != response.StatusCode)
        {
          entry = entry with { StatusCode = statusCode };
        }
        switch (statusCode)
        {
          case HttpStatusCode.TooManyRequests:
          case HttpStatusCode.NotFound when statusCode != response.StatusCode && !IsExpectedNegative(response.StatusCode):
          case not HttpStatusCode.NotFound when auth != null:
            logger.LogWarning(Event.NegativeMiss(response.StatusCode),
              "Non-success requesting {UpstreamUri}: {StatusCode}", upstreamUri, response.StatusCode);
            break;
        }

        await SetStatusAsync(context, CachingProxyStatus.NEGATIVE_MISS, entry, rule);
        return null;
      }

      switch (ValidateContentEncoding(response, out var contentEncoding))
      {
        case ContentEncodingValidation.Multiple:
          return await InternalServerError(context, Event.MultipleContentTypes,
            $"{upstreamUri} returned multiple Content-Encoding which is not allowed: {string.Join(", ", response.Content.Headers.ContentEncoding)}");
        case ContentEncodingValidation.Unsupported:
          return await InternalServerError(context, Event.NotSupportedContentType,
            $"{upstreamUri} returned Content-Encoding '{contentEncoding}' which is not supported");
      }

      var rewrite = RemoteServers.GetRemoteServer(context)?.UrlRewriteFor(rule, context);
      if (rewrite != null && !isHead)
      {
        try
        {
          if (!await rewrite.ApplyAsync(response, IdleReadTimeout, context.RequestAborted))
            LogRewriteTooLarge(upstreamUri);
        }
        catch (Exception e) when (!context.RequestAborted.IsCancellationRequested)
        {
          // The head is not written yet, so this is still a transport failure like the ones above.
          logger.LogWarning(e, "Exception reading {UpstreamUri} to rewrite it: {Message}", upstreamUri, e.Message);
          var entry = await responseCache.PutStatusCode(cacheKey, HttpStatusCode.ServiceUnavailable, cacheDuration, context.RequestAborted, maxCacheDuration);
          await SetStatusAsync(context, CachingProxyStatus.NEGATIVE_MISS, entry with { StatusCode = HttpStatusCode.NotFound }, rule);
          return null;
        }
      }

      var responseEntry = BodyHead(response);

      if (isHead)
      {
        // The upstream's length and validators describe the body before rewriting.
        if (rewrite != null)
        {
          responseEntry.Headers.ContentLength = null;
          responseEntry.Headers.ETag = default;
          responseEntry.Headers.LastModified = default;
        }

        await SetStatusAsync(context, CachingProxyStatus.MISS,
          await responseCache.PutStatusCode(cacheKey, responseEntry, cacheDuration, context.RequestAborted, maxCacheDuration), rule);
        return null;
      }

      // The head for a body the caller streams itself, so the caller's transfer is what counts the bytes it
      // relays. And not written at all for a caller that replaces it (the S3 backend Clear()s it and sends
      // a redirect), which would otherwise report the same request twice.
      if (writeBodyHead)
        await SetStatusAsync(context, CachingProxyStatus.MISS, responseEntry, rule, countContentBytes: false);
      transferOwnership = true;
      return response;
    }
    finally
    {
      if (!transferOwnership) response.Dispose();
    }
  }


  /// <summary>
  /// Revalidates a stale stored copy against the upstream with a conditional GET. Unlike
  /// <see cref="ProcessAsync"/>, this never writes a negative cache entry and never touches the
  /// response on <paramref name="context"/>; the caller decides what to serve from the outcome:
  /// <list type="bullet">
  /// <item><c>304 Not Modified</c> → <see cref="RevalidationOutcome.NotModified"/> (keep the stored copy).</item>
  /// <item><c>404</c> → <see cref="RevalidationOutcome.Gone"/> (delete the stored copy).</item>
  /// <item>a <c>2xx</c> with a storable Content-Encoding → <see cref="RevalidationOutcome.Replaced"/>;
  /// the open response is returned for the caller to stream/store and <b>must be disposed</b>.</item>
  /// <item>anything else (other status, timeout, network error, unsupported encoding) →
  /// <see cref="RevalidationOutcome.UpstreamError"/> (serve the stale copy as-is).</item>
  /// </list>
  /// </summary>
  public async Task<RevalidationResult> RevalidateAsync(HttpContext context, Uri upstreamUri,
    string? etag, DateTimeOffset? lastModified, UpstreamAuth? auth, CachingRule? rule, CachingProfile? profile,
    CancellationToken cancellationToken)
  {
    logger.LogDebug("Revalidating {UpstreamUri}", upstreamUri);

    using var request = new HttpRequestMessage(HttpMethod.Get, upstreamUri);
    if (!string.IsNullOrEmpty(etag) && EntityTagHeaderValue.TryParse(etag, out var parsedEtag))
      request.Headers.IfNoneMatch.Add(parsedEtag);
    if (lastModified.HasValue)
      request.Headers.IfModifiedSince = lastModified.Value;
    // The same Accept as the original fetch, or the upstream could answer 304 for — or replace the entry
    // with — a representation other than the one this cache entry holds.
    ForwardAccept(context, request, rule);

    HttpResponseMessage response;
    try
    {
      var credentials = authProvider != null && auth != null ?
        await authProvider.GetAuthorizationHeaderAsync(auth, cancellationToken) : null;
      response = await SendAsync(request, upstreamUri, auth, profile, credentials, cancellationToken);
    }
    catch (OperationCanceledException canceledException)
    {
      if (canceledException.CancellationToken == context.RequestAborted) throw;
      // Canceled by the internal token means a timeout: keep and serve the stale copy.
      logger.LogWarning(Event.Timeout, "Timeout revalidating {UpstreamUri}; serving stale", upstreamUri);
      return new RevalidationResult(RevalidationOutcome.UpstreamError);
    }
    catch (Exception e)
    {
      logger.LogWarning(e, "Exception revalidating {UpstreamUri}: {Message}; serving stale", upstreamUri, e.Message);
      return new RevalidationResult(RevalidationOutcome.UpstreamError);
    }

    var transferOwnership = false;
    try
    {
      switch (response.StatusCode)
      {
        case HttpStatusCode.NotModified:
          return new RevalidationResult(RevalidationOutcome.NotModified);
        case HttpStatusCode.NotFound:
          return new RevalidationResult(RevalidationOutcome.Gone);
      }

      if (!response.IsSuccessStatusCode)
      {
        if (!IsExpectedNegative(response.StatusCode))
          logger.LogWarning(Event.NegativeMiss(response.StatusCode),
            "Non-success revalidating {UpstreamUri}: {StatusCode}; serving stale", upstreamUri, response.StatusCode);
        return new RevalidationResult(RevalidationOutcome.UpstreamError);
      }

      if (ValidateContentEncoding(response, out var contentEncoding) != ContentEncodingValidation.Ok)
      {
        logger.LogWarning(Event.NotSupportedContentType,
          "Unsupported Content-Encoding '{ContentEncoding}' revalidating {UpstreamUri}; serving stale", contentEncoding, upstreamUri);
        return new RevalidationResult(RevalidationOutcome.UpstreamError);
      }

      if (RemoteServers.GetRemoteServer(context)?.UrlRewriteFor(rule, context) is { } rewrite)
      {
        try
        {
          if (!await rewrite.ApplyAsync(response, IdleReadTimeout, cancellationToken))
            LogRewriteTooLarge(upstreamUri);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
          logger.LogWarning(e, "Exception reading {UpstreamUri} to rewrite it: {Message}; serving stale", upstreamUri, e.Message);
          return new RevalidationResult(RevalidationOutcome.UpstreamError);
        }
      }

      transferOwnership = true;
      return new RevalidationResult(RevalidationOutcome.Replaced, response);
    }
    finally
    {
      if (!transferOwnership) response.Dispose();
    }
  }

  // Forwards the client's Accept, but only for a content-negotiated endpoint whose cache key includes it
  // (see GetCacheVariant). Everywhere else the request deliberately carries no client headers: one
  // client's Accept would otherwise pick the representation that every later client is served from the
  // single, Accept-blind cache entry.
  private static void ForwardAccept(HttpContext context, HttpRequestMessage request, CachingRule? rule)
  {
    if (rule is not { VaryByAccept: true }) return;

    foreach (var value in context.Request.Headers.Accept)
    {
      // TryAddWithoutValidation: an OCI client's Accept is a long list of vnd.* types, and we are
      // relaying it verbatim rather than reinterpreting it.
      if (!string.IsNullOrEmpty(value)) request.Headers.TryAddWithoutValidation("Accept", value);
    }
  }

  /// <summary>
  /// Sends an upstream request with <paramref name="credentials"/> as its <c>Authorization</c>, adding the
  /// OCI registry token dance for profiles that ask for it (see <see cref="CachingProfile.Oci"/>). Every
  /// other upstream goes out with the header as given.
  /// <para><b>An OCI registry never sees the credentials themselves.</b> A registry takes an account at the
  /// token endpoint its challenge names, not on <c>/v2/…</c>, so the account goes there (subject to
  /// <see cref="RegistryTokenProvider.MayForwardCredentials"/>) and the only thing this request ever
  /// carries is a minted token. Offering the account to the registry as well would hand a long-lived
  /// credential to an endpoint that has no use for it.</para>
  /// <para>Two paths. Steady state: this repository's challenge is already known, so a token is attached
  /// up front and no 401 is paid. First contact: the request goes out unauthenticated, the registry's 401
  /// carries the challenge, we mint a token for it, remember the challenge for next time and retry —
  /// <b>once</b>, so a registry that keeps answering 401 (genuinely unauthorized, wrong service account)
  /// has that answer relayed instead of being retried in a loop.</para>
  /// </summary>
  private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Uri upstreamUri,
    UpstreamAuth? auth, CachingProfile? profile, AuthenticationHeaderValue? credentials,
    CancellationToken cancellationToken)
  {
    if (registryTokenProvider == null || profile is not { Oci: true })
    {
      // A virtual-hosted S3 upstream is signed as our own AWS identity, so a private bucket that grants it read
      // access needs no credential of its own (see S3RequestSigner). An UpstreamAuth entry still wins.
      if (credentials == null && s3Signer != null && S3Bucket.FromUri(upstreamUri) is { } bucket)
        await s3Signer.SignAsync(request, bucket, cancellationToken);
      else
        request.Headers.Authorization = credentials;
      return await httpClient.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    if (await registryTokenProvider.GetRememberedChallengeAsync(upstreamUri, cancellationToken) is { } known &&
        await registryTokenProvider.GetTokenAsync(known, upstreamUri, auth, credentials, cancellationToken) is { } cached)
      request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", cached);

    var response = await httpClient.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    // After a followed redirect this is the redirect target's response, and so is its challenge: answering
    // it would mint a token with our credential for whatever scope that host names, and the retry below
    // would hand it the token. Only the upstream's own challenge is ours to answer (MRI-6098).
    if (response.StatusCode != HttpStatusCode.Unauthorized || !AnsweredByUpstream(response, upstreamUri) ||
        RegistryTokenProvider.TryParseChallenge(response, upstreamUri) is not { } challenge)
      return response;

    var token = await registryTokenProvider.GetTokenAsync(challenge, upstreamUri, auth, credentials, cancellationToken);
    if (token == null)
      return response;

    using (response)
    {
      // Only remembered once a token was actually obtained, so a bogus challenge cannot poison the
      // preemptive path for this repository.
      await registryTokenProvider.RememberChallengeAsync(upstreamUri, challenge, cancellationToken);

      using var retry = CloneForRetry(request);
      retry.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
      return await httpClient.Client.SendAsync(retry, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }
  }

  private static bool AnsweredByUpstream(HttpResponseMessage response, Uri upstreamUri) =>
    response.RequestMessage?.RequestUri is { } answered &&
    string.Equals(answered.Scheme, upstreamUri.Scheme, StringComparison.Ordinal) &&
    string.Equals(answered.Host, upstreamUri.Host, StringComparison.OrdinalIgnoreCase) &&
    answered.Port == upstreamUri.Port;

  // An HttpRequestMessage cannot be re-sent, so a retry needs a copy. Carries over the conditional
  // revalidation headers and the forwarded Accept, but not the Authorization the caller is replacing.
  private static HttpRequestMessage CloneForRetry(HttpRequestMessage request)
  {
    var clone = new HttpRequestMessage(request.Method, request.RequestUri);
    foreach (var (name, values) in request.Headers)
    {
      if (!string.Equals(name, "Authorization", StringComparison.OrdinalIgnoreCase))
        clone.Headers.TryAddWithoutValidation(name, values);
    }

    return clone;
  }

  private enum ContentEncodingValidation { Ok, Multiple, Unsupported }

  // Only an absent or a single "gzip" Content-Encoding is storable (the disk and S3 backends keep
  // just plain and gzip variants). Reports the normalized encoding (null = none) via the out param.
  private static ContentEncodingValidation ValidateContentEncoding(HttpResponseMessage response, out string? contentEncoding)
  {
    var headers = response.Content.Headers.ContentEncoding;
    if (headers.Count > 1)
    {
      contentEncoding = null;
      return ContentEncodingValidation.Multiple;
    }

    contentEncoding = headers.Count == 0 ? null : headers.Single();
    return contentEncoding is null or "gzip" ? ContentEncodingValidation.Ok : ContentEncodingValidation.Unsupported;
  }

  /// <summary>
  /// Writes a cached head as the response and reports it, counting the content it delivers.
  /// </summary>
  /// <param name="countContentBytes">Pass false for a head that only announces a body still to be
  /// transferred: what it declares is what the upstream said, not what goes out to the client (and a
  /// chunked upstream declares nothing at all), so the transfer reports the bytes itself once they have
  /// gone - see <see cref="AddContentBytes"/>. The request is still counted here, exactly once.</param>
  public async ValueTask SetStatusAsync(HttpContext context, CachingProxyStatus status, CachedResponse response,
    CachingRule? rule = null, bool countContentBytes = true)
  {
    SetStatusHeader(context, status, rule, countContentBytes ? ContentLengthOf(response) : null);

    // A body relayed from an upstream that declared no length (GAR sends small files chunked) goes out chunked.
    // Strict clients (IntelliJ's JarHttpDownloader) reject that, and CloudFront would replay it for a year.
    // Keep it out of downstream caches; the next request is served off the stored copy, with its length.
    var relaysUnsizedBody = status is CachingProxyStatus.MISS or CachingProxyStatus.REVALIDATED &&
                            response.Body == null && response.Headers.ContentLength == null;
    await response.InvokeAsync(context, rule, relaysUnsizedBody);
  }

  /// <summary>
  /// Whether <see cref="ProcessAsync"/> answers with <paramref name="cached"/> rather than asking the upstream. The
  /// caller decides whether the key includes the HTTP method (the S3 backend does so to keep a large object's HEAD
  /// metadata distinct from its GET redirect), so such a redirect only ever replays for the same verb it was stored
  /// under. The redirect Location itself is verb-agnostic (the S3 backend signs it on the fly per request). A cached
  /// 2xx is replayed when it carries the full body (the S3 backend inlines small objects into the cache) or when the
  /// request is a HEAD (which needs only the metadata); a bodyless 2xx is never replayed to a GET, whose body lives
  /// on disk/S3 instead.
  /// </summary>
  public static bool IsReplayable([NotNullWhen(true)] CachedResponse? cached, bool isHead) =>
    cached?.StatusCode >= HttpStatusCode.MultipleChoices ||
    cached?.StatusCode >= HttpStatusCode.OK && (isHead || cached.Body != null);

  /// <summary>
  /// Whether a client of <paramref name="profile"/> may get <see cref="RedirectToSelfAsync"/>. Docker follows it as
  /// a new request. Gradle runs Apache HttpClient with circular redirects refused: it throws
  /// CircularRedirectException on a Location it has already been sent to, which through the redirector is the
  /// very first redirect to self.
  /// </summary>
  public static bool FollowsSelfRedirects(CachingProfile? profile) => profile is { Oci: true };

  /// <summary>
  /// Whether this request may get <see cref="RedirectToSelfAsync"/> once it has queued for its budget. Outside OCI
  /// only a GET: the TeamCity agent's HEAD takes nothing but a 200.
  /// </summary>
  public static bool MayBeSentBack(HttpContext context, RemoteServers.RemoteServer server, DateTimeOffset now) =>
    FollowsSelfRedirects(server.Profile) ||
    server.SelfRedirectWhileSignatureLasts is { } atLeast && HttpMethods.IsGet(context.Request.Method) &&
    RedirectSignatureAuthenticationHandler.TimeLeft(context.Request, now) >= atLeast;

  /// <summary>
  /// Answers a request that went around its key lock (see <see cref="KeyLockState.Bypass"/>) straight from the
  /// upstream, storing nothing. Only the permit holder probes or writes the store: that keeps the S3 work per
  /// prefix within the partition lock, and a fill nobody tracks can neither duplicate the holder's upload nor
  /// publish its body under the holder's metadata. A negative answer is still cached, as for any request.
  /// </summary>
  public async Task RelayWithoutStoringAsync(HttpContext context, string cacheKey, CacheDuration cacheDuration,
    Uri upstreamUri, UpstreamAuth? auth, CachingRule? rule, CachingProfile? profile)
  {
    using var response = await ProcessAsync(context, cacheKey, cacheDuration, upstreamUri, auth, rule, profile);
    if (response == null)
      return;

    var contentLength = response.Content.Headers.ContentLength;
    try
    {
      await using var source = await response.Content.ReadAsStreamAsync(context.RequestAborted);
      var relayed = await UpstreamBody.CopyAsync(source, context.Response.Body, null, null, IdleReadTimeout, context.RequestAborted);
      if (contentLength != null && relayed != contentLength)
      {
        logger.LogWarning(Event.NotMatchedContentLength, "Expected {ContentLength} bytes from Content-Length, but relayed {Length}: {RequestPath}",
          contentLength, relayed, context.Request.Path);
        context.Abort();
        return;
      }
      AddContentBytes(context, CachingProxyStatus.MISS, relayed);
    }
    catch (IncompleteUpstreamBodyException e)
    {
      logger.LogWarning(Event.IncompleteUpstreamBody, "Aborting {RequestPath}: {Reason}", context.Request.Path, e.Message);
      context.Abort();
    }
  }

  /// <summary>
  /// Sends the client back to the URL it asked for, so it asks again with its header timer reset (see
  /// <see cref="OciPendingUpstreams"/>). The query rides along: the redirector's signature covers it, so the next
  /// request authenticates like this one, until the signature expires. Relative, so it stays on whichever host
  /// the client reached us by, CloudFront included. no-store: it answers about this moment, and an edge that kept
  /// it would loop every client until it expired.
  /// </summary>
  public ValueTask RedirectToSelfAsync(HttpContext context, CachingRule? rule) =>
    SetStatusAsync(context, CachingProxyStatus.UPSTREAM_PENDING,
      new CachedResponse(HttpStatusCode.RedirectKeepVerb, new HeaderDictionary())
      {
        Headers =
        {
          Location = RequestTarget(context),
          CacheControl = "no-store",
        }
      }, rule);

  // As it arrived: the signature covers the client's own escaping, and "%28" would be encoded back as "(".
  // Not a target that starts with "//", which a Location would read as another host.
  private static string RequestTarget(HttpContext context) =>
    context.Features.Get<IHttpRequestFeature>()?.RawTarget is ['/', not ('/' or '\\'), ..] rawTarget
      ? rawTarget
      : UriHelper.GetEncodedPathAndQuery(context.Request);

  // The size of the content a cached head stands for. A redirect describes something it does not carry, so
  // it states that size on an internal header instead (see S3CachingMiddleware.RedirectToBucket); anything
  // else describes its own body with a Content-Length.
  private static long? ContentLengthOf(CachedResponse response)
  {
    if (response.Headers.TryGetValue(CachingProxyConstants.CachedContentLengthHeader, out var values) &&
        values.Count > 0 && HeaderUtilities.TryParseNonNegativeInt64(values[0], out long cachedContentLength))
      return cachedContentLength;

    return response.Headers.ContentLength;
  }

  /// <summary>
  /// The head for a MISS body whose bytes the caller relays itself, so the caller reports what it
  /// actually moved with <see cref="AddContentBytes"/>. Public for a caller that asked
  /// <see cref="ProcessAsync"/> not to write this head because it did not yet know whether it would
  /// stream the body or replace the response (see <c>S3CachingMiddleware</c>, which decides on the
  /// object's size): the head has to come out identical either way.
  /// </summary>
  public ValueTask WriteBodyHeadAsync(HttpContext context, HttpResponseMessage response, CachingRule? rule) =>
    SetStatusAsync(context, CachingProxyStatus.MISS, BodyHead(response), rule, countContentBytes: false);

  // An upstream that sends no Content-Type at all falls back to octet-stream rather than to no header, so
  // a MISS and every later HIT (which reads it back off the stored copy, where "absent" is
  // indistinguishable from "never sent") agree on what the bytes are.
  private static CachedResponse BodyHead(HttpResponseMessage response) => new(response)
  {
    Headers =
    {
      ContentType = response.Content.Headers.ContentType?.ToString() ?? MediaTypeNames.Application.Octet,
    }
  };

  /// <summary>
  /// Reports the content bytes a response delivered, for a head written earlier with
  /// <c>countContentBytes: false</c> or with none of its own (see <c>CachingProxy.ServeFileAsync</c>). The
  /// status must be the one that head reported, or the bytes land on a series no request counted.
  /// </summary>
  public void AddContentBytes(HttpContext context, CachingProxyStatus status, long bytes)
  {
    // The same rule the head path applies below, and it has to hold here too: a HEAD sends no body whatever
    // was written for it, since the framework declares the length and discards the writes. So a HEAD that
    // streamed a replacement through to disk, or was answered off a stored copy, delivered none of it.
    if (HttpMethods.IsHead(context.Request.Method)) return;

    metrics.AddContentBytes(status, RemoteServers.GetRemoteServer(context)?.ProfileName,
      context.User.Identity?.IsAuthenticated == true, bytes);
  }

  public void SetStatusHeader(HttpContext context, CachingProxyStatus status, CachingRule? cachingRule, long? cachedContentLength)
  {
    context.Response.Headers[CachingProxyConstants.StatusHeader] = status.ToString();

    // Announces the content negotiation downstream: <c>Vary: Accept</c> for a rule whose entries are keyed
    // by <c>Accept</c> (see <see cref="GetCacheVariant"/>), nothing at all for any other path.
    if (cachingRule is { VaryByAccept: true })
      context.Response.Headers.Vary = HeaderNames.Accept;

    // A HEAD describes a body it does not send: its Content-Length is the size of an entity the client
    // still has to fetch, so no content went out - and an OCI client HEADs nearly every blob and manifest
    // it pulls, so that is not a rounding error.
    if (HttpMethods.IsHead(context.Request.Method))
      cachedContentLength = null;
    // Both extra dimensions are read off the request here rather than passed in, so the call sites that
    // report a status stay untouched. Routing runs before either storage middleware, and every path here is
    // behind a GetRemoteServer gate, so the prefix is present even on the BAD_REQUEST paths above.
    //
    // Authenticated from context.User, not from whether the prefix carries an AuthorizeAttribute: an un-gated
    // prefix still authenticates a request that happens to arrive with a valid credential. This is the same
    // expression that picks Cache-Control private over public (see ResponseCache.GetCachingHeader), so the
    // label cannot disagree with the response it counts.
    metrics.IncrementRequests(status,
      RemoteServers.GetRemoteServer(context)?.ProfileName,
      context.User.Identity?.IsAuthenticated == true,
      cachedContentLength);
  }

  private async Task<HttpResponseMessage?> InternalServerError(HttpContext context, EventId eventId, string message, Exception? exception = null)
  {
    logger.LogError(eventId, exception, "{Message}", message);
    // return 503 Service Unavailable, since the client will most likely not retry it with 5xx error codes
    context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
    context.Response.ContentType = MediaTypeNames.Text.Plain;
    await context.Response.WriteAsync(message);
    return null;
  }
}

public enum RevalidationOutcome
{
  /// <summary>Upstream returned a new representation (2xx); the stored copy must be replaced.</summary>
  Replaced,
  /// <summary>Upstream returned 304; the stored copy is still valid and should be kept.</summary>
  NotModified,
  /// <summary>Upstream returned 404; the stored copy should be deleted.</summary>
  Gone,
  /// <summary>Upstream could not be reached or returned another error; serve the stale copy.</summary>
  UpstreamError,
}

/// <summary>
/// Result of <see cref="RemoteProxy.RevalidateAsync"/>. <see cref="Response"/> is non-null and open
/// only for <see cref="RevalidationOutcome.Replaced"/>, and the caller must dispose it.
/// </summary>
public sealed record RevalidationResult(RevalidationOutcome Outcome, HttpResponseMessage? Response = null);
