using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

public class RemoteServersTest
{
  private static RemoteServers.RemoteServer[] Build(CachingProxyConfig config) =>
  [
    .. new RemoteServers(config, new NullLogger<RemoteServers>())
      .Endpoints
      .Select(e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!)
  ];

  private static RemoteServers.RemoteServer[] Build(params string[] prefixes) =>
    Build(new CachingProxyConfig { Prefixes = [.. prefixes.Select(p => (CachingProxyPrefix)p)] });

  [Fact]
  public void Plain_Prefix_Targets_Itself_Over_Https()
  {
    var server = Assert.Single(Build("/a"));
    Assert.Equal("/a", server.Prefix);
    Assert.Equal("https://a/", server.RemoteUri.ToString());
  }

  [Fact]
  public void Alias_Maps_Prefix_To_Different_Target()
  {
    var server = Assert.Single(Build("/b=a"));
    Assert.Equal("/b", server.Prefix);
    Assert.Equal("https://a/", server.RemoteUri.ToString());
  }

  [Fact]
  public void Aliases_Resolve_To_The_Same_Upstream_Key()
  {
    // /a, /b=a and /c/d=a/ all point at https://a/, so the same artifact must yield the same key
    // regardless of which prefix was used to reach it.
    var servers = Build("/a", "/b=a", "/c/d=a/");
    Assert.Equal(new[] { "/a", "/b", "/c/d" }, servers.Select(s => s.Prefix.Value!).ToArray());
    var keys = servers.Select(s => s.GetUpstreamUri("a.jar")!.ManglePath()).Distinct();
    Assert.Equal("d9/6d/d96d0bd13935d4ab082c410dea64c70bf2f926b75f3b487ac18c0e290ee8ac3a", Assert.Single(keys));
  }

  [Fact]
  public void Absolute_Target_Is_Preserved()
  {
    var server = Assert.Single(Build("/p=http://example.org/sub"));
    Assert.Equal("http://example.org/sub/", server.RemoteUri.ToString());
  }

  // The shape MRI-4842 was reported against, reduced to its essentials: one host, a public subtree and a
  // private one. A remainder that climbs out of the public base lands on the private one's upstream path,
  // and therefore on its cache key - so the containment tests below are all asked of the public prefix.
  private static readonly RemoteServers.RemoteServer ourPublicPrefix =
    Build("/public=packages.example.com/maven/open", "/private=packages.example.com/maven/secure")
      .Single(s => s.Prefix == "/public");

  [Theory]
  // An absolute-path reference replaces the configured path but keeps the host - the MRI-4842 shape.
  [InlineData("/maven/secure/a.jar")]
  [InlineData("/maven/open2/a.jar")] // a sibling of the base, not a child of it
  [InlineData("/")]
  // A network-path reference replaces the authority - the MRI-4844 shape.
  [InlineData("//evil.example.com/maven/open/a.jar")]
  [InlineData("//packages.example.com@evil.example.com/x")] // the real host is the one after the '@'
  [InlineData("//user:pass@packages.example.com/maven/open/x")] // userinfo travels on, but keys nothing
  [InlineData("//packages.example.com:8443/maven/open/a.jar")] // another port is another service
  [InlineData("///a.jar")] // empty authority: does not resolve at all
  [InlineData("////a.jar")]
  // An absolute reference replaces everything, scheme included.
  [InlineData("https://evil.example.com/maven/open/a.jar")]
  [InlineData("http://packages.example.com/maven/open/a.jar")] // cleartext downgrade of the same target
  [InlineData("file://packages.example.com/maven/open/a.jar")] // same host+path form, not an HTTP fetch
  [InlineData("sha256:abcdef")] // a colon in the first segment reads as a scheme
  // Both shapes were probed against production. ':' and '/' are allowlisted for OCI digests, so neither is
  // stopped by the character check, and only the scheme comparison stops the second: an authority-less
  // file: URI has an empty host, which leaves "/etc/passwd" as its whole host[:port]/path form.
  [InlineData("http://localhost:5000/health")] // a loopback service of ours, port and all
  [InlineData("file:///etc/passwd")] // reached SocketsHttpHandler and was refused only by the scheme
  // Dot segments climb out - including percent-encoded ones, which System.Uri unescapes and collapses after
  // the request path was already checked for "..". A client reaches that shape by double-encoding
  // ("%252e%252e"): Kestrel decodes it once, leaving a remainder System.Uri then decodes again.
  [InlineData("a/../../secure/a.jar")]
  [InlineData("%2e%2e/secure/a.jar")]
  [InlineData(".%2e/secure/a.jar")]
  [InlineData("\r\n//evil.example.com/x")] // System.Uri strips CR/LF, exposing the reference beneath
  // Dot segments behind an encoded separator, which System.Uri leaves inside one segment: an upstream that
  // decodes "%2F" before resolving climbs out of the base (MRI-6098). The dots come decoded once already, as
  // Kestrel hands over a client's "%252e", so ValidateRequestAsync's ".." check never saw them.
  [InlineData("x%2F%2e%2e%2F%2e%2e%2Fsecure%2Fa.jar")]
  [InlineData("x%2f..%2f..%2fsecure%2fa.jar")]
  [InlineData("..%2f..%2fsecure%2fa.jar")]
  [InlineData("x%5C%2e%2e%5C%2e%2e%5Csecure%5Ca.jar")] // a backslash is a separator to some upstreams
  [InlineData("a/%2e%2e%2Fsecure/a.jar")] // mixed: a real slash, then an encoded one
  [InlineData("a%2F.%2Fb.jar")] // "." resolves inside, but no legitimate path names it either
  public void A_Remainder_That_Leaves_The_Configured_Base_Has_No_Upstream(string remainingPath) =>
    Assert.Null(ourPublicPrefix.GetUpstreamUri(remainingPath));

