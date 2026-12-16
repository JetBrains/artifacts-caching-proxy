using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using Duende.AccessTokenManagement;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.StackExchangeRedis;
using Microsoft.AspNetCore.Http;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Microsoft.Net.Http.Headers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Polly;
using StackExchange.Redis;

namespace JetBrains.CachingProxy;

/// <summary>
/// Outbound (per-upstream) and inbound (client JWT or redirector signature) authentication wiring, split
/// out of Program so the startup file stays focused on the cache/storage/observability pipeline.
/// </summary>
public static class AuthExtensions
{
  // Default scheme when both inbound credentials are accepted: a policy scheme that forwards each
  // request to JwtBearer or the redirect-signature handler (see AddInboundAuth).
  private const string CombinedInboundScheme = "CombinedInbound";

  /// <summary>
  /// Per-upstream auth. Five credential modes coexist (see <see cref="UpstreamAuth"/>): OAuth
  /// client-credentials (Duende token management, one client per entry named by its ClientId), GitHub
  /// App (a signed JWT exchanged for an installation token — GitHub does not support the client-credentials
  /// grant), a fixed service account sent as Basic (a container-registry PAT), which needs no
  /// registration here at all, CodeArtifact (an AWS identity exchanged for a domain authorization
  /// token) and Google workload identity (the same AWS identity exchanged for a Google federated token). The
  /// dispatch between them lives in <see cref="IUpstreamAuthorizationProvider"/>, which RemoteProxy resolves optionally, so
  /// unauthenticated deployments pull in nothing extra.
  /// </summary>
  public static IServiceCollection AddUpstreamAuth(this IServiceCollection services, IConfiguration configuration)
  {
    ClientCredentialsTokenManagementBuilder? tokenManagement = null;
    var byClientId = new Dictionary<string, (string Name, UpstreamAuth Auth)>(StringComparer.Ordinal);
    foreach (var (name, auth) in configuration.Get<CachingProxyConfig>()?.UpstreamAuth ?? [])
    {
      ValidateTokenRealms(name, auth);

      // Google workload identity mode: the token is exchanged on demand by GoogleWorkloadIdentityTokenProvider,
      // so only the shape is checked. First, so a CodeArtifact prefix cannot hide a stray audience.
      if (auth.IsGoogleWorkloadIdentity)
      {
        ValidateGoogleWorkloadIdentity(name, auth);
        continue;
      }

      // CodeArtifact mode: the token is minted on demand by CodeArtifactTokenProvider, so only the shape is
      // checked.
      if (auth.IsCodeArtifact)
      {
        ValidateCodeArtifact(name, auth);
        continue;
      }

      // Service-account mode: nothing to register, since no token is exchanged for this credential -
      // only a shape to check.
      if (auth.IsServiceAccount || !string.IsNullOrEmpty(auth.Password))
      {
        if (!string.IsNullOrEmpty(auth.ClientId) || !string.IsNullOrEmpty(auth.PrivateKey))
          throw new ArgumentException(
            $"UpstreamAuth '{name}' mixes a Username/Password service account with ClientId/PrivateKey. " +
            "An entry authenticates one way only.");
        // Half a credential is what an unresolved {{resolve:secretsmanager:…}} reference looks like, and
        // the quiet consequence is a registry token minted anonymously: pulls keep working until the
        // anonymous rate limit bites, with nothing in the response to say why.
        if (string.IsNullOrEmpty(auth.Username) || string.IsNullOrEmpty(auth.Password))
          throw new ArgumentException(
            $"UpstreamAuth '{name}' sets only one of Username/Password. Set both, or neither for an " +
            "upstream that is reached anonymously.");
        continue;
      }

      if (string.IsNullOrEmpty(auth.ClientId))
        continue;

      RejectConflictingClientId(byClientId, name, auth);

      // GitHub App mode (ClientId is the JWT issuer, PrivateKey is the signing key): the installation
      // token is minted on demand by GitHubAppInstallationTokenProvider, so there is no Duende client to
      // register here. TokenEndpoint/ClientSecret are not used.
      if (auth.IsGitHubApp)
      {
        if (!Uri.TryCreate(auth.GitHubApiBaseUrl, UriKind.Absolute, out var githubApi) || !githubApi.IsSecureOrLoopback())
          throw new ArgumentException(
            $"UpstreamAuth '{name}' uses an insecure GitHubApiBaseUrl. HTTPS is required except on loopback.");
        continue;
      }

      tokenManagement ??= services.AddClientCredentialsTokenManagement();

      // ClientId is set without a private key, so this is client-credentials mode: the token endpoint and
      // secret are mandatory. Fail fast rather than sending a null token endpoint / unauthenticated request.
      if (auth.TokenEndpoint == null || string.IsNullOrEmpty(auth.ClientSecret))
        throw new ArgumentException(
          $"UpstreamAuth '{name}' sets ClientId but is missing TokenEndpoint and/or ClientSecret; " +
          "both are required for client-credentials auth.");
      if (!auth.TokenEndpoint.IsSecureOrLoopback())
        throw new ArgumentException(
          $"UpstreamAuth '{name}' uses an insecure TokenEndpoint. HTTPS is required except on loopback.");

      tokenManagement.AddClient(auth.ClientId!, client =>
      {
        client.TokenEndpoint = auth.TokenEndpoint;
        client.ClientId = ClientId.Parse(auth.ClientId!);
        client.ClientSecret = ClientSecret.Parse(auth.ClientSecret);
        if (!string.IsNullOrEmpty(auth.Scope))
          client.Scope = Scope.Parse(auth.Scope);
        client.HttpClientName = auth.ClientId;
      });

      services.AddHttpClient(auth.ClientId!)
        .AddTokenClientRetryPolicy();
    }

    // GitHub App installation-token provider plus its dedicated GitHub REST client.
    // Registered whenever any upstream auth exists — harmless when no GitHub App entry is configured. The
    // dispatch provider also resolves the (optional) Duende token manager.
    services.AddHttpClient(nameof(GitHubAppInstallationTokenProvider))
      .AddTokenClientRetryPolicy();
    services.AddSingleton<GitHubAppInstallationTokenProvider>();
    // TryAdd, so tests can stand in for AWS.
    services.TryAddSingleton<ICodeArtifactTokenClient, AwsCodeArtifactTokenClient>();
    services.AddSingleton<CodeArtifactTokenProvider>();
    services.AddHttpClient(nameof(GoogleFederatedTokenClient))
      .AddTokenClientRetryPolicy();
    services.TryAddSingleton<IGoogleFederatedTokenClient, GoogleFederatedTokenClient>();
    services.AddSingleton<GoogleWorkloadIdentityTokenProvider>();
    services.AddSingleton<IUpstreamAuthorizationProvider, UpstreamAuthorizationProvider>();

    // The OCI registry token dance. Not driven by UpstreamAuth entries at all — a registry demands a token
    // for anonymous pulls too — so it is registered unconditionally and engages only for prefixes whose
    // profile sets Oci.
    services.AddHttpClient(nameof(RegistryTokenProvider))
      .AddTokenClientRetryPolicy();
    services.AddSingleton<RegistryTokenProvider>();

    return services;
  }

