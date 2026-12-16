using System;
using System.Collections.Generic;
using System.IO;

namespace JetBrains.CachingProxy;

public class CachingProxyConfig
{
  public record S3Config(string? BucketName = null, bool SignedLinks = false)
  {
    // Lifetime of a presigned redirect link. The link is (re)signed on every request that serves the
    // redirect (including cache HITs), so it only needs to outlive a single client's redirect-follow,
    // not the cached redirect entry — a short TTL is both sufficient and safe.
    public TimeSpan SignedLinkTTL { get; init; } = TimeSpan.FromMinutes(10);

    // Objects whose body fits within this many bytes are probed in a single ranged GET and served
    // inline (200 + body, cached in L1/L2); larger objects are redirected to S3. Raising it trades
    // more probe bandwidth and cache footprint for fewer client round-trips on small/medium artifacts
    // (e.g. dependency metadata). Hosts have ample RAM headroom; the cost dimension is the L2 cache.
    public int InlineThresholdBytes { get; init; } = 32 * 1024;

    // Objects this big or bigger are stored with a multipart upload, smaller ones with a single
    // PutObject. 100 MiB is S3's own guidance ("it's a best practice to use multipart upload for
    // objects that are 100 MB or larger"), in the binary units the rest of this file uses; the hard
    // constraint is only that it stay at or below the 5 GiB a single PUT accepts, since above that the
    // PUT is refused outright (MRI-5371).
    //
    // It doubles as the threshold for streaming: an object this big is relayed to the client as its
    // parts go up, rather than being stored in full before the response starts (see
    // S3CachingMiddleware.StreamAndStoreAsync). So lowering it also moves a first fetch's egress from
    // S3 to the proxy, and raising it puts slow objects back at risk of a load balancer's idle timeout.
    public long MultipartThresholdBytes { get; init; } = 100L * 1024 * 1024;

    // Part size floor for a multipart upload. One part is buffered in memory at a time, so this is the
    // per-upload memory cost for any object up to 10,000 parts of this size (~156 GiB); past that
    // S3CachingMiddleware.PartSizeFor grows the part instead. S3 requires every part but the last to be
    // at least 5 MiB, so do not take this below that outside tests.
    public int MultipartPartSizeBytes { get; init; } = 16 * 1024 * 1024;

    // Storage class every write sets (e.g. INTELLIGENT_TIERING), so no lifecycle transition is billed
    // per object. Null leaves it to S3: STANDARD, also for the revalidation self-copy.
    public string? StorageClass { get; init; }
  }

  // Disk mode only: content-addressed deduplication of stored bodies (see ContentStore). The same bytes
  // reached under several URLs - one archive mirrored to two hosts, one jar in a dozen Maven repositories -
  // are kept once, under cas/ in LocalCachePath, and every URL's cache file is a hard link to that copy.
  public record ContentStoreConfig
  {
    // Off keeps every body as its own file, exactly as before. On is still subject to a startup probe:
    // a cache volume that cannot hard-link (FAT, some network or FUSE mounts) turns it off by itself.
    public bool Enabled { get; init; } = true;

    // Smaller bodies are stored unshared. Measured on a production cache: bodies under 64 KiB were ~80% of
    // the files but held ~0.5% of the duplicated bytes, while every shared body costs a second name under
    // cas/ that cleanup has to walk. 0 shares every non-empty body; an empty one is never shared.
    public long MinSizeBytes { get; init; } = 64 * 1024;
  }

  public record RedisConfig(string? ConnectionString = null)
  {
    // Optional key prefix, useful when several apps share one Redis instance.
    public string? InstanceName { get; init; }
  }

  // Inbound credentials the proxy accepts for a gated prefix. Two independent mechanisms, either of
  // which may be configured alone:
  //
  //  * client JWT bearer tokens (Issuer/Audiences/JwksUrl below) - issuer, audience and lifetime are
  //    validated explicitly; the token-signing public keys are fetched from a JSON Web Key Set (JWKS)
  //    endpoint (e.g. https://jetbrains.team/oauth/jwks.json) and cached/refreshed automatically, so key
  //    rotation needs no redeploy. Any JWKS key type (RSA/EC) is accepted.
  //  * RedirectSignature - the HMAC on a redirect the cache-redirector already authorized.
  //
  // The deployed configuration sets only RedirectSignature: a client JWT is validated by the redirector
  // alone, which is the only layer that sees one on the common redirected path and the only one that can
  // check it against Space for revocation. Leaving the JWT parameters unset here keeps the proxy from
  // accepting a credential it could only validate offline, i.e. one Space has since withdrawn.
  public record InboundAuthConfig
  {
    // All three or none: with none set the JWT scheme is not registered at all (see
    // AuthExtensions.AddInboundAuth) and a signed redirect is the only credential the proxy accepts.
    public string? Issuer { get; init; }
    public string[]? Audiences { get; init; }
    public Uri? JwksUrl { get; init; }