  [Theory]
  // A bare prefix request has no remainder at all: that is how an OCI client asks for "/v2/<alias>".
  [InlineData(null, "https://packages.example.com/maven/open/")]
  [InlineData("", "https://packages.example.com/maven/open/")]
  [InlineData("a.jar", "https://packages.example.com/maven/open/a.jar")]
  [InlineData("g/a/1.0/a-1.0.jar", "https://packages.example.com/maven/open/g/a/1.0/a-1.0.jar")]
  // ':' stays legal for OCI digest references, and %2f stays encoded for npm scoped packages.
  [InlineData("v2/img/manifests/sha256:abcdef", "https://packages.example.com/maven/open/v2/img/manifests/sha256:abcdef")]
  [InlineData("@scope%2fpackage", "https://packages.example.com/maven/open/@scope%2fpackage")]
  // Dots that are only part of a name stay legal behind an encoded separator.
  [InlineData("@scope%2f..pkg", "https://packages.example.com/maven/open/@scope%2f..pkg")]
  [InlineData("a%2f.hidden%2fb.jar", "https://packages.example.com/maven/open/a%2f.hidden%2fb.jar")]
  [InlineData("name with spaces.jar", "https://packages.example.com/maven/open/name%20with%20spaces.jar")]
  [InlineData("a//b.jar", "https://packages.example.com/maven/open/a//b.jar")] // an inner empty segment is the upstream's business
  [InlineData("sub/../a.jar", "https://packages.example.com/maven/open/a.jar")] // dot segments that stay inside
  public void A_Remainder_Inside_The_Configured_Base_Resolves(string? remainingPath, string expected) =>
    Assert.Equal(expected, ourPublicPrefix.GetUpstreamUri(remainingPath)?.AbsoluteUri, ignoreCase: true);

  [Fact]
  public void An_Ungated_Prefix_Above_A_Gated_One_Is_Refused()
  {
    // Nothing in a request is wrong here, so GetUpstreamUri cannot refuse it: the ungated base simply contains
    // the gated one, and the cache key follows the upstream alone. Startup has to (MRI-6098).
    var exception = Assert.Throws<ArgumentException>(() => Build(new CachingProxyConfig
    {
      Prefixes =
      [
        new CachingProxyPrefix("/open=packages.example.com/maven"),
        new CachingProxyPrefix("/secure=packages.example.com/maven/secure", IsPrivate: true),
      ],
    }));
    Assert.Contains("'/open=packages.example.com/maven'", exception.Message);
  }

  [Fact]
  public void A_Gated_Prefix_Above_An_Ungated_One_Is_Fine()
  {
    // The deployed shape: public repositories inside a private bucket. A request through the gated parent
    // already needs a signature, so reaching the public child's entries that way gives nothing away.
    Assert.Equal(2, Build(new CachingProxyConfig
    {
      Prefixes =
      [
        new CachingProxyPrefix("/files=files.example.com/bucket", IsPrivate: true),
        new CachingProxyPrefix("/public=files.example.com/bucket/public"),
      ],
    }).Length);
  }

  [Fact]
  public void A_Public_Prefix_Cannot_Resolve_To_A_Gated_Prefixs_Upstream()
  {
    // MRI-4842 end to end at this layer: /private carries a credential (and therefore [Authorize]) while
    // /public is anonymous, yet the cache key follows the resolved upstream. Spell out the resolution the
    // attack relied on, so this test cannot rot into asserting nothing.
    var auth = new UpstreamAuth
    {
      UrlPrefixes = ["packages.example.com/maven/secure"],
      TokenEndpoint = new Uri("https://packages.example.com/"),
      ClientId = "c",
    };
    var config = new CachingProxyConfig
    {
      Prefixes = ["/public=packages.example.com/maven/open", "/private=packages.example.com/maven/secure"],
      UpstreamAuth = { ["test"] = auth },
    };
    var servers = new RemoteServers(config, new NullLogger<RemoteServers>()).Endpoints
      .Select(e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!)
      .ToDictionary(s => s.Prefix.Value!);

    Assert.Same(auth, servers["/private"].Auth);
    Assert.Null(servers["/public"].Auth);

    var privateArtifact = servers["/private"].GetUpstreamUri("a.jar")!;
    Assert.Equal(privateArtifact.AbsoluteUri, new Uri(servers["/public"].RemoteUri, "/maven/secure/a.jar").AbsoluteUri);
    Assert.Null(servers["/public"].GetUpstreamUri("/maven/secure/a.jar"));
  }

  [Fact]
  public void A_Host_Root_Base_Contains_Every_Path_On_Its_Own_Host()
  {
    // Containment is scoped to the configured base, so a prefix configured for a whole host really does
    // reach every path on it - which is why a leading slash is harmless there (see
    // CacheFileProviderTest.ManglePath_LeadingSlashIsIgnored). Another host still is not reachable.
    var server = Assert.Single(Build("/h=packages.example.com"));
    Assert.Equal("https://packages.example.com/a.jar", server.GetUpstreamUri("/a.jar")?.AbsoluteUri);
    Assert.Null(server.GetUpstreamUri("//evil.example.com/a.jar"));
  }

  [Fact]
  public void A_Configured_Target_Always_Ends_In_A_Slash() =>
    // The invariant the sibling rejection above rests on: without the trailing slash, "/open2/a.jar" would
    // read as a child of "/open".
    Assert.All(Build("/a=h.example.com/open", "/b=h.example.com/open/", "/c=h.example.com"),
      server => Assert.EndsWith("/", server.RemoteUri.AbsolutePath, StringComparison.Ordinal));

  // The Docker Hub prefix as the redirector configures it: an alias onto the registry's /v2 root, the OCI
  // profile, and the implicit namespace Hub keeps its unqualified images in.
  private static RemoteServers.RemoteServer BuildHub(string? defaultNamespace = "library", bool oci = true) =>
    Assert.Single(Build(new CachingProxyConfig
    {
      Prefixes =
        [new CachingProxyPrefix("/v2/docker-hub=registry-1.docker.io/v2", Profile: "docker", DefaultNamespace: defaultNamespace)],
      CachingProfiles = { ["docker"] = new CachingProfile { Oci = oci } },
    }));

