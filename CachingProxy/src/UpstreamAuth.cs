using System;
using System.Linq;
using System.Text;

namespace JetBrains.CachingProxy;

/// <summary>
/// Per-upstream authentication for one or more sources, configured separately from
/// <see cref="CachingProxyPrefix"/> and matched to an upstream by the longest <see cref="UrlPrefixes"/>
/// of its resolved URL (see <see cref="RemoteServers"/>). This lets many prefixes pointing at the same
/// host share a single block.
///
/// An entry operates in one of five modes:
///
/// <para><b>Credential mode</b> (<see cref="ClientId"/> set): the proxy fetches an access token from
/// <see cref="TokenEndpoint"/> (the token request itself authenticates the client with HTTP Basic, the
/// library default) and sends it to the upstream as
/// <c>Authorization: Basic base64(<see cref="ClientId"/>:access_token)</c> — the client id is the Basic
/// username and the token is the password. The matched prefix serves proxy-fetched private artifacts, so
/// it also requires a validated inbound client JWT (see <see cref="RemoteServers"/>).</para>
///
/// <para><b>GitHub App mode</b> (<see cref="ClientId"/> set together with <see cref="PrivateKey"/>):
/// GitHub does not support the OAuth2 client-credentials grant, so a GitHub App authenticates
/// server-to-server by signing a short-lived RS256 JWT with its private key and exchanging it for an
/// installation access token (see <see cref="GitHubAppInstallationTokenProvider"/>).
/// The token is sent upstream as <c>Authorization: Bearer &lt;token&gt;</c> (Bearer by
/// default). Here <see cref="ClientId"/> is the JWT issuer (the App's client id); <see cref="TokenEndpoint"/>
/// and <see cref="ClientSecret"/> are not used. Like client-credentials mode it serves proxy-fetched
/// private artifacts, so it also requires a validated inbound client JWT.</para>
///
/// <para><b>Service-account mode</b> (<see cref="Username"/> and <see cref="Password"/> set): a fixed
/// credential encoded as <c>Authorization: Basic base64(<see cref="Username"/>:<see cref="Password"/>)</c>
/// with nothing exchanged for it. This is the shape a container registry takes an account in - a Docker
/// Hub personal access token is the password, the account name the username - and note where it lands: a
/// registry accepts an account at the token endpoint its challenge names, not on <c>/v2/…</c>, so for an
/// OCI upstream this credential goes only there, subject to <see cref="TokenRealms"/>, and the registry
/// itself sees just the minted token.</para>
///
/// <para><b>CodeArtifact mode</b> (<see cref="UrlPrefixes"/> are AWS CodeArtifact repository endpoints): the
/// proxy calls <c>GetAuthorizationToken</c> for the domain named in the endpoint host (see
/// <see cref="CodeArtifactTokenProvider"/>) and sends <c>Authorization: Basic base64(aws:token)</c>.
/// CodeArtifact has no anonymous reads and no long-lived credential of its own, so this is the only way in.
/// The AWS identity is always the SDK's default chain: the ECS task or EC2 instance role on AWS, web identity
/// (<c>AWS_ROLE_ARN</c> + <c>AWS_WEB_IDENTITY_TOKEN_FILE</c>) off it, so no AWS key is ever configured.</para>
///
/// <para><b>Google workload identity mode</b> (<see cref="GoogleWorkloadIdentityAudience"/> set): the proxy
/// exchanges that same AWS identity for a Google federated access token at the named workload identity pool
/// provider (see <see cref="GoogleFederatedTokenClient"/>) and sends <c>Authorization: Basic
/// base64(oauth2accesstoken:token)</c>, which Google Artifact Registry accepts for Maven and, at its token
/// endpoint, for Docker. Cloud Storage answers that with 401 and takes the token only as <c>Authorization: Bearer
/// token</c>, so an entry whose <see cref="UrlPrefixes"/> are all on <c>storage.googleapis.com</c> sends that
/// instead. The pool decides which AWS roles get in, so no Google key is configured.</para>
///
/// <para>Whichever mode, an entry gates the prefixes it matches behind a validated inbound client JWT
/// (see <see cref="RemoteServers"/>) - including an account that only buys rate limit on an otherwise
/// public registry. Nothing here can tell the two apart, and the expensive mistake is serving private
/// artifacts to anyone, so a credential counts as an access grant.</para>
/// </summary>
public record UpstreamAuth
{
  // Upstream URL prefixes this auth applies to, matched scheme-agnostically against the upstream's
  // host[:port]/path (e.g. "repo.example.com/" or "repo.example.com/secure/"); the longest match wins.
  //
  // Initialized despite being required, because `required` is a compile-time rule for object initializers
  // and configuration binding constructs by reflection: a block missing this key used to bind to null and
  // crash startup from deep inside a LINQ frame. RemoteServers rejects the empty case by name instead.
  public required string[] UrlPrefixes { get; init; } = [];

  public Uri? TokenEndpoint { get; init; }
  public string? ClientId { get; init; }
  public string? ClientSecret { get; init; }

  // Optional space-separated OAuth scopes, added to the token request when set.
  public string? Scope { get; init; }