  // The audience is the provider's resource name; anything else fails only at the first fetch, as a 400 from Google.
  private static void ValidateGoogleWorkloadIdentity(string name, UpstreamAuth auth)
  {
    var audience = auth.GoogleWorkloadIdentityAudience!;
    if (!audience.StartsWith("//iam.googleapis.com/projects/", StringComparison.Ordinal) ||
        !audience.Contains("/workloadIdentityPools/", StringComparison.Ordinal) ||
        !audience.Contains("/providers/", StringComparison.Ordinal))
      throw new ArgumentException(
        $"UpstreamAuth '{name}' has GoogleWorkloadIdentityAudience '{audience}', which is no workload identity pool " +
        "provider. Expected //iam.googleapis.com/projects/<number>/locations/global/workloadIdentityPools/<pool>/providers/<provider>.");
    if (auth.IsCodeArtifact || !string.IsNullOrEmpty(auth.ClientId) || !string.IsNullOrEmpty(auth.Username) ||
        !string.IsNullOrEmpty(auth.Password) || !string.IsNullOrEmpty(auth.PrivateKey))
      throw new ArgumentException(
        $"UpstreamAuth '{name}' mixes GoogleWorkloadIdentityAudience with CodeArtifact/ClientId/Username/Password/PrivateKey. " +
        "An entry authenticates one way only.");
  }