  [Theory]
  // What Sentry reported: "docker pull <host>/docker-hub/alpine" sends the name as typed, because a client
  // expands it to "library/alpine" only for docker.io itself - and Hub has no repository at its /v2 root.
  [InlineData("alpine/manifests/latest", "https://registry-1.docker.io/v2/library/alpine/manifests/latest")]
  [InlineData("alpine/blobs/sha256:abcdef", "https://registry-1.docker.io/v2/library/alpine/blobs/sha256:abcdef")]
  [InlineData("alpine/tags/list", "https://registry-1.docker.io/v2/library/alpine/tags/list")]
  [InlineData("alpine/referrers/sha256:abcdef", "https://registry-1.docker.io/v2/library/alpine/referrers/sha256:abcdef")]
  // A repository named after an API verb still expands: the boundary is the last verb, not the first.
  [InlineData("blobs/manifests/latest", "https://registry-1.docker.io/v2/library/blobs/manifests/latest")]
  // Already qualified - the caller named the repository, so leave it alone.
  [InlineData("jetbrains/teamcity-server/manifests/2024.1",
    "https://registry-1.docker.io/v2/jetbrains/teamcity-server/manifests/2024.1")]
  [InlineData("a/b/c/manifests/1", "https://registry-1.docker.io/v2/a/b/c/manifests/1")]
  // No repository named at all: the /v2/ ping (which is how a client probes our auth) and the catalog.
  [InlineData(null, "https://registry-1.docker.io/v2/")]
  [InlineData("", "https://registry-1.docker.io/v2/")]
  [InlineData("_catalog", "https://registry-1.docker.io/v2/_catalog")]
  // No API verb either, so not a repository request - whatever it is, it is not ours to rewrite.
  [InlineData("alpine", "https://registry-1.docker.io/v2/alpine")]
  [InlineData("manifests/latest", "https://registry-1.docker.io/v2/manifests/latest")]
  public void An_Unqualified_Repository_Name_Gets_The_Default_Namespace(string? remainingPath, string expected) =>
    Assert.Equal(expected, BuildHub().GetUpstreamUri(remainingPath)?.AbsoluteUri);

  [Fact]
  public void Without_A_Default_Namespace_The_Repository_Name_Passes_Through() =>
    // Which is what every other OCI prefix wants: quay, gcr, ghcr and mcr have no implicit namespace, so an
    // unqualified name there is simply a repository that does not exist.
    Assert.Equal("https://registry-1.docker.io/v2/alpine/manifests/latest",
      BuildHub(defaultNamespace: null).GetUpstreamUri("alpine/manifests/latest")?.AbsoluteUri);

  [Fact]
  public void Both_Spellings_Of_An_Unqualified_Image_Share_One_Cache_Key()
  {
    // Why the expansion is done here and not in the redirector: the key is the resolved upstream URI, so
    // expanding it before the key is derived keeps one entry instead of caching the same bytes twice.
    var hub = BuildHub();
    Assert.Equal(
      hub.GetUpstreamUri("library/alpine/manifests/latest")!.ManglePath(),
      hub.GetUpstreamUri("alpine/manifests/latest")!.ManglePath());
  }

  [Theory]
  [InlineData("/alpine/manifests/latest")] // an absolute-path reference, replacing the /v2 base
  [InlineData("//evil.example.com/v2/alpine/manifests/latest")]
  [InlineData("../alpine/manifests/latest")]
  [InlineData("x/../../alpine/manifests/latest")]
  [InlineData("%2e%2e/alpine/manifests/latest")]
  public void The_Default_Namespace_Does_Not_Rescue_A_Remainder_That_Leaves_The_Base(string remainingPath) =>
    // The expansion runs only on a URI that already passed containment, so it cannot turn a rejected
    // remainder into an accepted one - nor can it be reached by a remainder that shapes itself to look
    // unqualified.
    Assert.Null(BuildHub().GetUpstreamUri(remainingPath));

  [Fact]
  public void A_Default_Namespace_Without_An_Oci_Profile_Is_Rejected_At_Startup()
  {
    // It would silently do nothing - only the OCI request shape has a repository name to expand - so say so
    // at startup rather than leave someone wondering why their pulls still fail. Both ways of not being one:
    // a profile that is not OCI, and no profile at all.
    Assert.Throws<ArgumentException>(() => BuildHub(oci: false));
    Assert.Throws<ArgumentException>(() => Build(new CachingProxyConfig
    {
      Prefixes = [new CachingProxyPrefix("/v2/docker-hub=registry-1.docker.io/v2", DefaultNamespace: "library")],
    }));
  }

  [Theory]
  [InlineData("library/nested")] // more than one path component
  [InlineData("/library")]
  [InlineData("..")]
  [InlineData("%2f")]
  [InlineData("")]
  [InlineData(" ")]
  [InlineData("Library")] // a repository name is lowercase, per the distribution spec
  public void A_Default_Namespace_That_Is_Not_One_Path_Component_Is_Rejected_At_Startup(string defaultNamespace) =>
    // It goes straight into an upstream path, so hold it to the grammar rather than trusting the config.
    Assert.Throws<ArgumentException>(() => BuildHub(defaultNamespace));