  // Service-account mode (used instead of ClientId/TokenEndpoint/ClientSecret): a fixed Basic credential,
  // with no token exchange of its own. A Docker Hub PAT goes in Password, its account name in Username.
  public string? Username { get; init; }
  public string? Password { get; init; }

  // GitHub App mode (used instead of TokenEndpoint/ClientSecret). Supply the App's RSA private key inline
  // as PEM text (PrivateKey); ClientId is reused as the JWT issuer. InstallationId is optional — when
  // omitted it is auto-resolved if the App has exactly one installation. GitHubApiBaseUrl defaults to GitHub.com.
  public string? PrivateKey { get; init; }
  public string GitHubApiBaseUrl { get; init; } = "https://api.github.com";

  /// <summary>
  /// Extra token-endpoint URL prefixes this entry's credentials may be sent to, for an OCI upstream that
  /// issues its <c>WWW-Authenticate</c> challenge naming a realm on a different host (see
  /// <see cref="RegistryTokenProvider"/>). A realm on the upstream's own host is always allowed and needs
  /// no entry here.
  /// <para>An allowlist because the realm is a URL chosen by the response we are authenticating to: with
  /// no match the token is requested <b>anonymously</b> instead, so a public mirror needs no configuration
  /// and a spoofed or compromised upstream cannot redirect a service account to a collector of its
  /// choosing. Matched by literal, case-insensitive prefix, so include the scheme and a trailing slash.</para>
  /// </summary>
  public string[] TokenRealms { get; init; } = [];

  // Google workload identity mode: the provider's full resource name, the STS audience
  // "//iam.googleapis.com/projects/<number>/locations/global/workloadIdentityPools/<pool>/providers/<provider>".
  // Not a secret.
  public string? GoogleWorkloadIdentityAudience { get; init; }

  // True when this entry uses GitHub App auth (a private key is configured); ClientId then acts as the
  // JWT issuer rather than an OAuth client id.
  public bool IsGitHubApp => !string.IsNullOrEmpty(PrivateKey);

  // True when this entry is a fixed Basic credential rather than something exchanged for a token.
  public bool IsServiceAccount => !string.IsNullOrEmpty(Username);

  // True when any UrlPrefix is a CodeArtifact endpoint. Startup rejects an entry where not all of them are,
  // or where they span domains, so the dispatch can take the first one's domain.
  public bool IsCodeArtifact => UrlPrefixes.Any(static prefix => CodeArtifactDomain.FromUrlPrefix(prefix) != null);

  // True when this entry exchanges the AWS identity for a Google federated token.
  public bool IsGoogleWorkloadIdentity => !string.IsNullOrEmpty(GoogleWorkloadIdentityAudience);

  // Startup rejects an entry that mixes Cloud Storage with other hosts, so this is all or nothing.
  public bool IsGoogleCloudStorage => UrlPrefixes.Length > 0 && UrlPrefixes.All(IsCloudStoragePrefix);

  // Path-style (storage.googleapis.com/<bucket>/) or virtual-hosted (<bucket>.storage.googleapis.com/).
  public static bool IsCloudStoragePrefix(string urlPrefix)
  {
    var host = urlPrefix.Split('/', 2)[0];
    return host.Equals("storage.googleapis.com", StringComparison.OrdinalIgnoreCase) ||
           host.EndsWith(".storage.googleapis.com", StringComparison.OrdinalIgnoreCase);
  }

  // The domain of the first CodeArtifact UrlPrefix, or null outside CodeArtifact mode. A method, not a
  // property, so configuration binding and JSON serialization never see it.
  public CodeArtifactDomain? GetCodeArtifactDomain() =>
    UrlPrefixes.Select(CodeArtifactDomain.FromUrlPrefix).FirstOrDefault(static domain => domain != null);

  // True when the entry has a credential to send at all. Mirrors the dispatch in
  // IUpstreamAuthorizationProvider, where an entry with neither resolves to no Authorization header.
  public bool HasCredential => IsServiceAccount || !string.IsNullOrEmpty(ClientId) || IsCodeArtifact || IsGoogleWorkloadIdentity;

  public override string ToString() => new StringBuilder()
    .Append(ClientId != null ? $"{nameof(ClientId)}: {ClientId} " : "")
    // The password is never rendered; the username identifies the account well enough to debug with.
    .Append(Username != null ? $"{nameof(Username)}: {Username} " : "")
    .Append(GetCodeArtifactDomain() is { } domain ? $"CodeArtifact: {domain} " : "")
    .Append(IsGoogleWorkloadIdentity ? $"{nameof(GoogleWorkloadIdentityAudience)}: {GoogleWorkloadIdentityAudience} " : "")
    .Append(UrlPrefixes.Length > 0 ? $", {nameof(UrlPrefixes)}: {string.Join(" ", UrlPrefixes)}" : "")
    .Append(TokenEndpoint != null ? $", {nameof(TokenEndpoint)}: {TokenEndpoint}" : "")
    .Append(Scope != null ? $", {nameof(Scope)}:{Scope}" : "")
    .ToString();
}