  // One domain per entry, since the token is per domain; every other mode's fields would be ignored, so they
  // are rejected rather than left to look like they apply.
  private static void ValidateCodeArtifact(string name, UpstreamAuth auth)
  {
    var domains = auth.UrlPrefixes.Select(CodeArtifactDomain.FromUrlPrefix).ToArray();
    if (domains.Any(static domain => domain == null))
      throw new ArgumentException(
        $"UpstreamAuth '{name}' mixes CodeArtifact endpoints with other UrlPrefixes. An entry authenticates one way only.");
    if (domains.Distinct().Count() > 1)
      throw new ArgumentException(
        $"UpstreamAuth '{name}' spans CodeArtifact domains {string.Join(", ", domains.Distinct())}. Use one entry per domain.");
    if (!string.IsNullOrEmpty(auth.ClientId) || !string.IsNullOrEmpty(auth.Username) ||
        !string.IsNullOrEmpty(auth.Password) || !string.IsNullOrEmpty(auth.PrivateKey))
      throw new ArgumentException(
        $"UpstreamAuth '{name}' mixes CodeArtifact with ClientId/Username/Password/PrivateKey. An entry authenticates one way only.");
  }

  /// <summary>
  /// Adds transient error retry policy for token issuing and auth clients: up to 3 retries with short exponential backoff.
  /// </summary>
  public static IHttpClientBuilder AddTokenClientRetryPolicy(this IHttpClientBuilder builder) =>
    builder.AddTransientHttpErrorPolicy(static policyBuilder => policyBuilder.WaitAndRetryAsync(
      retryCount: 3,
      sleepDurationProvider: static retryAttempt => TimeSpan.FromMilliseconds(100 * Math.Pow(2, retryAttempt - 1))));