  [Fact]
  public void A_Rewrite_Maps_The_Roots_Of_Other_Prefixes_With_Its_Profile()
  {
    // MRI-5318: a pypi.org simple index links its files on files.pythonhosted.org. Mapped: a public prefix of the
    // same profile, by the alias named after its root. Not mapped: a gated one, which an anonymous client of
    // pypi.org could not follow, nor one of another profile.
    var profiles = new Dictionary<string, CachingProfile>
    {
      ["pypi"] = new() { Rules = [new CachingRule { Pattern = "/simple(/|$)", RewriteUrls = true }] },
      ["other"] = new() { Rules = [new CachingRule { Pattern = "." }] },
    };
    var servers = Build(new CachingProxyConfig
    {
      PublicUrl = "https://cr.example",
      CachingProfiles = profiles,
      Prefixes =
      [
        new CachingProxyPrefix("/pypi.org/simple", Profile: "pypi", IsPrivate: false),
        new CachingProxyPrefix("/fph=files.pythonhosted.org/packages", Profile: "pypi", IsPrivate: false),
        new CachingProxyPrefix("/files.pythonhosted.org/packages", Profile: "pypi", IsPrivate: false),
        new CachingProxyPrefix("/pypi/p=packages.jetbrains.team/pypi/p", Profile: "pypi", IsPrivate: true),
        new CachingProxyPrefix("/elsewhere.example", Profile: "other", IsPrivate: false),
      ],
    }).ToDictionary(s => s.Prefix.Value!);

    var pypi = servers["/pypi.org/simple"].UrlRewrite!;
    Assert.Equal("https://cr.example/pypi.org/simple/", pypi.PublicRoot.AbsoluteUri);
    var other = Assert.Single(pypi.OtherRoots);
    Assert.Equal("https://files.pythonhosted.org/packages/", other.Upstream.AbsoluteUri);
    Assert.Equal("https://cr.example/files.pythonhosted.org/packages/", other.Public.AbsoluteUri);

    // A gated prefix may map public ones.
    Assert.Contains(servers["/pypi/p"].UrlRewrite!.OtherRoots, root => root.Upstream.AbsoluteUri == "https://pypi.org/simple/");
    Assert.Null(servers["/elsewhere.example"].UrlRewrite);
  }

  [Fact]
  public void An_Upstream_Auth_Entry_Without_UrlPrefixes_Is_Rejected_At_Startup()
  {
    // Such an entry matches no upstream, so the prefixes it was meant to gate would serve their cached
    // contents to anyone. The message has to name the entry: that is the only pointer to the setting.
    var config = new CachingProxyConfig
    {
      Prefixes = ["/a=packages.example.com/maven/secure"],
      UpstreamAuth = { ["half_configured"] = new UpstreamAuth { UrlPrefixes = [], ClientId = "c" } },
    };

    var error = Assert.Throws<ArgumentException>(() => new RemoteServers(config, new NullLogger<RemoteServers>()));

    Assert.Contains("half_configured", error.Message);
    Assert.Contains(nameof(UpstreamAuth.UrlPrefixes), error.Message);
  }

  [Fact]
  public void A_Bound_Upstream_Auth_Entry_Never_Has_Null_UrlPrefixes()
  {
    // `required` is a compile-time rule for object initializers, and configuration binding constructs by
    // reflection - so a deployment that set the credential half of a block but not UrlPrefixes bound to null
    // and crashed startup from inside MatchAuth's LINQ. It must bind empty and be reported by name instead.
    const string json = """
      {
        "Prefixes": [ "/a=packages.example.com/maven/secure" ],
        "UpstreamAuth": { "half_configured": { "ClientId": "c", "ClientSecret": "s" } }
      }
      """;
    var config = new ConfigurationBuilder()
      .AddJsonStream(new MemoryStream(Encoding.UTF8.GetBytes(json)))
      .Build()
      .Get<CachingProxyConfig>()!;

    Assert.Empty(config.UpstreamAuth["half_configured"].UrlPrefixes);
    var error = Assert.Throws<ArgumentException>(() => new RemoteServers(config, new NullLogger<RemoteServers>()));
    Assert.Contains("half_configured", error.Message);
  }

  [Theory]
  [InlineData("/a=h.example.com/p?x=1")]
  [InlineData("/a=h.example.com/p#f")]
  public void A_Target_With_A_Query_Or_Fragment_Is_Rejected_At_Startup(string prefix) =>
    // Such a target has no trailing-slash path to resolve against, so every request to it would resolve
    // outside the base and be rejected. Better to never start than to 400 in production.
    Assert.Throws<ArgumentException>(() => Build(prefix));

  [Fact]
  public void Upstream_Auth_Matches_By_Longest_Url_Prefix()
  {
    var hostWide = new UpstreamAuth { UrlPrefixes = ["repo.example.com/"], TokenEndpoint = new Uri("https://repo.example.com/"), ClientId = "host" };
    var pathScoped = new UpstreamAuth { UrlPrefixes = ["repo.example.com/secure/"], TokenEndpoint = new Uri("https://repo.example.com/"), ClientId = "scoped" };

    var config = new CachingProxyConfig
    {
      Prefixes =
      [
        "/a=repo.example.com/maven",        // → host-wide entry
        "/b=repo.example.com/secure/maven", // → longer, more specific entry wins
        "/c=other.example.com",             // → no match
      ],
      UpstreamAuth =
      {
        [nameof(hostWide)] = hostWide,
        [nameof(pathScoped)] = pathScoped,
      }
    };

    var servers = new RemoteServers(config, new NullLogger<RemoteServers>()).Endpoints
      .Select(e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!)
      .ToArray();

    Assert.Same(hostWide, servers.Single(s => s.Prefix == "/a").Auth);
    Assert.Same(pathScoped, servers.Single(s => s.Prefix == "/b").Auth);
    Assert.Null(servers.Single(s => s.Prefix == "/c").Auth);
  }

  [Fact]
  public void A_Url_Prefix_Covers_Only_Down_To_A_Path_Boundary()
  {
    // MRI-4837: `jcp-github` is a private Space repo and `jcp-github-mirror-public` a public one beside it.
    // A bare StartsWith made the first one's scope claim the second, gating a prefix the redirector sends
    // clients to unauthenticated, so the public mirror 401'd every request.
    var privateRepo = new UpstreamAuth
    {
      UrlPrefixes = ["packages.example.com/maven/p/ij/jcp-github"], Username = "svc", Password = "pat",
    };

    var config = new CachingProxyConfig
    {
      Prefixes =
      [
        "/gated=packages.example.com/maven/p/ij/jcp-github",              // the scope itself
        "/gated-sub=packages.example.com/maven/p/ij/jcp-github/sub",      // inside its path
        "/mirror=packages.example.com/maven/p/ij/jcp-github-mirror-public", // same characters, different repo
      ],
      UpstreamAuth = { [nameof(privateRepo)] = privateRepo },
    };

    var servers = new RemoteServers(config, new NullLogger<RemoteServers>()).Endpoints
      .Select(e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!)
      .ToArray();

    Assert.Same(privateRepo, servers.Single(s => s.Prefix == "/gated").Auth);
    Assert.Same(privateRepo, servers.Single(s => s.Prefix == "/gated-sub").Auth);
    Assert.Null(servers.Single(s => s.Prefix == "/mirror").Auth);
  }