    // Whether tokens must carry an 'exp' claim. Default true (any token without an expiration is
    // rejected). Set false to accept non-expiring tokens such as JetBrains hub permanent tokens; a
    // token that does carry exp/nbf is still validated against them. Trade-off: a leaked non-expiring
    // token stays valid until the signing key rotates or it is revoked at the issuer (not checked here).
    // Ignored unless the JWT parameters above are set.
    public bool RequireExpiration { get; init; } = true;

    // HMAC signature validation for redirects issued by the cache-redirector. When the redirector
    // hands a client a signed 307 to this proxy, the client follows it to a different host, so the
    // client JWT (Authorization header) is dropped by HTTP clients on the cross-host hop. The
    // redirector instead proves the request was authorized by appending cr_exp/cr_sig query
    // parameters signed with a key shared out-of-band (see the cache-redirector repo's auth.lua).
    // Null by default, in which case a client JWT is the only credential that authorizes a prefix.
    public RedirectSignatureConfig? RedirectSignature { get; init; }

    // Whether to register the client-JWT scheme. Any one of the three parameters means "JWT expected",
    // so a half-filled section (an unresolved secret reference, a dropped env var) is a startup error
    // rather than a silent downgrade to signature-only.
    public bool ValidatesJwt => Issuer != null || Audiences != null || JwksUrl != null;
  }

  // Shared-secret HMAC verification of cache-redirector signed links. The signature covers the
  // request line (path + query, minus the cr_exp/cr_sig parameters themselves) plus the expiry, so a
  // signed URL authorizes exactly one path until it expires and cannot be replayed against another.
  public record RedirectSignatureConfig
  {
    // The HMAC-SHA256 key(s), shared out-of-band with the redirector (its CR_SIGNING_KEY). Same value,
    // duplicated across the two AWS accounts (see the redirector repo's README).
    //
    // One or more whitespace-separated keys: a signature verifies if it matches any of them, while the
    // redirector signs with the first. That overlap is what makes rotation a rolling change instead of a
    // flag day. Both sides parse the value identically, so the same string goes to both accounts, and a
    // lone key is a one-element ring. See RedirectSignatureKeyRing and the redirector repo's
    // docs/design/MRI-3622-private-caching-proxy.md.
    public string? Key { get; init; }

    // ECDSA P-256 public keys, base64 of the SubjectPublicKeyInfo DER, whitespace-separated. Same ring
    // semantics as Key, and the two are accepted together while the redirector moves from one to the
    // other. Not a secret: see RedirectSignaturePublicKeyRing.
    public string? PublicKeys { get; init; }

    // MRI-5563: ECDSA P-256 public keys of other signers - the TeamCity buildserver proxies - that sign
    // redirects in the very same format, but are honoured only under their own Prefixes. A leak of one such
    // key pair then reads nothing outside those prefixes. Additive: Key or PublicKeys, the redirector's ring,
    // is still required. Bound from e.g.
    //   InboundAuth__RedirectSignature__ScopedPublicKeys__0__PublicKey=<base64 SubjectPublicKeyInfo DER>
    //   InboundAuth__RedirectSignature__ScopedPublicKeys__0__Prefixes__0=/teamcity-artifacts/
    // See RedirectSignatureScopedPublicKeys.
    public ScopedPublicKeyConfig[]? ScopedPublicKeys { get; init; }

    // Reject correctly signed URLs that claim an unexpectedly distant expiry. This limits replay if a
    // redirect URL leaks and prevents a buggy redirector from accidentally minting effectively permanent
    // credentials. ClockSkew is applied in addition to this lifetime at validation time.
    public TimeSpan MaxLifetime { get; init; } = TimeSpan.FromMinutes(10);

    // Tolerance for clock drift between the redirector (which stamps cr_exp) and this proxy when
    // checking expiry. The signature lifetime itself is chosen by the redirector.
    public TimeSpan ClockSkew { get; init; } = TimeSpan.FromSeconds(30);
  }

  // One RedirectSignatureConfig.ScopedPublicKeys entry (MRI-5563): a single public key, and the inbound path
  // prefixes (each starting and ending with '/', e.g. "/teamcity-artifacts/") a signature by it may open.
  public record ScopedPublicKeyConfig
  {
    // Base64 of the SubjectPublicKeyInfo DER, exactly one key: rotate by adding a second entry.
    public string? PublicKey { get; init; }

    public string[]? Prefixes { get; init; }
  }

  public CachingProxyPrefix[] Prefixes { get; init; } = [];

  // OAuth client-credentials auth for private upstreams, matched to each prefix by longest URL
  // prefix (see RemoteServers). Empty by default: upstreams without a matching entry are requested
  // unauthenticated, exactly as before.
  public Dictionary<string, UpstreamAuth> UpstreamAuth { get; init; } = new();

  // Inbound JWT bearer validation, applied to every prefix whose upstream requires auth (i.e. has a
  // matching UpstreamAuth entry — see RemoteServers). Null by default: no inbound auth, every prefix
  // stays public, exactly as before.
  public InboundAuthConfig? InboundAuth { get; init; }

  public S3Config? S3 { get; init; }