  /// <summary>
  /// Inbound authentication. Authentication/authorization are always registered, since a prefix whose
  /// upstream requires auth carries an AuthorizeAttribute (attached per prefix in RemoteServers)
  /// regardless of inbound config. Which credential satisfies it follows from InboundAuth:
  /// <list type="bullet">
  /// <item><b>signature only</b> (the deployed configuration) - <see
  /// cref="RedirectSignatureAuthenticationHandler"/> is the sole scheme, so a request that arrives with a
  /// client JWT instead of a signed redirect establishes no identity and is answered 401. Client JWTs are
  /// validated by the redirector alone.</item>
  /// <item><b>JWT only</b> - the JWT bearer scheme validates issuer/audience/lifetime explicitly; the
  /// signing keys come from the configured JWKS endpoint via a ConfigurationManager that caches and
  /// auto-refreshes them (so key rotation needs no redeploy).</item>
  /// <item><b>both</b> - a policy scheme forwards each request to whichever handler its credentials fit.</item>
  /// </list>
  /// When InboundAuth is absent altogether, a fail-closed default scheme (<see
  /// cref="DenyAuthenticationHandler"/>) answers any AuthorizeAttribute challenge with 401 instead of
  /// letting the middleware throw a 500.
  /// </summary>
  public static IServiceCollection AddInboundAuth(this IServiceCollection services, IConfiguration configuration, IHostEnvironment hostEnvironment)
  {
    // Without explicit configuration the key ring is generated ephemerally on first use,
    // which logs a warning (captured by Sentry with a full thread stack). Pin a stable application name and
    // persist the key ring so keys survive restarts and are shared across replicas: to Redis when L2 is
    // configured (reusing the shared, lazily-resolved IConnectionMultiplexer), otherwise to the local disk.
    var dataProtection = services.AddDataProtection();
    services.AddOptions<DataProtectionOptions>()
      .Configure<IHostEnvironment>((options, env) => options.ApplicationDiscriminator = env.ApplicationName);
    var cachingProxyConfig = configuration.Get<CachingProxyConfig>();
    if (!string.IsNullOrEmpty(cachingProxyConfig?.Redis?.ConnectionString))
    {
      // Configure the repository via options so the IConnectionMultiplexer is resolved from DI on first
      // use rather than connected eagerly at startup.
      services.AddOptions<KeyManagementOptions>()
        .Configure<IServiceProvider>((options, sp) =>
          options.XmlRepository = new RedisXmlRepository(
            () => sp.GetRequiredService<IConnectionMultiplexer>().GetDatabase(), "DataProtection-Keys"));
    }
    else
    {
      var keysDirectory = Path.Combine(
        cachingProxyConfig?.LocalCachePath ?? Path.GetTempPath(), ".dataprotection-keys");
      dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
    }

    services.AddAuthorization();

    var inboundAuth = cachingProxyConfig?.InboundAuth;
    if (inboundAuth == null)
    {
      // No inbound validation, but a matched-upstream prefix still carries [Authorize]. Register a
      // no-identity default scheme so those requests fail closed with 401 (public prefixes stay anonymous).
      services
        .AddAuthentication(DenyAuthenticationHandler.SchemeName)
        .AddScheme<AuthenticationSchemeOptions, DenyAuthenticationHandler>(DenyAuthenticationHandler.SchemeName, null);
      return services;
    }

    // JWT validation is optional, and off in the deployed configuration: a client JWT is validated by the
    // redirector, the only layer that both sees one on a redirected request and checks it against Space
    // for revocation (MRI-4847). Validating it here as well would accept a token Space has withdrawn, on
    // the strength of offline checks alone. So validate the JWT parameters only when they are configured;
    // ValidatesJwt reads a half-filled section as "JWT expected" so that fails here rather than silently
    // downgrading to signature-only.
    var validatesJwt = inboundAuth.ValidatesJwt;
    if (validatesJwt)
    {
      if (string.IsNullOrWhiteSpace(inboundAuth.Issuer))
        throw new ArgumentException("InboundAuth.Issuer must not be empty.");
      if (inboundAuth.Audiences == null || inboundAuth.Audiences.Length == 0 || inboundAuth.Audiences.Any(string.IsNullOrWhiteSpace))
        throw new ArgumentException("InboundAuth.Audiences must contain at least one non-empty audience.");
      if (inboundAuth.JwksUrl == null || !inboundAuth.JwksUrl.IsSecureOrLoopback())
        throw new ArgumentException("InboundAuth.JwksUrl must use HTTPS except on loopback.");
    }
    else if (inboundAuth.RedirectSignature == null)
    {
      // Neither credential: every gated prefix would 401 with nothing able to unblock it. Refuse to start
      // rather than serve a deployment whose private aliases are all dead.
      throw new ArgumentException(
        "InboundAuth is configured with neither the JWT parameters (Issuer/Audiences/JwksUrl) nor " +
        "RedirectSignature, so no inbound credential could authorize a gated prefix. Configure one, or " +
        "omit InboundAuth to fail closed deliberately.");
    }

    // Parsed and validated once here, so the per-request path never touches raw key text.
    RedirectSignatureKeyRing? keyRing = null;
    RedirectSignaturePublicKeyRing? publicKeyRing = null;
    if (inboundAuth.RedirectSignature is { } signatureConfig)
    {
      if (string.IsNullOrWhiteSpace(signatureConfig.Key) && string.IsNullOrWhiteSpace(signatureConfig.PublicKeys))
        throw new ArgumentException(
          "InboundAuth.RedirectSignature needs Key, PublicKeys, or both: with neither, no signature " +
          "could ever verify and every gated prefix would answer 401.");
      if (!string.IsNullOrWhiteSpace(signatureConfig.Key))
        keyRing = RedirectSignatureKeyRing.Parse(signatureConfig.Key);
      if (!string.IsNullOrWhiteSpace(signatureConfig.PublicKeys))
        publicKeyRing = RedirectSignaturePublicKeyRing.Parse(signatureConfig.PublicKeys);
      RejectPrefixKeysInRedirectorRing(cachingProxyConfig!, publicKeyRing);
      if (signatureConfig.MaxLifetime <= TimeSpan.Zero)
        throw new ArgumentException("InboundAuth.RedirectSignature.MaxLifetime must be positive.");
      if (signatureConfig.ClockSkew < TimeSpan.Zero)
        throw new ArgumentException("InboundAuth.RedirectSignature.ClockSkew must not be negative.");
    }

    var redirectSignature = inboundAuth.RedirectSignature;

    // The default scheme is the one credential this deployment accepts. When it accepts both, it is a
    // policy scheme that forwards each request to whichever handler its credentials fit - cr_sig present
    // or a routed prefix ring exists => the signature handler, otherwise JwtBearer - so a single [Authorize]
    // on the prefix takes either.
    // The two never coexist on one request anyway: the JWT is dropped on the cross-host redirect that
    // carries the signature.
    var defaultScheme = validatesJwt
      ? (redirectSignature != null ? CombinedInboundScheme : JwtBearerDefaults.AuthenticationScheme)
      : RedirectSignatureAuthenticationHandler.SchemeName;
    var authenticationBuilder = services.AddAuthentication(defaultScheme);

    // The only challenge we advertise on a 401, so clients prompt for / send the JWT as the Basic
    // password. We do not advertise Bearer even though we accept it: our realm is an application name
    // rather than a token endpoint, and an OCI client reads a Bearer challenge as "fetch a token from
    // realm" (the registry token dance) and fails `docker pull` outright instead of retrying with the
    // `docker login` credentials. Nothing is lost — clients that authenticate with a bearer token
    // (npm, CI) send it unprompted. In signature-only mode nothing a client sends to this host is
    // accepted at all, so the challenge is there for shape alone: every 401 from the proxy looks the
    // same, whichever scheme produced it.
    var basicChallenge = $"Basic realm=\"{hostEnvironment.ApplicationName}\"";

    if (redirectSignature != null)
    {
      // A prefix ring is exclusive, so its endpoint always uses the signature handler, cr_sig or not. A
      // client JWT therefore establishes no identity there, including for anything that reads context.User.
      if (validatesJwt)
        authenticationBuilder
          .AddPolicyScheme(CombinedInboundScheme, displayName: null, options =>
            options.ForwardDefaultSelector = context =>
              context.Request.Query.ContainsKey(RedirectSignatureAuthenticationHandler.SignatureQueryParam) ||
              RemoteServers.GetRemoteServer(context)?.RedirectSignaturePublicKeys != null
                ? RedirectSignatureAuthenticationHandler.SchemeName
                : JwtBearerDefaults.AuthenticationScheme);

      authenticationBuilder
        .AddScheme<RedirectSignatureOptions, RedirectSignatureAuthenticationHandler>(
          RedirectSignatureAuthenticationHandler.SchemeName,
          options =>
          {
            options.Config = redirectSignature;
            options.KeyRing = keyRing;
            options.PublicKeyRing = publicKeyRing;
            options.Challenge = basicChallenge;
            options.RedirectorUrl = RemoteServers.ParsePublicUrl(cachingProxyConfig!.PublicUrl);
          });
    }

    if (!validatesJwt)
      return services;

    var jwks = new ConfigurationManager<OpenIdConnectConfiguration>(
      inboundAuth.JwksUrl!.AbsoluteUri,
      new JwksConfigurationRetriever(),
      new HttpDocumentRetriever { RequireHttps = inboundAuth.JwksUrl.Scheme == Uri.UriSchemeHttps });

    authenticationBuilder
      .AddJwtBearer(options =>
      {
        options.ConfigurationManager = jwks;
        options.TokenValidationParameters = new TokenValidationParameters
        {
          ValidateIssuer = true,
          ValidIssuer = inboundAuth.Issuer,
          ValidateAudience = true,
          ValidAudiences = inboundAuth.Audiences,
          ValidateIssuerSigningKey = true,
          ValidateLifetime = true,
          RequireExpirationTime = inboundAuth.RequireExpiration,
        };
        // Accept the JWT carried as the HTTP Basic password too, not just "Authorization: Bearer
        // <jwt>". Clients that only speak Basic (Maven/Gradle/npm) put the token in the password.
        options.Events = new JwtBearerEvents
        {
          OnMessageReceived = context =>
          {
            if (string.IsNullOrEmpty(context.Token))
              context.Token = GetTokenFromBasicPassword(context.Request.Headers.Authorization.ToString());
            return Task.CompletedTask;
          },
          // Challenge with Basic *instead of* the handler's default Bearer (see basicChallenge above for
          // why Bearer is not advertised). HandleResponse() is what suppresses it: the base
          // JwtBearerHandler returns early when the event is handled, so it also stops setting the status
          // code and we set 401 ourselves.
          OnChallenge = context =>
          {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            context.Response.Headers.Append(HeaderNames.WWWAuthenticate, basicChallenge);
            context.HandleResponse();
            return Task.CompletedTask;
          },
        };
      });

    return services;
  }