  [Fact]
  public void A_Blank_Url_Prefix_Is_Rejected_At_Startup()
  {
    // It covers no upstream, so the entry gates nothing while looking configured - the same failing-open
    // half-configuration as an entry with no prefixes at all.
    var config = new CachingProxyConfig
    {
      Prefixes = ["/a=private.example.com/maven"],
      UpstreamAuth = { ["blank"] = new UpstreamAuth { UrlPrefixes = [" "], Username = "svc", Password = "pat" } },
    };

    Assert.Throws<ArgumentException>(() => new RemoteServers(config, new NullLogger<RemoteServers>()));
  }

  [Fact]
  public void An_Authenticated_Upstreams_Prefix_Requires_An_Inbound_Client_Jwt()
  {
    var privateRepo = new UpstreamAuth
    {
      UrlPrefixes = ["private.example.com/maven"], TokenEndpoint = new Uri("https://private.example.com/"), ClientId = "c",
    };
    // A registry account bought for rate limit is gated the same way: what it grants upstream is not
    // visible from here, so a credential counts as an access grant.
    var registryAccount = new UpstreamAuth
    {
      UrlPrefixes = ["registry-1.docker.io/"], Username = "svc", Password = "pat",
    };

    var config = new CachingProxyConfig
    {
      Prefixes =
      [
        "/a=private.example.com/maven", "/v2/docker-hub=registry-1.docker.io/v2", "/c=open.example.com",
        "/sibling=private.example.com/maven-public",
      ],
      UpstreamAuth = { [nameof(privateRepo)] = privateRepo, [nameof(registryAccount)] = registryAccount },
    };

    var gated = new RemoteServers(config, new NullLogger<RemoteServers>()).Endpoints
      .ToDictionary(
        e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!.Prefix.Value!,
        e => e.Metadata.GetMetadata<IAuthorizeData>() != null);

    Assert.True(gated["/a"]);
    Assert.True(gated["/v2/docker-hub"]);
    // Beside the scope, not inside it: a path-scoped entry must not gate a sibling whose path merely starts
    // with the same characters, or that public prefix 401s every request (MRI-4837).
    Assert.False(gated["/sibling"]);
    Assert.False(gated["/c"]); // fetched anonymously, nothing to protect
  }

  // A broad private origin declared as a catch-all scope (`packages.jetbrains.team/maven`) over
  // repositories that are individually public. Every prefix here is inside the scope and therefore carries
  // the credential; only IsPrivate says which of them is gated inbound.
  private static readonly UpstreamAuth catchAll = new()
  {
    UrlPrefixes = ["packages.example.com/maven/"], Username = "svc", Password = "pat",
  };

  private static CachingProxyConfig NestedConfig(bool? nestedIsPrivate) => new()
  {
    Prefixes =
    [
      new CachingProxyPrefix("/maven=packages.example.com/maven", IsPrivate: true),
      new CachingProxyPrefix("/public=packages.example.com/maven/p/ij/open", IsPrivate: nestedIsPrivate),
    ],
    UpstreamAuth = { [nameof(catchAll)] = catchAll },
  };

  private static Dictionary<string, (RemoteServers.RemoteServer Server, bool Gated)> BuildNested(bool? nestedIsPrivate) =>
    new RemoteServers(NestedConfig(nestedIsPrivate), new NullLogger<RemoteServers>()).Endpoints
      .ToDictionary(
        e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!.Prefix.Value!,
        e => (e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!, e.Metadata.GetMetadata<IAuthorizeData>() != null));

  [Fact]
  public void A_Public_Prefix_Nested_In_A_Private_Scope_Is_Not_Gated()
  {
    // The catch-all covers the nested repo's upstream too, and that is deliberate: it is how the nested
    // repo is fetched with our service account. Gating follows the declared privacy instead, so an
    // individually public repository under a private catch-all stays reachable without a client JWT - the
    // credential-implies-gated rule would 401 it.
    var nested = BuildNested(nestedIsPrivate: false);

    Assert.True(nested["/maven"].Gated);
    Assert.False(nested["/public"].Gated);
    Assert.Same(catchAll, nested["/public"].Server.Auth);
  }

  [Fact]
  public void A_Nested_Prefix_With_No_IsPrivate_Falls_Back_To_Its_Matched_Credential()
  {
    // Nothing said, nothing to distinguish it from the scope it sits in: it is gated. Which is why the
    // generator emits IsPrivate for every prefix - a dropped flag fails closed here, not open.
    var nested = BuildNested(nestedIsPrivate: null);

    Assert.True(nested["/public"].Gated);
    Assert.Same(catchAll, nested["/public"].Server.Auth);
  }

  [Fact]
  public void A_Nested_Prefix_Keeps_Its_Own_Route_And_Upstream()
  {
    // Routing breaks a tie between two catch-all patterns by specificity, so the longer prefix answers a
    // request under it - and it resolves against its own base, not the parent's. Both are registered, and
    // the parent cannot reach into the nested path anyway (containment is scoped to the configured base).
    var nested = BuildNested(nestedIsPrivate: false);

    Assert.Equal("https://packages.example.com/maven/p/ij/open/a.jar",
      nested["/public"].Server.GetUpstreamUri("a.jar")?.AbsoluteUri);
    Assert.Equal("https://packages.example.com/maven/p/ij/open/a.jar",
      nested["/maven"].Server.GetUpstreamUri("p/ij/open/a.jar")?.AbsoluteUri);
    Assert.Null(nested["/public"].Server.GetUpstreamUri("/maven/p/ij/other/a.jar"));

    var patterns = new RemoteServers(NestedConfig(false), new NullLogger<RemoteServers>()).Endpoints
      .Cast<RouteEndpoint>().Select(e => e.RoutePattern.RawText!).ToArray();
    Assert.Equal(["/maven/{**path}", "/public/{**path}"], patterns);
  }