  // Whether responses live in a bucket rather than on a local volume. Every disk-only piece - cleanup, the
  // disk health check, the volume gauges - branches on this one predicate, so none of them can drift into
  // describing a disk the deployment does not have.
  public bool IsS3Mode => !string.IsNullOrEmpty(S3?.BucketName);

  public RedisConfig? Redis { get; init; }
  public string LocalCachePath { get; init; } = Path.Combine(Path.GetTempPath(), "artifacts-caching-proxy");
  public string? BlacklistUrlRegex { get; init; }
  public long MinimumFreeDiskSpaceMb { get; init; } = 2048;

  // How long to wait for an upstream's response head. Becomes HttpClient.Timeout, which - because every
  // upstream fetch uses HttpCompletionOption.ResponseHeadersRead - stops counting once the head arrives
  // and so does NOT bound the body transfer. IdleReadTimeoutSec covers the body instead. Pinned by
  // CachingProxyTest.Request_Budget_Does_Not_Bound_The_Body_Transfer, because the whole-request reading of
  // this value is the intuitive one and sizing it for a large download would be wrong.
  public long RequestTimeoutSec { get; init; } = 20;

  // Upper bound on the gap between two successive reads of an upstream response body, reset by any byte
  // that arrives. Nothing else bounds a transfer that has begun: RequestTimeoutSec is already spent by
  // then and RequestAborted only fires when our own client leaves, so without this an upstream that sends
  // a head and then goes silent holds a request, a temp file and a connection until the socket dies.
  //
  // An idle bound rather than a total one because only the former can tell a slow transfer from a dead
  // one - the distinction that matters for OCI layers, where a single blob runs to gigabytes and any total
  // budget generous enough for it is useless as a hang detector. SocketsHttpHandler has no equivalent
  // setting, so it is applied around the copy loop (see UpstreamBody.CopyAsync).
  //
  // Sized for total silence, not slowness: a progressing transfer resets it on every read, so this only
  // trips on a genuinely stalled connection.
  public long IdleReadTimeoutSec { get; init; } = 60;

  // Upper bound on the TCP connect phase alone, separate from RequestTimeoutSec. Without it a connect
  // that never completes (an upstream silently dropping SYNs while rate-limiting, say) consumes the
  // entire head budget and is reported as a timeout rather than a connect failure.
  public long ConnectTimeoutSec { get; init; } = 10;

  // Cap on simultaneous upstream connections per origin (.NET's default is unlimited). Intended as
  // a runaway backstop rather than a throttle: a single slow origin would otherwise open unbounded
  // connections, and because an origin often resolves to one address they all compete for a source
  // port against the same (dst, dport) tuple until the ephemeral range is exhausted and connect()
  // fails with EADDRNOTAVAIL. Keep it well above peak concurrent in-flight requests per instance —
  // too low a value makes requests queue, hit RequestTimeoutSec, and get negative-cached as 404s.
  //
  // The default is sized from production: peak concurrent in-flight requests per instance across
  // *all* origins is ~212 (30d max of http.server.active_requests), so 1024 leaves ~5x headroom and
  // should never queue, while still being only ~4% of the ~28k ephemeral ports available for a
  // single (dst, dport) tuple.
  public int MaxConnectionsPerServer { get; init; } = 1024;

  // Named caching profiles, referenced per prefix by CachingProxyPrefix.Profile. A profile decides,
  // per request path, whether an endpoint is cached (and for how long before revalidation) or
  // redirected to the upstream — replacing the former single global RedirectToRemoteUrlsRegex. A
  // prefix with no profile caches every path forever (the immutable default). Empty by default.
  public Dictionary<string, CachingProfile> CachingProfiles { get; init; } = new();

  // Request shapes reserved to named caching profiles (see RejectedPath). Global rather than per profile:
  // the prefixes that need stopping are mostly the ones carrying no profile at all.
  public RejectedPath[] RejectedPaths { get; init; } = [];

  public string? UserAgentComment { get; init; }

  // The local port /metrics answers on. Set it and every other port treats /metrics as an ordinary path,
  // so a load balancer or Service in front of the public port no longer publishes the metrics (MRI-6098).
  // The deployment opens the port (ASPNETCORE_HTTP_PORTS) and keeps it off anything public. Unset, every
  // port answers, as before.
  public int? MetricsPort { get; init; }

  // The redirector URL the prefixes are served under (MRI-4855): a prefix's public root is this plus its
  // path, which is what a RewriteUrls endpoint's links are rewritten to. Null - no rewriting - by default.
  public string? PublicUrl { get; init; }

  public string? CleanupInterval { get; init; }
  public TimeSpan CleanupPeriod { get; init; } = TimeSpan.FromDays(7);

  public ContentStoreConfig ContentStore { get; init; } = new();

  public CacheDuration CacheDuration { get; init; } = new();

  // Global per-status TTLs for the L2 (distributed/Redis) cache, mirroring CacheDuration (same
  // defaults). Configured globally only, never per prefix. The effective L2 duration for a status
  // code is max(L1, L2): L2 is never shorter than L1, so the durable backing store never expires
  // before the in-process copy.
  public CacheDuration DistributedCacheDuration { get; init; } = new();
}