  /// <summary>
  /// Adds the authentication/authorization middleware. Must run after UseRouting (so the matched
  /// endpoint's AuthorizeAttribute metadata is available) and before the proxy middleware (which would
  /// otherwise serve unauthenticated requests). /health stays public (handled earlier in the pipeline).
  /// </summary>
  public static IApplicationBuilder UseInboundAuth(this IApplicationBuilder app) => app
    .UseAuthentication()
    .UseAuthorization();

  // Extracts the password from an "Authorization: Basic base64(user:password)" header, used to accept
  // a JWT that a Basic-only client (Maven/Gradle/npm) sent as the password. Returns null when the
  // header is absent, not Basic, malformed, or carries no password.
  private static string? GetTokenFromBasicPassword(string? authorizationHeader)
  {
    if (!AuthenticationHeaderValue.TryParse(authorizationHeader, out var header) ||
        !"Basic".Equals(header.Scheme, StringComparison.OrdinalIgnoreCase) ||
        header.Parameter is not { Length: > 0 } parameter)
      return null;

    try
    {
      var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(parameter));
      var separator = decoded.IndexOf(':');
      return separator >= 0 && separator < decoded.Length - 1 ? decoded[(separator + 1)..] : null;
    }
    catch (FormatException)
    {
      return null;
    }
  }

  // An entry is compared as a raw prefix of the realm URL, so its own shape is the whole check. Without the
  // trailing slash "https://auth.docker.io" would also admit "https://auth.docker.io.evil.tld/", and userinfo
  // would put the real host after an '@' (MRI-6098).
  private static void ValidateTokenRealms(string name, UpstreamAuth auth)
  {
    foreach (var realm in auth.TokenRealms)
    {
      if (!Uri.TryCreate(realm, UriKind.Absolute, out var uri) || !uri.IsSecureOrLoopback() || uri.UserInfo.Length > 0 ||
          uri.Query.Length > 0 || uri.Fragment.Length > 0 || !realm.EndsWith('/'))
        throw new ArgumentException(
          $"UpstreamAuth '{name}' has TokenRealms entry '{realm}', which is not an absolute HTTPS URL ending in '/'.");
    }
  }

  // Duende registers one client per ClientId, and its token cache and the GitHub App one are both keyed on it,
  // so entries sharing a ClientId share a token. Right for one client listed twice, as the two Space entries
  // are; wrong when the rest of the credential differs, since one would be sent the other's token (MRI-6098).
  private static void RejectConflictingClientId(
    Dictionary<string, (string Name, UpstreamAuth Auth)> byClientId, string name, UpstreamAuth auth)
  {
    if (byClientId.TryAdd(auth.ClientId!, (name, auth))) return;
    var (otherName, other) = byClientId[auth.ClientId!];
    if (other.TokenEndpoint != auth.TokenEndpoint || other.ClientSecret != auth.ClientSecret || other.Scope != auth.Scope ||
        other.PrivateKey != auth.PrivateKey || other.GitHubApiBaseUrl != auth.GitHubApiBaseUrl)
      throw new ArgumentException(
        $"UpstreamAuth '{name}' and '{otherName}' share ClientId '{auth.ClientId}' with different credentials.");
  }

  // MRI-5563: a prefix's own keys are the only ones it accepts, so the redirector, which signs for any
  // jetbrains.team JWT, must not hold one of them too - that would let it sign for the prefix after all.
  private static void RejectPrefixKeysInRedirectorRing(
    CachingProxyConfig config, RedirectSignaturePublicKeyRing? redirectorRing)
  {
    if (redirectorRing == null) return;
    var redirectorFingerprints = redirectorRing.Keys.Select(static key => key.Fingerprint).ToHashSet();
    for (var i = 0; i < config.Prefixes.Length; i++)
    {
      var raw = config.Prefixes[i].RedirectSignaturePublicKeys;
      if (string.IsNullOrWhiteSpace(raw)) continue;
      var setting = $"Prefixes[{i}].RedirectSignaturePublicKeys";
      foreach (var key in RedirectSignaturePublicKeyRing.Parse(raw, setting).Keys)
        if (redirectorFingerprints.Contains(key.Fingerprint))
          throw new ArgumentException(
            $"{setting} lists key {key.Fingerprint}, which is also in InboundAuth.RedirectSignature.PublicKeys. " +
            "A prefix's own keys must not be the redirector's.");
    }
  }
}

internal static class AuthenticationUriExtensions
{
  public static bool IsSecureOrLoopback(this Uri uri) =>
    uri.Scheme == Uri.UriSchemeHttps ||
    (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
}

// Default authentication scheme used when no inbound JWT validation is configured. Never establishes an
// identity (so un-gated/public prefixes stay anonymous) and answers a challenge with a bare 401, so a
// prefix that carries [Authorize] (its upstream requires auth) fails closed instead of throwing a 500.
internal sealed class DenyAuthenticationHandler(
  IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
  : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
  public const string SchemeName = "Deny";

  protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
    Task.FromResult(AuthenticateResult.NoResult());

  protected override Task HandleChallengeAsync(AuthenticationProperties properties)
  {
    Response.StatusCode = StatusCodes.Status401Unauthorized;
    return Task.CompletedTask;
  }
}