  [Fact]
  public void A_Public_OCI_Mirror_Nested_In_A_Gated_Registry_Keeps_The_Probe_Challenged()
  {
    // A registry client picks its auth strategy for the whole host from the GET /v2/ probe, so one gated
    // OCI prefix has to challenge it - carving a public mirror out of a gated registry must not un-gate the
    // probe for everything else. The mirror itself stays open on its own route.
    var registry = new UpstreamAuth
    {
      UrlPrefixes = ["registry.example.com/v2/p/"], Username = "svc", Password = "pat",
    };
    var config = new CachingProxyConfig
    {
      Prefixes =
      [
        new CachingProxyPrefix("/v2/jetbrains=registry.example.com/v2/p", Profile: "docker", IsPrivate: true),
        new CachingProxyPrefix("/v2/mirror=registry.example.com/v2/p/ij/open", Profile: "docker", IsPrivate: false),
      ],
      CachingProfiles = { ["docker"] = new CachingProfile { Oci = true } },
      UpstreamAuth = { [nameof(registry)] = registry },
    };

    var remoteServers = new RemoteServers(config, new NullLogger<RemoteServers>());
    var gated = remoteServers.Endpoints.ToDictionary(
      e => e.Metadata.GetMetadata<RemoteServers.RemoteServer>()!.Prefix.Value!,
      e => e.Metadata.GetMetadata<IAuthorizeData>() != null);

    Assert.True(remoteServers.HasGatedOciPrefix);
    Assert.True(gated["/v2/jetbrains"]);
    Assert.False(gated["/v2/mirror"]);
  }

  [Fact]
  public void A_Matched_Entry_With_No_Credential_Is_Warned_About()
  {
    // The shape a half-configured secret takes: the entry gates its prefix inbound, so it looks
    // configured, while nothing is sent upstream. An OCI upstream then mints its registry token
    // anonymously, which a private repository answers with a 403 that names no missing account.
    var halfConfigured = new UpstreamAuth { UrlPrefixes = ["registry.example.com/v2/private"] };
    var account = new UpstreamAuth
    {
      UrlPrefixes = ["registry.example.com/v2/mirror"], Username = "svc", Password = "pat",
    };

    var config = new CachingProxyConfig
    {
      Prefixes = ["/v2/private=registry.example.com/v2/private", "/v2/mirror=registry.example.com/v2/mirror"],
      UpstreamAuth = { [nameof(halfConfigured)] = halfConfigured, [nameof(account)] = account },
    };

    var logger = new WarningLogger();
    _ = new RemoteServers(config, logger);

    var warning = Assert.Single(logger.Warnings);
    Assert.Equal(Event.IncompleteUpstreamAuth, warning.Event);
    Assert.Contains(nameof(halfConfigured), warning.Message);
    Assert.Contains("/v2/private", warning.Message);
  }

  [Fact]
  public void A_Matched_Entry_With_No_Credential_For_An_S3_Bucket_Is_Not_Warned_About()
  {
    var bucket = new UpstreamAuth { UrlPrefixes = ["mirror.s3.eu-west-1.amazonaws.com/"] };
    var config = new CachingProxyConfig
    {
      Prefixes = ["/files=mirror.s3.eu-west-1.amazonaws.com"],
      UpstreamAuth = { [nameof(bucket)] = bucket },
    };

    var logger = new WarningLogger();
    _ = new RemoteServers(config, logger);

    Assert.Empty(logger.Warnings);
  }

  private static RouteValueDictionary Values(string owner, string repo) => new() { ["owner"] = owner, ["repo"] = repo };

  [Fact]
  public void A_Template_Keeps_Its_Literal_Head_As_The_Remote_Uri()
  {
    var server = Assert.Single(Build("/github.com/{owner}/{repo}/releases/download"));
    Assert.Equal("https://github.com/", server.RemoteUri.AbsoluteUri);
    Assert.Equal(["{owner}", "{repo}", "releases", "download"], server.UpstreamTemplate!);
    Assert.Equal("https://github.com/{owner}/{repo}/releases/download/", server.Upstream);

    var pattern = new RemoteServers(new CachingProxyConfig { Prefixes = ["/github.com/{owner}/{repo}/releases/download"] },
      new NullLogger<RemoteServers>()).Endpoints.Cast<RouteEndpoint>().Single().RoutePattern.RawText;
    Assert.Equal("/github.com/{owner}/{repo}/releases/download/{**path}", pattern);
  }

  [Fact]
  public void A_Template_Resolves_Each_Owner_To_The_Key_Its_Plain_Prefix_Has()
  {
    // Every (owner, repo) is its own upstream, and the key is the one a literal prefix for the same repository
    // had, so replacing those with a template keeps what they cached.
    var servers = Build("/github.com/{owner}/{repo}/releases/download", "/gh/{owner}/{repo}=github.com/{owner}/{repo}/releases/download",
      "/github.com/JetBrains/kotlin/releases/download");
    var template = servers[0];

    Assert.Equal("https://github.com/JetBrains/kotlin/releases/download/v2.0/kotlin.zip",
      template.GetUpstreamUri("v2.0/kotlin.zip", Values("JetBrains", "kotlin"))?.AbsoluteUri);
    Assert.Equal(servers[2].GetUpstreamUri("v2.0/kotlin.zip")!.ManglePath(),
      template.GetUpstreamUri("v2.0/kotlin.zip", Values("JetBrains", "kotlin"))!.ManglePath());
    Assert.Equal(servers[2].GetUpstreamUri("v2.0/kotlin.zip")!.ManglePath(),
      servers[1].GetUpstreamUri("v2.0/kotlin.zip", Values("JetBrains", "kotlin"))!.ManglePath());
    Assert.NotEqual(template.GetUpstreamUri("v1/a.zip", Values("a", "b"))!.ManglePath(),
      template.GetUpstreamUri("v1/a.zip", Values("a", "c"))!.ManglePath());
    Assert.Equal("https://github.com/o/r/releases/download/", template.GetUpstreamUri(null, Values("o", "r"))?.AbsoluteUri);
  }

  [Theory]
  [InlineData(".")]
  [InlineData("..")]
  [InlineData("%2e%2e")] // what "%252e%252e" decodes to, which System.Uri would collapse to ".."
  [InlineData("a%2Fb")]  // Kestrel keeps an escaped slash escaped
  [InlineData("a/b")]
  [InlineData("a b")]
  [InlineData("")]
  public void A_Template_Value_That_Is_Not_One_Plain_Segment_Is_Rejected(string owner)
  {
    // Spliced into the path unescaped, so a dot segment or an escape would move the base itself, past the
    // containment check that is measured against that base.
    var server = Assert.Single(Build("/github.com/{owner}/{repo}/releases/download"));
    Assert.Null(server.GetUpstreamUri("v1/a.zip", Values(owner, "r")));
  }

  [Fact]
  public void A_Template_Without_Its_Route_Values_Resolves_Nothing()
  {
    var server = Assert.Single(Build("/github.com/{owner}/{repo}/releases/download"));
    Assert.Null(server.GetUpstreamUri("v1/a.zip"));
    Assert.Null(server.GetUpstreamUri("v1/a.zip", new RouteValueDictionary { ["owner"] = "o" }));
  }

  [Theory]
  [InlineData("/x/a.zip")]
  [InlineData("../../other/releases/download/a.zip")]
  [InlineData("%2e%2e/%2e%2e/other/releases/download/a.zip")]
  [InlineData("https://evil.example/a.zip")]
  public void A_Template_Remainder_Stays_Inside_Its_Concrete_Base(string remainingPath)
  {
    var server = Assert.Single(Build("/github.com/{owner}/{repo}/releases/download"));
    Assert.Null(server.GetUpstreamUri(remainingPath, Values("o", "r")));
  }

  [Theory]
  [InlineData("/gh/{owner}=github.com/x")]                     // alias placeholder unused upstream
  [InlineData("/gh=github.com/{owner}")]                       // upstream placeholder with no value
  [InlineData("/gh/{owner}=github.com/{repo}")]
  [InlineData("/gh/{owner}/{repo}=github.com/{owner}/{owner}")]
  [InlineData("/gh/{owner}={owner}.github.io/x")]              // never in the host
  [InlineData("/gh/{owner}=https://{owner}.example.com/x")]
  [InlineData("/gh/{owner}=example.com:{owner}/x")]
  [InlineData("/gh/{owner}=github.com/v{owner}")]              // whole segments only
  [InlineData("/gh/v{owner}=github.com/{owner}")]
  [InlineData("/gh/{owner}=github.com/{owner}}")]
  [InlineData("/gh/{owner?}=github.com/{owner}")]
  [InlineData("/gh/{owner:int}=github.com/{owner}")]
  [InlineData("/gh/{owner=x}=github.com/{owner}")]
  [InlineData("/gh/{**owner}=github.com/{owner}")]
  [InlineData("/gh/{path}=github.com/{path}")]                 // the catch-all's own name
  [InlineData("/gh/{own_er}=github.com/{own_er}")]
  [InlineData("/gh/{owner=github.com/{owner}")]
  [InlineData("/gh/{owner}=github.com/{owner}/x?y")]
  public void A_Malformed_Template_Is_Rejected_At_Startup(string prefix) =>
    Assert.Throws<ArgumentException>(() => Build(prefix));

  [Fact]
  public void A_Template_Is_Refused_A_Namespace_Or_Rewrite_At_Startup()
  {
    Assert.Throws<ArgumentException>(() => Build(new CachingProxyConfig
    {
      CachingProfiles = { ["docker"] = new CachingProfile { Oci = true } },
      Prefixes = [new CachingProxyPrefix("/v2/{owner}=registry.example.com/v2/{owner}", Profile: "docker", DefaultNamespace: "library")],
    }));
    Assert.Throws<ArgumentException>(() => Build(new CachingProxyConfig
    {
      PublicUrl = "https://cr.example",
      CachingProfiles = { ["pypi"] = new CachingProfile { Rules = [new CachingRule { Pattern = ".", RewriteUrls = true }] } },
      Prefixes = [new CachingProxyPrefix("/pypi/{owner}=pypi.example.com/{owner}", Profile: "pypi")],
    }));
  }

  [Fact]
  public void A_Template_Stays_Out_Of_Every_Upstream_Auth_Scope()
  {
    // The private prefix's cache entries are keyed by the same upstream URL, and only it may serve them. Its
    // scope is matched like any other, down to a path boundary and in any case.
    var servers = Build(new CachingProxyConfig
    {
      Prefixes =
      [
        "/github.com/{owner}/{repo}/releases/download",
        "/github.com/JetBrains/jbdu/releases/download",
      ],
      UpstreamAuth =
      {
        ["jbdu"] = new UpstreamAuth { UrlPrefixes = ["github.com/JetBrains/jbdu/releases/download/"], Username = "u", Password = "p" },
        ["owned"] = new UpstreamAuth { UrlPrefixes = ["github.com/owned/"], Username = "u", Password = "p" },
      },
    });
    var template = servers[0];

    Assert.Null(template.GetUpstreamUri("v1/a.zip", Values("JetBrains", "jbdu")));
    Assert.Null(template.GetUpstreamUri(null, Values("JetBrains", "jbdu")));
    Assert.Null(template.GetUpstreamUri("v1/a.zip", Values("jetbrains", "JBDU")));
    Assert.Null(template.GetUpstreamUri("v1/a.zip", Values("owned", "r")));
    Assert.NotNull(template.GetUpstreamUri("v1/a.zip", Values("JetBrains", "jbdu2")));
    Assert.NotNull(servers[1].GetUpstreamUri("v1/a.zip"));
  }

  [Fact]
  public void A_Template_Takes_The_Credential_That_Covers_Its_Head_And_No_Other()
  {
    // The head is what the credential is matched on, so the template fetches every repository under it with
    // that credential and is gated like any credentialed prefix. A narrower scope of another entry is still
    // that entry's: neither its cache entries nor its upstream paths are this template's to serve.
    var org = new UpstreamAuth { UrlPrefixes = ["github.com/JetBrains/"], Username = "u", Password = "p" };
    var other = new UpstreamAuth { UrlPrefixes = ["github.com/JetBrains/special/"], Username = "v", Password = "q" };
    var endpoint = Assert.Single(new RemoteServers(new CachingProxyConfig
    {
      Prefixes = ["/github.com/JetBrains/{repo}/releases/download"],
      UpstreamAuth = { [nameof(org)] = org, [nameof(other)] = other },
    }, new NullLogger<RemoteServers>()).Endpoints);
    var template = endpoint.Metadata.GetMetadata<RemoteServers.RemoteServer>()!;

    Assert.Same(org, template.Auth);
    Assert.NotNull(endpoint.Metadata.GetMetadata<IAuthorizeData>());
    var values = new RouteValueDictionary { ["repo"] = "jbdu" };
    Assert.Equal("https://github.com/JetBrains/jbdu/releases/download/v1/a.zip",
      template.GetUpstreamUri("v1/a.zip", values)?.AbsoluteUri);
    Assert.Null(template.GetUpstreamUri("v1/a.zip", new RouteValueDictionary { ["repo"] = "special" }));
  }

  [Fact]
  public void A_Credentialed_Template_Must_Reach_Its_Upstream_Over_Https()
  {
    Assert.Throws<ArgumentException>(() => Build(new CachingProxyConfig
    {
      Prefixes = ["/gh/{repo}=http://github.example.com/org/{repo}"],
      UpstreamAuth = { ["org"] = new UpstreamAuth { UrlPrefixes = ["github.example.com/org/"], Username = "u", Password = "p" } },
    }));
  }

  [Fact]
  public void A_Rejected_Path_Binds_To_Every_Prefix_Its_Profiles_Do_Not_Name()
  {
    var servers = Build(RejectingConfig());

    var entitled = servers.Single(server => server.Prefix == "/m");
    Assert.Empty(entitled.RejectedPaths);
    Assert.Null(entitled.RejectionFor("/m/org/foo/maven-metadata.xml"));

    foreach (var prefix in new[] { "/n", "/plain" })
    {
      var refused = servers.Single(server => server.Prefix == prefix);
      Assert.Single(refused.RejectedPaths);
      var rejection = refused.RejectionFor($"{prefix}/org/foo/maven-metadata.xml");
      Assert.NotNull(rejection);
      Assert.Equal(HttpStatusCode.BadRequest, rejection!.Response.StatusCode);
      Assert.Equal("wrong kind of repository", Encoding.UTF8.GetString(rejection.Response.Body!));

      Assert.Null(refused.RejectionFor($"{prefix}/org/foo/1.0/foo-1.0.jar"));
      Assert.Null(refused.RejectionFor($"{prefix}/maven-metadata.xml.bak"));
    }
  }

  [Fact]
  public void A_Rejected_Path_Entitling_No_Profile_Takes_The_Shape_Out_Of_Service()
  {
    // Empty Profiles is a retirement, not a no-op.
    var servers = Build(new CachingProxyConfig
    {
      CachingProfiles = { ["maven"] = new CachingProfile() },
      RejectedPaths = [new RejectedPath { Pattern = @"/retired\.xml$" }],
      Prefixes = [new CachingProxyPrefix("/m=a", Profile: "maven"), "/plain=b"],
    });

    foreach (var server in servers)
    {
      var rejection = server.RejectionFor($"{server.Prefix}/retired.xml");
      Assert.NotNull(rejection);
      Assert.NotEmpty(rejection!.Response.Body!);
    }
  }

  [Fact]
  public void A_Rejected_Path_Naming_An_Unknown_Profile_Is_Refused_At_Startup()
  {
    // A typo binds the entry to the prefixes it names as entitled, and the 400 looks intended.
    var config = new CachingProxyConfig
    {
      CachingProfiles = { ["maven"] = new CachingProfile() },
      RejectedPaths = [new RejectedPath { Pattern = @"/maven-metadata\.xml$", Profiles = ["mavan"] }],
      Prefixes = ["/a"],
    };

    var error = Assert.Throws<ArgumentException>(() => new RemoteServers(config, new NullLogger<RemoteServers>()));

    Assert.Contains("mavan", error.Message);
    Assert.Contains("maven", error.Message);
  }

  [Fact]
  public void A_Rejected_Path_With_An_Unparseable_Pattern_Is_Refused_At_Startup() =>
    Assert.ThrowsAny<ArgumentException>(() => Build(new CachingProxyConfig
    {
      RejectedPaths = [new RejectedPath { Pattern = "/unbalanced((" }],
      Prefixes = ["/a"],
    }));

  // Three prefixes: entitled, profiled otherwise, unprofiled.
  private static CachingProxyConfig RejectingConfig() => new()
  {
    CachingProfiles =
    {
      ["maven"] = new CachingProfile(),
      ["npm"] = new CachingProfile(),
    },
    RejectedPaths =
    [
      new RejectedPath
      {
        Pattern = @"/(?:maven-metadata|archetype-catalog)\.xml(?:\.(?:sha1|md5|sha256|sha512|asc))?$",
        Profiles = ["maven"],
        Message = "wrong kind of repository",
      },
    ],
    Prefixes =
    [
      new CachingProxyPrefix("/m=a", Profile: "maven"),
      new CachingProxyPrefix("/n=b", Profile: "npm"),
      "/plain=c",
    ],
  };

  // Collects what RemoteServers logged at Warning or above, so a startup misconfiguration can be asserted
  // on. The per-prefix Information lines are dropped, since IsEnabled gates them out.
  private sealed class WarningLogger : ILogger<RemoteServers>
  {
    public List<(EventId Event, string Message)> Warnings { get; } = [];

    public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
    public IDisposable BeginScope<TState>(TState state) where TState : notnull => new Scope();

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
      Func<TState, Exception?, string> formatter)
    {
      if (IsEnabled(logLevel)) Warnings.Add((eventId, formatter(state, exception)));
    }

    private sealed class Scope : IDisposable
    {
      public void Dispose() {}
    }
  }
}
