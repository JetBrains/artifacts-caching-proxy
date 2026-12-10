using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Mime;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using Xunit.Abstractions;

namespace JetBrains.CachingProxy.Tests;

// TODO: Negative caching expiration per status code
// TODO: Switch to real server in tests
[SuppressMessage("ReSharper", "UnusedParameter.Local")]
public class CachingProxyTest : IAsyncLifetime, IClassFixture<UpstreamTestServer>
{
  private readonly ITestOutputHelper myOutput;
  private readonly IHost myHost;
  private readonly TestServer myServer;
  private readonly string myTempDirectory;
  private readonly UpstreamTestServer myUpstreamServer;
  private readonly CachingProxyConfig myConfig;
  private readonly FakeTimeProvider myTimeProvider;
  // What the proxy logged at Warning or above, for a test that asserts something is - or is not - logged.
  private readonly WarningCollector myWarnings = new();
  // Extra hosts spun up by individual tests (e.g. with a custom freshness profile), stopped on dispose.
  private readonly List<IHost> myExtraHosts = [];

  private const string PublicUrl = "https://cache-redirector.example/";
  private const string PublicNugetUrl = PublicUrl + "real-nuget-rewrite/";

  public CachingProxyTest(ITestOutputHelper output, UpstreamTestServer upstreamServer)
  {
    myOutput = output;
    myTempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(myTempDirectory);

    myConfig = new CachingProxyConfig
    {
      LocalCachePath = myTempDirectory,
      CachingProfiles = new Dictionary<string, CachingProfile>
      {
        // The Maven profile: mutable metadata is revalidated hourly, SNAPSHOTs daily, and everything
        // else (immutable coordinates) matches no rule => cached forever.
        ["maven"] = new()
        {
          Rules =
          [
            new CachingRule { Pattern = @"maven-metadata\.xml(\..+)?$", RefreshAfter = TimeSpan.FromHours(1) },
            new CachingRule { Pattern = @"archetype-catalog\.xml(\..+)?$", RefreshAfter = TimeSpan.FromHours(1) },
            new CachingRule { Pattern = "-SNAPSHOT", RefreshAfter = TimeSpan.FromDays(1) },
          ]
        },
        // Exercises the Redirect rule action: any path is always 307-redirected to the upstream.
        ["redirect-all"] = new() { Rules = [new CachingRule { Pattern = ".", Redirect = true }] },
        // The npm profile (full-only packument caching): security/search redirect (dynamic), tarballs
        // are cached forever (immutable), and everything else — packuments, version docs, dist-tags —
        // is cached with a short freshness window and revalidated.
        ["npm"] = new()
        {
          Rules =
          [
            new CachingRule { Pattern = "-/npm/v1/security/", Redirect = true },
            new CachingRule { Pattern = "-/v1/search", Redirect = true },
            new CachingRule { Pattern = @"\.tgz$" },
            new CachingRule { Pattern = ".", RefreshAfter = TimeSpan.FromHours(1) },
          ]
        },
        // The nuget profile, in the shipped order (appsettings.json): package content under
        // {id}/{version}/ is immutable and cached forever, every index document over the feed grows and
        // revalidates on a five-minute window. Nothing redirects - a synthesized service index advertises
        // NuGet's query-carrying endpoints away from these prefixes entirely.
        ["nuget"] = new()
        {
          Rules =
          [
            new CachingRule { Pattern = @"\.nupkg$" },
            new CachingRule { Pattern = @"\.snupkg$" },
            new CachingRule { Pattern = @"\.nuspec$" },
            new CachingRule { Pattern = "/v3/registration[^/]*/", RefreshAfter = TimeSpan.FromMinutes(5), RewriteUrls = true },
            new CachingRule { Pattern = @"/v3/vulnerabilities/index\.json$", RefreshAfter = TimeSpan.FromMinutes(5), RewriteUrls = true },
            new CachingRule { Pattern = ".", RefreshAfter = TimeSpan.FromMinutes(5) },
          ]
        },
        // The docker profile, in the shipped order (appsettings.json): digest-addressed blobs and
        // manifests are content-addressed and cached forever, tag-addressed content revalidates on a
        // short window, _catalog is a dynamic listing. Oci makes the prefix speak the registry token
        // dance upstream.
        ["docker"] = new()
        {
          Oci = true,
          Rules =
          [
            new CachingRule { Pattern = @"/blobs/[a-z0-9]+(?:[+._-][a-z0-9]+)*:[0-9a-fA-F]{32,}$" },
            new CachingRule { Pattern = @"/manifests/[a-z0-9]+(?:[+._-][a-z0-9]+)*:[0-9a-fA-F]{32,}$", VaryByAccept = true },
            new CachingRule { Pattern = "/manifests/", RefreshAfter = TimeSpan.FromMinutes(5), VaryByAccept = true },
            new CachingRule { Pattern = "/tags/list", RefreshAfter = TimeSpan.FromMinutes(5) },
            new CachingRule { Pattern = "/referrers/", RefreshAfter = TimeSpan.FromMinutes(5) },
            new CachingRule { Pattern = "/_catalog", Redirect = true },
            new CachingRule { Pattern = ".", RefreshAfter = TimeSpan.FromMinutes(5) },
          ]
        },
        // The pypi profile, in the shipped order (appsettings.json): the PEP 503/691 simple index is the
        // one content-negotiated endpoint here and revalidates on upstream's own max-age=600, while every
        // distribution shape is immutable - PyPI has rejected the re-upload of a filename since 2018 -
        // and is cached forever. The index rule comes first so that no eternal rule can pin a growing
        // index, under any alias. Nothing redirects: this profile carries private Space feeds too.
        ["pypi"] = new()
        {
          Rules =
          [
            new CachingRule { Pattern = "/simple(/|$)", RefreshAfter = TimeSpan.FromMinutes(10), VaryByAccept = true, RewriteUrls = true },
            new CachingRule { Pattern = "/packages/" },
            new CachingRule { Pattern = @"\.(?:whl|egg|tgz|zip|exe|msi)$" },
            new CachingRule { Pattern = @"\.tar\.(?:gz|bz2|xz|Z)$" },
            new CachingRule { Pattern = @"\.metadata$" },
            new CachingRule { Pattern = ".", RefreshAfter = TimeSpan.FromMinutes(10) },
          ]
        },
      },
      // The shipped entry (appsettings.json).
      RejectedPaths =
      [
        new RejectedPath
        {
          Pattern = @"/(?:(?:maven-metadata|archetype-catalog)\.xml|[^/]+\.(?:pom|module))(?:\.(?:sha1|md5|sha256|sha512|asc))?$",
          Profiles = ["maven"],
          Message = "This alias is not a Maven repository; remove it from your repository list",
        },
      ],
      Prefixes =
      [
        "/repo1.maven.org/maven2",
        "/198.51.100.9",
        "/plugins.gradle.org/m2",
        "/registry.npmjs.org",
        "/unknown_host.xyz",
        // Overlapping prefixes, deliberately listed shortest-first: the more specific prefix must win
        // regardless of declaration order. The shorter one points at a non-existent upstream subpath so
        // that a wrong (shorter) match yields a 404 instead of the expected body.
        $"/overlap={upstreamServer.Url}wrong/",
        $"/overlap/nested={upstreamServer.Url}",
        new CachingProxyPrefix($"/real={upstreamServer.Url}", Profile: "maven"),
        new CachingProxyPrefix($"/real-redirect={upstreamServer.Url}", Profile: "redirect-all"),
        new CachingProxyPrefix($"/real-npm={upstreamServer.Url}", Profile: "npm"),
        new CachingProxyPrefix($"/real-nuget={upstreamServer.Url}", Profile: "nuget"),
        new CachingProxyPrefix($"/real-nuget-rewrite={upstreamServer.Url}", Profile: "nuget"),
        new CachingProxyPrefix($"/real-pypi={upstreamServer.Url}", Profile: "pypi"),
        // pypi.org and files.pythonhosted.org in miniature: an index prefix whose files sit under another one.
        new CachingProxyPrefix($"/real-pypi-index={upstreamServer.Url}pypi-index", Profile: "pypi"),
        new CachingProxyPrefix($"/real-pypi-files={upstreamServer.Url}pypi-files", Profile: "pypi"),
        // An OCI prefix carries the "/v2" on both sides, exactly as config-gen emits it: the client
        // inserts "/v2/" after the host itself, so the alias is "/v2/<name>" and the origin ends in /v2.
        new CachingProxyPrefix($"/v2/real-docker={upstreamServer.Url}v2", Profile: "docker"),
        new CachingProxyPrefix($"/real-custom-ttl={upstreamServer.Url}", new CacheDuration
        {
          [HttpStatusCode.OK] = TimeSpan.FromMinutes(30),
          [HttpStatusCode.NotFound] = TimeSpan.FromMinutes(15),
        })
      ],
      MinimumFreeDiskSpaceMb = 2,
      UserAgentComment = "(+mailto:cache-redirector@jetbrains.com)",
      PublicUrl = PublicUrl,
      CleanupInterval = "* 0 * * *",
      CleanupPeriod =  TimeSpan.FromDays(1)
    };

    // Start the fake clock at the real "now" so it shares an era with FusionCache, which derives
    // its L1 entry AbsoluteExpiration from the real system clock (it has no TimeProvider hook).
    // With the default year-2000 epoch, advancing the fake clock would never reach the ~year-2026
    // expiration and cache entries would never evict. See ResponseCacheTest for the full rationale.
    myTimeProvider = new FakeTimeProvider(DateTimeOffset.UtcNow);
    myHost = new HostBuilder()
      .ConfigureWebHost(webHostBuilder =>
      {
        webHostBuilder
          .UseTestServer()
          .ConfigureAppConfiguration(cfg =>
            cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(myConfig))))
          .ConfigureOurServices()
          .ConfigureServices(services => services
            .AddSingleton(myConfig)
            .AddSingleton<ILoggerProvider>(myWarnings)
            .Replace(ServiceDescriptor.Singleton<TimeProvider>(myTimeProvider)))
          .Configure((context, builder) => builder.ConfigureOurApp(context.Configuration));
      })
      .Build();
    myServer = myHost.GetTestServer();

    myUpstreamServer = upstreamServer;
  }

  [Fact]
  public async Task Health_OK()
  {
    await AssertGetResponse("/health", HttpStatusCode.OK,
      (message, bytes) =>
      {
        Assert.Equal("OK", Encoding.UTF8.GetString(bytes));
      });
  }

  [Fact]
  public async Task Caching_Works()
  {
    await AssertGetResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("application/java-archive", message.Content.Headers.ContentType?.ToString());
        Assert.Equal(11541, GetContentLength(message));
        Assert.Equal(11541, bytes.Length);
        Assert.Equal("eca06bb19a4f55673f8f40d0a20eb0ee0342403ee5856b890d6c612e5facb027", SHA256(bytes));
        Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", message.Content.Headers.GetValues("Last-Modified").Single());
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });

    await AssertGetResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(11541, GetContentLength(message));
        Assert.Equal("application/java-archive", message.Content.Headers.ContentType?.ToString());
        Assert.Equal(11541, bytes.Length);
        Assert.Equal("eca06bb19a4f55673f8f40d0a20eb0ee0342403ee5856b890d6c612e5facb027", SHA256(bytes));
        Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", message.Content.Headers.GetValues("Last-Modified").Single());
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });

    Assert.Equal(11541, new FileInfo(
      Path.Combine(myTempDirectory, "2b/0b/2b0b5f703eb2ed34d6f0c4fb31fa6f3dc4d224f91ec8aaa51bc36f518ca54168.jar")).Length);
  }

  [Fact]
  public async Task Get_Followed_By_Head()
  {
    await AssertGetResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));

    await AssertHeadResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(11541, GetContentLength(message));
        Assert.Equal("application/java-archive", message.Content.Headers.ContentType?.ToString());
        Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", message.Content.Headers.GetValues("Last-Modified").Single());
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Files_In_Hierarchy()
  {
    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
    await AssertGetResponse("/real/a.jar/b.jar", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));

    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK, (message, bytes) =>           AssertStatusHeader(message, CachingProxyStatus.HIT));
    await AssertGetResponse("/real/a.jar/b.jar", HttpStatusCode.OK, (message, bytes) =>           AssertStatusHeader(message, CachingProxyStatus.HIT));
  }

  [Fact]
  public async Task Remote_CacheHtmlFile()
  {
    await AssertGetResponse("/real/a.html", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
  }

  [Fact]
  public async Task An_Upstream_Body_Is_Served_With_Nosniff()
  {
    // The upstream picks the Content-Type of what we replay on our own origin; nosniff keeps a browser from
    // second-guessing it into HTML (MRI-6098). Twice, so both the fetch and the stored copy are covered.
    for (var i = 0; i < 2; i++)
      await AssertGetResponse("/real/a.html", HttpStatusCode.OK, (message, _) =>
        Assert.Equal("nosniff", string.Join(",", message.Headers.GetValues("X-Content-Type-Options"))));
  }

  [Fact]
  public async Task File_Name_With_Spaces()
  {
    await AssertGetResponse("/real/name with spaces.jar", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
  }

  [Fact]
  public async Task Content_Encoding_Is_Preserved()
  {
    await AssertGetResponse("/real/gzipEncoding.txt", HttpStatusCode.OK, (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        // 37 - gzipped response length
        Assert.Equal(37, bytes.Length);
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      }
    );

    await AssertGetResponse("/real/gzipEncoding.txt", HttpStatusCode.OK, (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(37, GetContentLength(message));
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      }
    );
  }

  [Fact]
  public async Task Content_Encoding_Is_Preserved_Head_Request()
  {
    await AssertHeadResponse("/real/gzipEncoding.txt", HttpStatusCode.OK, message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        // 37 - gzipped response length
        Assert.Equal(37, GetContentLength(message));
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      }
    );

    await AssertHeadResponse("/real/gzipEncoding.txt", HttpStatusCode.OK, message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        // 37 - gzipped response length
        Assert.Equal(37, GetContentLength(message));
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      }
    );
  }

  [Fact]
  public async Task Content_Encoding_Is_Cached_For_Head_Response()
  {
    await AssertGetResponse("/real/gzipEncoding.txt", HttpStatusCode.OK, (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        // 37 - gzipped response length
        Assert.Equal(37, bytes.Length);
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      }
    );

    await AssertHeadResponse("/real/gzipEncoding.txt", HttpStatusCode.OK, message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        // 37 - gzipped response length
        Assert.Equal(37, GetContentLength(message));
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      }
    );
  }

  [Fact]
  public async Task Only_Gzip_Encoding_Supported_In_Content_Encoding()
  {
    await AssertGetResponse("/real/fakeBrEncoding.txt", HttpStatusCode.ServiceUnavailable, (message, bytes) =>
    {
      Assert.Equal($"{myUpstreamServer.Url}fakeBrEncoding.txt returned Content-Encoding 'br' which is not supported", Encoding.UTF8.GetString(bytes));
    });
  }

  [Fact]
  public async Task Multiple_Encodings_Are_Not_Supported_In_Content_Encoding()
  {
    await AssertGetResponse("/real/fakeMultipleEncodings.txt", HttpStatusCode.ServiceUnavailable, (message, bytes) =>
    {
      Assert.Equal($"{myUpstreamServer.Url}fakeMultipleEncodings.txt returned multiple Content-Encoding which is not allowed: deflate, gzip", Encoding.UTF8.GetString(bytes));
    });
  }

  [Fact]
  public async Task File_Name_With_Plus()
  {
    await AssertGetResponse("/real/name+with+plus.jar", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
  }

  [Fact]
  public async Task Path_With_At_Symbol()
  {
    await AssertGetResponse("/real/@username/package/-/package-3.1.2.tgz", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
  }

  [Theory]
  // The go command percent-encodes the '!' of its uppercase escape; either spelling is the same path.
  [InlineData("/real/github.com/!microsoft/go-winio/@v/v0.6.2.info")]
  [InlineData("/real/github.com/%21microsoft/go-winio/@v/v0.6.2.info")]
  public async Task Path_With_Go_Uppercase_Escape(string url)
  {
    await AssertGetResponse(url, HttpStatusCode.OK, (message, bytes) => Assert.Equal("go-winio-info", Encoding.UTF8.GetString(bytes)));
  }

  [Theory]
  [InlineData("/real/git.sr.ht/~sbinet/gg/@v/v0.3.1.mod")]
  [InlineData("/real/git.sr.ht/%7Esbinet/gg/@v/v0.3.1.mod")]
  public async Task Path_With_Go_Tilde(string url)
  {
    await AssertGetResponse(url, HttpStatusCode.OK, (message, bytes) => Assert.Equal("gg-mod", Encoding.UTF8.GetString(bytes)));
  }

  [Fact]
  public async Task Path_With_Percent_Encoded_Slash()
  {
    // npm scoped packages use %2f in registry URLs (e.g. @types%2fserve-index).
    // The %2f must be accepted (not rejected as BAD_REQUEST) and proxied to the upstream.
    await AssertGetResponse("/real/@scope%2fpackage", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("scoped-package-content", Encoding.UTF8.GetString(bytes));
      });

    // Direct guard: the proxy must forward the slash still percent-encoded, not as a real '/'.
    // (Hex case may be normalized by System.Uri, so compare case-insensitively.)
    Assert.Contains("@scope%2f", myUpstreamServer.LastRawTarget, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("@scope/package", myUpstreamServer.LastRawTarget);
  }

  [Theory]
  // What reaches the proxy once decoded is %2e, %41, ...: the client double-encoded an unreserved character,
  // and the upstream would get it decoded once more. Every rule matches the form with the escape in it.
  [InlineData("/real/maven-metadata%252exml")]
  [InlineData("/real/%2541.jar")]
  [InlineData("/real/a%255Fb.jar")]
  [InlineData("/real/a%257Eb.jar")]
  [InlineData("/real/a%2532.jar")]
  public async Task A_Double_Encoded_Unreserved_Character_Is_Bad_Request(string url)
  {
    // MRI-6098: the rules and the fetch must read one path.
    await AssertGetResponse(url, HttpStatusCode.BadRequest, (message, bytes) =>
    {
      AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
      Assert.Equal("Invalid request path", Encoding.UTF8.GetString(bytes));
    });
  }

  [Theory]
  // A reserved character is escaped the same way in the request and in the upstream URI, so it carries no
  // second meaning: these stay ordinary requests.
  [InlineData("/real/@scope%252fpackage")]
  [InlineData("/real/name%2520with%2520escapes.jar")]
  public async Task A_Double_Encoded_Reserved_Character_Is_Not_Refused(string url)
  {
    using var response = await myServer.CreateRequest(url).GetAsync();
    Assert.NotEqual(HttpStatusCode.BadRequest, response.StatusCode);
  }

  [Fact]
  public async Task Path_With_Multiple_Slashes_Is_Bad_Request()
  {
    // A degenerate URL such as "/maven-central////-.jar": the catch-all captures "///-.jar", a network-path
    // reference whose authority is empty, so it does not resolve against the base at all - one of the
    // remainders GetUpstreamUri reports by returning null. 400 BAD_REQUEST, not a 500.
    await AssertGetResponse("/real////-.jar", HttpStatusCode.BadRequest,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
        Assert.Equal("Invalid request path", Encoding.UTF8.GetString(bytes));
      });
  }

  [Fact]
  public async Task Request_Metric_Reports_The_Prefixs_Caching_Profile()
  {
    // ResolveProfile drops the configured name, so the label is the only thing that can tell one profile's
    // traffic from another's. Both prefixes here serve the same upstream file - hence the same cache key, and
    // the HIT below - so nothing but the prefix differs, proving the label follows the prefix rather than the
    // path or the upstream.
    using var metrics = new RequestMetricRecorder(myHost);

    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
    await AssertGetResponse("/overlap/nested/a.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    Assert.Equal(["maven", "none"], metrics.TagValues("profile"));
    // Anonymous throughout: the flag must not fire just because a prefix exists.
    Assert.Equal(["false", "false"], metrics.TagValues("authenticated"));
  }

  [Fact]
  public async Task Unsized_Miss_Is_Kept_Out_Of_Downstream_Caches()
  {
    // A chunked upstream (GAR) leaves the MISS without a Content-Length. CloudFront cached that for a year
    // and JarHttpDownloader rejects it on every retry, so it must not be stored downstream. The HIT is
    // served off the file with its length and is cacheable again.
    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.True(message.Headers.CacheControl?.NoStore);
      });
    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(5, message.Content.Headers.ContentLength);
        Assert.False(message.Headers.CacheControl?.NoStore);
        Assert.True(message.Headers.CacheControl?.Public);
      });

    // An upstream that declares its length keeps the MISS cacheable.
    await AssertGetResponse("/real/sized.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal(9, message.Content.Headers.ContentLength);
        Assert.False(message.Headers.CacheControl?.NoStore);
      });
  }

  [Fact]
  public async Task Content_Metric_Counts_The_Bytes_Served_To_The_Client()
  {
    // Traffic delivered, wherever it came from: a MISS relays the body from the upstream and a HIT reads it
    // off disk, and both hand the client the same 9 bytes, so both count them. The status is what tells the
    // two apart afterwards.
    using var metrics = new RequestMetricRecorder(myHost);

    await AssertGetResponse("/real/sized.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
    await AssertGetResponse("/real/sized.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    // A chunked upstream declares no length at all, so the MISS can only count what it actually relayed -
    // the same 5 bytes the HIT then reads back off the file.
    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
    await AssertGetResponse("/real/a.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    // A 404 serves a head and no content, so it counts a request and no bytes. Asserted in the same
    // sequence as the rest, so a counter that fired on every request would have to place the extra
    // measurement somewhere visible.
    await AssertGetResponse("/real/not_found.txt", HttpStatusCode.NotFound,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS));

    Assert.Equal(["MISS", "HIT", "MISS", "HIT", "NEGATIVE_MISS"], metrics.TagValues("status"));
    Assert.Equal([("MISS", 9L), ("HIT", 9L), ("MISS", 5L), ("HIT", 5L)], metrics.ContentBytes);
    // The byte counter is sliced by the request counter's own dimensions, not a subset of them: traffic read
    // by profile or by inbound auth has to be readable in bytes too.
    Assert.Equal(["maven", "maven", "maven", "maven"], metrics.ContentTagValues("profile"));
    Assert.Equal(["false", "false", "false", "false"], metrics.ContentTagValues("authenticated"));
  }

  [Fact]
  public async Task Content_Metric_Counts_No_Bytes_For_A_Head()
  {
    // A HEAD delivers no content: it answers with the entity's length and none of its bytes. Counting what
    // it advertises would add the whole HEAD volume to the traffic figure, and an OCI client HEADs nearly
    // every blob it pulls. The two GETs around them serve the same artifact and count it each time.
    using var metrics = new RequestMetricRecorder(myHost);

    await AssertHeadResponse("/real/sized.jar", HttpStatusCode.OK,
      message => AssertStatusHeader(message, CachingProxyStatus.MISS));
    await AssertGetResponse("/real/sized.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
    await AssertHeadResponse("/real/sized.jar", HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        // Answered off the stored copy, with its full length declared - the number not being counted.
        Assert.Equal(9, message.Content.Headers.ContentLength);
      });
    await AssertGetResponse("/real/sized.jar", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    Assert.Equal(["MISS", "MISS", "HIT", "HIT"], metrics.TagValues("status"));
    Assert.Equal([("MISS", 9L), ("HIT", 9L)], metrics.ContentBytes);
  }

  [Fact]
  public async Task Content_Metric_Counts_What_A_Conditional_Or_Ranged_Request_Was_Sent()
  {
    // A stored copy is served by the framework, which answers conditional and ranged requests itself: a
    // client that already holds the artifact gets a bodiless 304, a resumed download gets one range of it.
    // Both are ordinary repository traffic - build tools revalidate, large pulls resume - so the counter
    // has to follow what the response actually sent rather than the size of the file behind it.
    myUpstreamServer.RevalidateETag = "\"stored-etag\"";
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "0123456789";
    using var metrics = new RequestMetricRecorder(myHost);

    // The MISS that stores it, relaying all 10 bytes.
    await AssertGetResponse("/real/revalidate.txt", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));

    using (var notModified = await myServer.CreateRequest("/real/revalidate.txt")
             .AddHeader("If-None-Match", "\"stored-etag\"").GetAsync())
    {
      Assert.Equal(HttpStatusCode.NotModified, notModified.StatusCode);
      AssertStatusHeader(notModified, CachingProxyStatus.HIT);
      Assert.Empty(await notModified.Content.ReadAsByteArrayAsync());
    }

    using (var partial = await myServer.CreateRequest("/real/revalidate.txt")
             .AddHeader("Range", "bytes=0-3").GetAsync())
    {
      Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);
      AssertStatusHeader(partial, CachingProxyStatus.HIT);
      Assert.Equal("0123", await partial.Content.ReadAsStringAsync());
    }

    // Three requests, three statuses; the 304 sent nothing and the 206 sent its four bytes.
    Assert.Equal(["MISS", "HIT", "HIT"], metrics.TagValues("status"));
    Assert.Equal([("MISS", 10L), ("HIT", 4L)], metrics.ContentBytes);
  }

  [Fact]
  public async Task A_Prefix_Cannot_Reach_Another_Prefixs_Upstream()
  {
    // MRI-4842 on the disk backend. /overlap is configured for the upstream's "wrong/" subpath, but the
    // "/a.jar" remainder of "/overlap//a.jar" replaces that subpath outright - resolving onto exactly the
    // upstream /overlap/nested caches below, whose entry would then answer through a prefix that has no
    // claim to it. The same mechanism served private artifacts through a public prefix in production.
    await AssertGetResponse("/overlap/nested/a.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("a.jar", Encoding.UTF8.GetString(bytes));
      });

    var lastTarget = myUpstreamServer.LastRawTarget;

    await AssertGetResponse("/overlap//a.jar", HttpStatusCode.BadRequest,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
        Assert.Equal("Invalid request path", Encoding.UTF8.GetString(bytes));
      });

    // Rejected before any upstream work, so the request never left the proxy either.
    Assert.Equal(lastTarget, myUpstreamServer.LastRawTarget);
  }

  [Fact]
  public async Task Escaping_A_Subpath_Base_Is_Bad_Request()
  {
    // The OCI prefix carries the "/v2" on both sides, so its base is a subpath: "//testimage/..." drops that
    // "v2/" and aims the fetch at a different path of the same registry.
    var lastTarget = myUpstreamServer.LastRawTarget;

    await AssertGetResponse("/v2/real-docker//testimage/tags/list", HttpStatusCode.BadRequest,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
        Assert.Equal("Invalid request path", Encoding.UTF8.GetString(bytes));
      });

    Assert.Equal(lastTarget, myUpstreamServer.LastRawTarget);
  }

  [Fact]
  public async Task Foreign_Authority_Is_Bad_Request()
  {
    // MRI-4844 on the disk backend: a remainder starting with "//" is a network-path reference, so it
    // replaces the authority and the proxy fetches a host the caller named. The documentation-range address
    // keeps a regression from reaching anything real.
    var lastTarget = myUpstreamServer.LastRawTarget;

    await AssertGetResponse("/real///198.51.100.9/x.jar", HttpStatusCode.BadRequest,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
        Assert.Equal("Invalid request path", Encoding.UTF8.GetString(bytes));
      });

    Assert.Equal(lastTarget, myUpstreamServer.LastRawTarget);
  }

  [Theory]
  // An absolute reference as the remainder replaces the whole upstream URI, and ':' and '/' are both
  // allowlisted for OCI digests, so nothing about the path looks wrong. Production was probed with a
  // loopback service and with file:, the latter reaching the HTTP stack and being refused only because
  // SocketsHttpHandler does not speak that scheme - luck, not a check of ours.
  //
  // The address here is the documentation range rather than the probed "localhost:5000", so that a
  // regression cannot reach whatever a developer happens to be running locally; the literal payloads are
  // pinned in RemoteServersTest, where nothing is dialled at all.
  [InlineData("/real/http://198.51.100.9:5000/health")]
  [InlineData("/real/file:///etc/passwd")]
  public async Task An_Absolute_Reference_Is_Bad_Request(string url)
  {
    var lastTarget = myUpstreamServer.LastRawTarget;

    await AssertGetResponse(url, HttpStatusCode.BadRequest,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
        Assert.Equal("Invalid request path", Encoding.UTF8.GetString(bytes));
      });

    // Rejected before any upstream work: nothing was dialled, and no entry was cached under the payload.
    Assert.Equal(lastTarget, myUpstreamServer.LastRawTarget);
  }

  [Fact]
  public async Task Redirect_Rule_Cannot_Be_Aimed_At_A_Foreign_Host()
  {
    // An always-redirect rule hands the resolved upstream straight back as Location, so a remainder that
    // replaces the authority made the proxy an open redirect on top of everything else.
    await AssertGetResponse("/real-redirect///198.51.100.9/x.jar", HttpStatusCode.BadRequest,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
        Assert.Null(message.Headers.Location);
      });
  }

  [Fact]
  public async Task Empty_File_Extension_Is_Cached()
  {
    // MRI-4508: extensionless paths are no longer redirected to the remote;
    // they are cached and served with the default content type.
    await AssertGetResponse("/real/extensionless", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal(MediaTypeNames.Application.Octet, message.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-extension-content", Encoding.UTF8.GetString(bytes));
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });

    await AssertGetResponse("/real/extensionless", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(MediaTypeNames.Application.Octet, message.Content.Headers.ContentType?.ToString());
        Assert.Equal("no-extension-content", Encoding.UTF8.GetString(bytes));
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Empty_File_Extension_Head_Is_Cached()
  {
    // MRI-4508: HEAD on an extensionless path is served with the default content type
    // (instead of being redirected) and is cached in-memory for subsequent HEAD requests.
    await AssertHeadResponse("/real/extensionless", HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal(MediaTypeNames.Application.Octet, message.Content.Headers.ContentType?.ToString());
      });

    // Second HEAD is served from the in-memory positive cache and must carry
    // the same default content type as the MISS above.
    await AssertHeadResponse("/real/extensionless", HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(MediaTypeNames.Application.Octet, message.Content.Headers.ContentType?.ToString());
      });
  }

  [Fact]
  public async Task Retry_After_500()
  {
    myUpstreamServer.Conditional500SendErrorOnce = true;
    await AssertGetResponse("/real/conditional-500.txt", HttpStatusCode.OK, (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));
  }

  [Fact]
  public async Task Post()
  {
    await AssertPostResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.MethodNotAllowed,
      message =>
      {

      });
  }

  [Fact]
  public async Task Head_With_Existing_File()
  {
    await AssertHeadResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);

        Assert.Equal("application/java-archive", message.Content.Headers.ContentType?.ToString());
        Assert.Equal(11541, GetContentLength(message));
        Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", message.Content.Headers.GetValues("Last-Modified").Single());
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });
    await AssertHeadResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);

        Assert.Equal("application/java-archive", message.Content.Headers.ContentType?.ToString());
        Assert.Equal(11541, GetContentLength(message));
        Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", message.Content.Headers.GetValues("Last-Modified").Single());
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Head_With_Missing_File()
  {
    await AssertHeadResponse("/repo1.maven.org/maven2/notfound.txt", HttpStatusCode.NotFound,
      message => AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS));
    await AssertHeadResponse("/repo1.maven.org/maven2/notfound.txt", HttpStatusCode.NotFound,
      message => AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT));
  }

  [Fact]
  public async Task Caching_Works_Unknown_ContentLength()
  {
    const string url = "/real/a.jar";
    await AssertGetResponse(url, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Null(GetContentLength(message));
        Assert.Equal("a.jar", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse(url, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal(5, GetContentLength(message));
        Assert.Equal("a.jar", Encoding.UTF8.GetString(bytes));
      });
  }

  [Fact]
  public async Task Parallel_Requests()
  {
    const string url = "/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar";

    using var response1 = myServer.CreateRequest(url).GetAsync();
    using var response2 = myServer.CreateRequest(url).GetAsync();

    var result = await Task.WhenAll(response1, response2);

    Assert.Equal([nameof(CachingProxyStatus.HIT), nameof(CachingProxyStatus.MISS)],
      result.Select(r => r.Headers.GetValues(CachingProxyConstants.StatusHeader).Single()).Order());

    await AssertGetResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/1.10.5/ant-xz-1.10.5.jar", HttpStatusCode.OK,
      (message, bytes) => { AssertStatusHeader(message, CachingProxyStatus.HIT); });
  }

  [Fact]
  public async Task Maven_Snapshot_Is_Cached_With_Daily_Freshness()
  {
    // A SNAPSHOT coordinate is mutable: the maven profile caches it (no longer an ALWAYS_REDIRECT) and
    // advertises its 1-day freshness window as the client max-age.
    await AssertGetResponse("/real/group/artifact/1.0-SNAPSHOT/artifact-1.0-SNAPSHOT.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=86400", message.Headers.CacheControl?.ToString());
        Assert.Equal("snapshot-jar-content", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse("/real/group/artifact/1.0-SNAPSHOT/artifact-1.0-SNAPSHOT.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal("public, max-age=86400", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Maven_Archetype_Catalog_Is_Cached_With_Hourly_Freshness()
  {
    // archetype-catalog.xml lives at the repository root and is mutable (updated as archetypes are
    // deployed): the maven profile caches it with the 1-hour freshness window rather than forever.
    await AssertGetResponse("/real/archetype-catalog.xml", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=3600", message.Headers.CacheControl?.ToString());
        Assert.Equal("<archetype-catalog/>", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse("/real/archetype-catalog.xml", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal("public, max-age=3600", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Maven_Immutable_Keeps_Eternal_Caching()
  {
    // An immutable coordinate on the maven-profiled prefix matches no rule => cached forever, with the
    // eternal 365-day max-age (not the shorter freshness windows the profile gives mutable endpoints).
    await AssertGetResponse("/real/sized.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Redirect_Rule_Always_Redirects()
  {
    // A profile Redirect rule bounces the path to the upstream with a 307 (never caching it) — the
    // mechanism the npm profile uses for its non-cacheable security-audit endpoint.
    await AssertGetResponse("/real-redirect/a.jar", HttpStatusCode.RedirectKeepVerb,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.ALWAYS_REDIRECT);
        Assert.Equal($"{myUpstreamServer.Url}a.jar", message.Headers.Location?.ToString());
      });
  }

  [Fact]
  public async Task Npm_Packument_Is_Cached_And_Revalidated()
  {
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;

    // A packument is a bare package path (no file extension). The npm profile caches it (never
    // redirects) and advertises the 1-hour freshness window as the client max-age.
    await AssertGetResponse("/real-npm/express", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=3600", message.Headers.CacheControl?.ToString());
        Assert.Contains("\"name\":\"express\"", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse("/real-npm/express", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    // Past the window it is revalidated; the upstream answers 304, so it is kept and served.
    myTimeProvider.Advance(TimeSpan.FromMinutes(61));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotModified;
    await AssertGetResponse("/real-npm/express", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.REVALIDATED);
        Assert.Contains("\"name\":\"express\"", Encoding.UTF8.GetString(bytes));
      });
  }

  [Fact]
  public async Task Npm_Packument_Served_Stale_When_Upstream_Down()
  {
    // The offline guarantee: once cached, a packument is still served (not redirected, not failed)
    // when the upstream is unreachable during revalidation.
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    await AssertGetResponse("/real-npm/express", HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.MISS));

    myTimeProvider.Advance(TimeSpan.FromMinutes(61));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.ServerError;
    await AssertGetResponse("/real-npm/express", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.STALE);
        Assert.Contains("\"name\":\"express\"", Encoding.UTF8.GetString(bytes));
      });
  }

  [Fact]
  public async Task Npm_Tarball_Is_Cached_Eternally()
  {
    // A version tarball is immutable: the .tgz rule (before the catch-all) caches it forever.
    await AssertGetResponse("/real-npm/express/-/express-1.0.0.tgz", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
        Assert.Equal("npm-tarball-content", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse("/real-npm/express/-/express-1.0.0.tgz", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Npm_Security_Audit_Is_Redirected()
  {
    // The security-audit endpoint is dynamic (not meaningful offline data), so it is redirected.
    await AssertGetResponse("/real-npm/-/npm/v1/security/audits/quick", HttpStatusCode.RedirectKeepVerb,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.ALWAYS_REDIRECT);
        Assert.Equal($"{myUpstreamServer.Url}-/npm/v1/security/audits/quick", message.Headers.Location?.ToString());
      });
  }

  [Fact]
  public async Task Npm_Search_Redirect_Keeps_The_Query_String()
  {
    // A search is nothing but its query, and the routed path a request arrives as does not carry one, so
    // a Location built from the path alone bounces every search to an unfiltered listing - a 307 with
    // nothing wrong on the face of it.
    await AssertGetResponse("/real-npm/-/v1/search?text=express&size=1", HttpStatusCode.RedirectKeepVerb,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.ALWAYS_REDIRECT);
        Assert.Equal($"{myUpstreamServer.Url}-/v1/search?text=express&size=1", message.Headers.Location?.ToString());
      });
  }

  [Fact]
  public async Task Nuget_Package_Content_Is_Cached_Eternally()
  {
    // A .nupkg is a published version, which NuGet does not let anyone replace, so the extension rule
    // (before the catch-all) caches it forever.
    const string path = "/real-nuget/v3-flatcontainer/newtonsoft.json/13.0.3/newtonsoft.json.13.0.3.nupkg";
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
        Assert.Equal("nupkg-content", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    // Cached forever means fetched once, whatever else happens upstream.
    Assert.Equal(1, myUpstreamServer.NugetPackageRequestCount);
  }

  [Fact]
  public async Task Nuget_Version_List_Is_Revalidated_And_Served_Stale()
  {
    // The flat-container version list gains an entry on every publish, so it falls to the catch-all and
    // revalidates every five minutes rather than being cached forever.
    const string path = "/real-nuget/v3-flatcontainer/newtonsoft.json/index.json";
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;

    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=300", message.Headers.CacheControl?.ToString());
        Assert.Contains("13.0.3", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.HIT));

    // Past the window it revalidates; a 304 keeps the stored copy.
    myTimeProvider.Advance(TimeSpan.FromMinutes(6));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotModified;
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.REVALIDATED);
        Assert.Contains("13.0.3", Encoding.UTF8.GetString(bytes));
      });

    // The offline guarantee this ticket is about: with the upstream unreachable, a restore still
    // resolves off the stored version list instead of failing or being bounced to nuget.org.
    myTimeProvider.Advance(TimeSpan.FromMinutes(6));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.ServerError;
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.STALE);
        Assert.Contains("13.0.3", Encoding.UTF8.GetString(bytes));
      });
  }

  [Fact]
  public async Task Nuget_Gzipped_Document_Keeps_Its_Encoding()
  {
    // NuGet serves its registration documents gzip-encoded (the registration5-gz-* resources), and the
    // proxy stores them encoded rather than decoding. Composition check only - the encoding round-trip
    // itself is covered by the gzipEncoding.txt tests.
    await AssertGetResponse("/real-nuget/gzipEncoding.txt", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
        Assert.Equal("public, max-age=300", message.Headers.CacheControl?.ToString());
      });

    await AssertGetResponse("/real-nuget/gzipEncoding.txt", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
      });
  }

  [Fact]
  public async Task Nuget_Registration_Links_Are_Rewritten_To_The_Public_Url()
  {
    // MRI-4855: registration links lead clients to whatever host they name, so on a prefix with a PublicUrl
    // they have to name the public route rather than the upstream.
    ResetRegistrationUpstream();
    const string path = "/real-nuget-rewrite/v3/registration5-semver1/newtonsoft.json/index.json";
    var upstreamRoot = myUpstreamServer.Url.AbsoluteUri;

    string? etag = null;
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        AssertRewrittenRegistration(Encoding.UTF8.GetString(bytes), "registration5-semver1", "13.0.3", upstreamRoot);
        Assert.Equal(bytes.Length, GetContentLength(message));
        // The upstream's validators describe other bytes.
        etag = message.Headers.ETag?.ToString();
        Assert.NotNull(etag);
        Assert.NotEqual(UpstreamTestServer.RegistrationETag, etag);
        Assert.Null(message.Content.Headers.LastModified);
      });

    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        AssertRewrittenRegistration(Encoding.UTF8.GetString(bytes), "registration5-semver1", "13.0.3", upstreamRoot);
        Assert.Equal(etag, message.Headers.ETag?.ToString());
        Assert.NotEqual(UpstreamTestServer.RegistrationLastModified, message.Content.Headers.LastModified?.ToString("R"));
      });

    // Our validator is the one a client revalidates with.
    using var conditional = await myServer.CreateRequest(path).AddHeader("If-None-Match", etag!).GetAsync();
    Assert.Equal(HttpStatusCode.NotModified, conditional.StatusCode);
    Assert.Equal(1, myUpstreamServer.RegistrationRequestCount);
  }

  [Fact]
  public async Task Nuget_Registration_Links_Lead_To_The_Prefix_They_Were_Fetched_Through()
  {
    // One PublicUrl for the whole proxy: each prefix's links go to it plus that prefix's own path.
    ResetRegistrationUpstream();
    await AssertGetResponse("/real-nuget/v3/registration5-semver1/newtonsoft.json/index.json", HttpStatusCode.OK,
      (message, bytes) => Assert.Contains(
        $"\"@id\":\"{PublicUrl}real-nuget/v3/registration5-semver1/newtonsoft.json/index.json\"",
        Encoding.UTF8.GetString(bytes)));
  }

  [Fact]
  public async Task Nuget_Gzipped_Registration_Is_Rewritten_And_Stays_Gzipped()
  {
    // nuget.org's registration5-gz-* documents: decoded, rewritten and encoded again, because the cache
    // keeps the gzip variant as sent.
    ResetRegistrationUpstream();
    const string path = "/real-nuget-rewrite/v3/registration5-gz-semver2/newtonsoft.json/index.json";
    var upstreamRoot = myUpstreamServer.Url.AbsoluteUri;

    foreach (var status in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, status);
          Assert.Equal("gzip", message.Content.Headers.ContentEncoding.SingleOrDefault());
          Assert.Equal(bytes.Length, GetContentLength(message));
          AssertRewrittenRegistration(Gunzip(bytes), "registration5-gz-semver2", "13.0.3", upstreamRoot);
        });
    }
  }

  [Fact]
  public async Task Nuget_Registration_Revalidates_On_The_Upstream_Validator_And_Rewrites_A_Replacement()
  {
    ResetRegistrationUpstream();
    const string path = "/real-nuget-rewrite/v3/registration5-semver1/newtonsoft.json/index.json";
    var upstreamRoot = myUpstreamServer.Url.AbsoluteUri;

    string? firstETag = null;
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) => firstETag = message.Headers.ETag?.ToString());

    // A 304 keeps the rewritten copy. The upstream is asked with its own ETag, never ours.
    myTimeProvider.Advance(TimeSpan.FromMinutes(61));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotModified;
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.REVALIDATED);
        AssertRewrittenRegistration(Encoding.UTF8.GetString(bytes), "registration5-semver1", "13.0.3", upstreamRoot);
        Assert.Equal(firstETag, message.Headers.ETag?.ToString());
      });
    Assert.Equal(UpstreamTestServer.RegistrationETag, myUpstreamServer.RegistrationIfNoneMatch);

    // A 200 is rewritten before it replaces the stored copy.
    myTimeProvider.Advance(TimeSpan.FromMinutes(61));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RegistrationVersion = "13.0.4";
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.REVALIDATED);
        AssertRewrittenRegistration(Encoding.UTF8.GetString(bytes), "registration5-semver1", "13.0.4", upstreamRoot);
        Assert.NotEqual(firstETag, message.Headers.ETag?.ToString());
      });
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        AssertRewrittenRegistration(Encoding.UTF8.GetString(bytes), "registration5-semver1", "13.0.4", upstreamRoot);
      });
  }

  [Fact]
  public async Task Nuget_Version_List_Is_Not_Rewritten()
  {
    // Only RewriteUrls rules rewrite, even on a prefix with a PublicUrl.
    await AssertGetResponse("/real-nuget-rewrite/v3-flatcontainer/newtonsoft.json/index.json", HttpStatusCode.OK,
      (message, bytes) =>
      {
        Assert.Equal("{\"versions\":[\"13.0.3\"]}", Encoding.UTF8.GetString(bytes));
        Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", message.Content.Headers.LastModified?.ToString("R"));
      });
  }

  private void ResetRegistrationUpstream()
  {
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RegistrationVersion = "13.0.3";
    myUpstreamServer.RegistrationIfNoneMatch = null;
    myUpstreamServer.RegistrationRequestCount = 0;
  }

  private static void AssertRewrittenRegistration(string json, string registrationBase, string version, string upstreamRoot)
  {
    Assert.Contains($"\"@id\":\"{PublicNugetUrl}v3/{registrationBase}/newtonsoft.json/index.json\"", json);
    Assert.Contains($"\"@id\":\"{PublicNugetUrl}v3/{registrationBase}/newtonsoft.json/{version}.json\"", json);
    Assert.Contains($"\"packageContent\":\"{PublicNugetUrl}v3-flatcontainer/newtonsoft.json/{version}/newtonsoft.json.{version}.nupkg\"", json);
    Assert.Contains($"\"iconUrl\":\"{PublicNugetUrl.Replace("/", "\\/")}icon\"", json);
    // Text that merely quotes the upstream is not a link.
    Assert.Contains($"\"description\":\"Mirrors {upstreamRoot}v3/ verbatim\"", json);
    Assert.Contains("\"projectUrl\":\"https://www.newtonsoft.com/json\"", json);
    Assert.DoesNotContain($"\"{upstreamRoot}", json);
  }

  private static string Gunzip(byte[] bytes)
  {
    using var input = new System.IO.Compression.GZipStream(new MemoryStream(bytes), System.IO.Compression.CompressionMode.Decompress);
    using var reader = new StreamReader(input, Encoding.UTF8);
    return reader.ReadToEnd();
  }

  [Fact]
  public async Task Oci_Base_Endpoint_Answers_The_Ping()
  {
    // Every registry client probes the base endpoint before it fetches anything and abandons the pull
    // unless that answers 2xx. It is not a proxied path, so it carries no proxy status header.
    await AssertGetResponse("/v2/", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertNoStatusHeader(message);
        Assert.Equal(CachingProxyConstants.DockerApiVersion,
          message.Headers.GetValues(CachingProxyConstants.DockerApiVersionHeader).Single());
        Assert.Equal(MediaTypeNames.Application.Json, message.Content.Headers.ContentType?.MediaType);
        Assert.Equal("{}", Encoding.UTF8.GetString(bytes));
      });

    // The bare form redirects to it, as a real registry does, and clients follow that.
    await AssertGetResponse("/v2", HttpStatusCode.RedirectKeepVerb,
      (message, bytes) => Assert.Equal("/v2/", message.Headers.Location?.ToString()));
  }

  [Fact]
  public async Task Oci_Manifest_By_Digest_Is_Cached_Eternally()
  {
    // A digest reference is the shape that used to be rejected outright: ':' was not in the allowed path
    // characters, so every layer and every resolved manifest came back 400.
    var path = $"/v2/real-docker/testimage/manifests/{UpstreamTestServer.ManifestDigest}";

    // Content-addressed, so the eternal (no window) rule applies and the digest header - which a client
    // verifies the body against - has to survive the round trip through the cache.
    foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
          Assert.Equal(UpstreamTestServer.ManifestDigest,
            message.Headers.GetValues(CachedResponse.DockerContentDigestHeader).Single());
          Assert.Equal(UpstreamTestServer.ManifestMediaType, message.Content.Headers.ContentType?.ToString());
          Assert.Equal("{\"layers\":[]}", Encoding.UTF8.GetString(bytes));
        });
    }

    // The colon reached the upstream verbatim rather than percent-encoded: a registry matches the
    // reference literally.
    Assert.Equal($"/v2/testimage/manifests/{UpstreamTestServer.ManifestDigest}", myUpstreamServer.LastRawTarget);
  }

  [Fact]
  public async Task Oci_Blob_Is_Cached_Eternally()
  {
    var path = $"/v2/real-docker/testimage/blobs/{UpstreamTestServer.BlobDigest}";
    var before = myUpstreamServer.BlobRequestCount;

    foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          Assert.Equal("public, max-age=31536000", message.Headers.CacheControl?.ToString());
          Assert.Equal(UpstreamTestServer.BlobDigest,
            message.Headers.GetValues(CachedResponse.DockerContentDigestHeader).Single());
          Assert.Equal("blob-content", Encoding.UTF8.GetString(bytes));
        });
    }

    // A layer is what the cache exists for: fetched once, served from the copy afterwards.
    Assert.Equal(before + 1, myUpstreamServer.BlobRequestCount);
  }

  [Fact]
  public async Task Oci_Manifest_Representations_Are_Cached_Separately()
  {
    // One tag, two representations. Without Accept in the cache key the first client's choice would be
    // served to every later one, so a client that asked for a single-arch manifest gets an image index
    // (or the reverse) and rejects it.
    const string indexAccept = UpstreamTestServer.IndexMediaType;
    const string manifestAccept = UpstreamTestServer.ManifestMediaType;
    const string path = "/v2/real-docker/testimage/manifests/24.04";

    myUpstreamServer.ManifestAcceptHeaders.Clear();
    var before = myUpstreamServer.ManifestByTagRequestCount;

    foreach (var (accept, expectedType, expectedBody) in new[]
             {
               (indexAccept, UpstreamTestServer.IndexMediaType, "{\"manifests\":[]}"),
               (manifestAccept, UpstreamTestServer.ManifestMediaType, "{\"layers\":[]}"),
             })
    {
      // Each representation misses on its first request and hits on its second, independently of the
      // other: two entries, not one shared one.
      foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
      {
        await AssertGetResponse(path, HttpStatusCode.OK,
          (message, bytes) =>
          {
            AssertStatusHeader(message, expectedStatus);
            Assert.Equal(expectedType, message.Content.Headers.ContentType?.ToString());
            Assert.Equal(expectedBody, Encoding.UTF8.GetString(bytes));
          },
          accept);
      }
    }

    // Two upstream fetches for four client requests, and each carried the client's own Accept - without
    // it Docker Hub answers with the legacy schema1 manifest that modern clients refuse.
    Assert.Equal(before + 2, myUpstreamServer.ManifestByTagRequestCount);
    Assert.Equal(new[] { indexAccept, manifestAccept }, myUpstreamServer.ManifestAcceptHeaders);
  }

  [Fact]
  public async Task Oci_Manifest_Announces_Vary_Accept()
  {
    // Keying our own entries on the Accept set is only half of it: everything downstream - CloudFront, a
    // corporate proxy, the client's own store - has to be told the URL has several representations, or it
    // reuses one of them for a client that asked for another. Announced on every outcome, a negatively
    // cached 404 included, which is the reuse that actually hurt (MRI-5282).
    const string path = "/v2/real-docker/testimage/manifests/24.04";

    foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          Assert.Equal(["Accept"], message.Headers.Vary);
        },
        UpstreamTestServer.IndexMediaType);
    }

    // A blob is the same bytes for everyone: no negotiation, so no Vary to fragment a downstream cache on.
    await AssertGetResponse($"/v2/real-docker/testimage/blobs/{UpstreamTestServer.BlobDigest}", HttpStatusCode.OK,
      (message, bytes) => Assert.Empty(message.Headers.Vary));
  }

  [Fact]
  public async Task Oci_Manifest_Negative_Entry_Is_Confined_To_Its_Own_Accept()
  {
    // A strict registry 404s a manifest asked for as a media type it is not, and that 404 is negatively
    // cached for the rule's 5 minutes. It must be remembered per representation: under the path alone it
    // would be replayed to the next client whose Accept differs, which is what turned a 1-in-4 unlucky
    // Accept ordering into a docker pull that failed for five minutes straight (MRI-5282).
    const string path = "/v2/real-docker/testimage/manifests/24.04";
    const string unsupported = "application/vnd.docker.distribution.manifest.v1+prettyjws";

    foreach (var expectedStatus in new[] { CachingProxyStatus.NEGATIVE_MISS, CachingProxyStatus.NEGATIVE_HIT })
    {
      await AssertGetResponse(path, HttpStatusCode.NotFound,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          Assert.Equal(["Accept"], message.Headers.Vary);
          // Ours to remember, nobody else's: our key folds in the Accept set, while a cache in front of us
          // keys every ordering onto one entry and caches a 4xx on its own account, so it would replay this
          // one client's negotiation failure to clients the registry would have answered (MRI-5282).
          Assert.True(message.Headers.CacheControl?.NoStore);
        },
        unsupported);
    }

    // The representation the registry does hold is untouched by the entry above, and stays cacheable.
    await AssertGetResponse(path, HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal(UpstreamTestServer.IndexMediaType, message.Content.Headers.ContentType?.ToString());
        Assert.False(message.Headers.CacheControl?.NoStore);
      },
      UpstreamTestServer.IndexMediaType);

    // A 404 that no negotiation produced is unchanged: it says the resource is absent, for everyone.
    await AssertGetResponse("/v2/real-docker/testimage/blobs/sha256:" + new string('b', 64), HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        Assert.Null(message.Headers.CacheControl);
      });
  }

  [Fact]
  public async Task Oci_Manifest_Repeated_Accept_Lines_Key_On_The_Whole_Set()
  {
    // The docker/distribution puller sends one Accept line per media type, in Go map order, so the same
    // client sends the same set in a different order on every request. The key is the set, not the order
    // and not the framing: whichever order arrives first fetches, the rest hit that one entry, and an
    // unlucky ordering can neither miss again nor 404 (MRI-5282).
    const string path = "/v2/real-docker/testimage/manifests/24.04";
    string[] docker =
    [
      "application/vnd.docker.distribution.manifest.list.v2+json",
      UpstreamTestServer.IndexMediaType,
      UpstreamTestServer.ManifestMediaType,
      "application/vnd.docker.distribution.manifest.v2+json",
    ];

    var before = myUpstreamServer.ManifestByTagRequestCount;
    var expectedStatus = CachingProxyStatus.MISS;
    foreach (var first in docker)
    {
      string[] lines = [first, ..docker.Where(type => type != first)];
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          // The set names the index, so the index is what a client gets - whatever line it came on.
          Assert.Equal(UpstreamTestServer.IndexMediaType, message.Content.Headers.ContentType?.ToString());
          Assert.Equal("{\"manifests\":[]}", Encoding.UTF8.GetString(bytes));
        },
        lines);
      expectedStatus = CachingProxyStatus.HIT;
    }

    // One fetch for the four orderings, and it carried the client's whole list.
    Assert.Equal(before + 1, myUpstreamServer.ManifestByTagRequestCount);
  }

  [Fact]
  public async Task Oci_Catalog_Is_Redirected()
  {
    // A registry-wide listing is dynamic, so it is bounced rather than cached.
    await AssertGetResponse("/v2/real-docker/_catalog", HttpStatusCode.RedirectKeepVerb,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.ALWAYS_REDIRECT);
        Assert.Equal($"{myUpstreamServer.Url}v2/_catalog", message.Headers.Location?.ToString());
      });

    // Its pagination is a query, and dropping it walks a client back to page one on every follow.
    await AssertGetResponse("/v2/real-docker/_catalog?n=100&last=jetbrains%2Fteamcity", HttpStatusCode.RedirectKeepVerb,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.ALWAYS_REDIRECT);
        Assert.Equal(
          $"{myUpstreamServer.Url}v2/_catalog?n=100&last=jetbrains%2Fteamcity",
          message.Headers.Location?.ToString());
      });
  }

  [Fact]
  public async Task Oci_Registry_Token_Is_Minted_Once_And_Reused()
  {
    // A registry answers even an anonymous pull with 401 + a Bearer challenge and expects a token
    // fetched from the realm it names. Nothing about that is configured here: the challenge drives it.
    myUpstreamServer.RequireRegistryToken = true;
    var tokensBefore = myUpstreamServer.TokenRequestCount;
    try
    {
      await AssertGetResponse("/v2/real-docker/testimage/manifests/24.04", HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, CachingProxyStatus.MISS);
          Assert.Equal("{\"manifests\":[]}", Encoding.UTF8.GetString(bytes));
        },
        UpstreamTestServer.IndexMediaType);

      // A different resource in the same repository: the realm is remembered and the token is cached
      // under its scope, so it is attached up front - no second 401, no second mint.
      await AssertGetResponse($"/v2/real-docker/testimage/blobs/{UpstreamTestServer.BlobDigest}",
        HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, CachingProxyStatus.MISS);
          Assert.Equal("blob-content", Encoding.UTF8.GetString(bytes));
        });

      Assert.Equal(tokensBefore + 1, myUpstreamServer.TokenRequestCount);

      // The mint went out anonymously. No UpstreamAuth matches this prefix, and a client's own
      // credentials are never forwarded to an upstream or to its token endpoint: each upstream is
      // reached under its own service account or not at all.
      Assert.Equal("", myUpstreamServer.LastTokenRequestAuthorization);
    }
    finally
    {
      myUpstreamServer.RequireRegistryToken = false;
    }
  }

  [Fact]
  public async Task Pypi_Simple_Index_Is_Cached_Per_Accept()
  {
    // The first VaryByAccept rule outside OCI. PEP 691 gives one /simple/<name>/ URL two representations
    // - JSON and HTML, by Accept - while the proxy's cache key is otherwise the resolved path alone, so
    // without the flag a JSON-preferring uv is handed whatever the last pip asked for. pypi.org is
    // lenient like Docker Hub and falls back to HTML rather than 406, which is what makes that silent.
    const string path = "/real-pypi/simple/testpkg/";
    var before = myUpstreamServer.SimpleIndexRequestCount;

    foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    foreach (var accept in new[] { UpstreamTestServer.SimpleJsonMediaType, MediaTypeNames.Text.Html })
    {
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          // The representation asked for, on the miss that fetched it and on the hit that replayed it.
          Assert.Equal(accept, message.Content.Headers.ContentType?.MediaType);
          Assert.Equal(
            accept == MediaTypeNames.Text.Html
              ? "<!DOCTYPE html><html><body></body></html>"
              : "{\"name\":\"testpkg\",\"files\":[]}",
            Encoding.UTF8.GetString(bytes));
          // Announced because we keyed on it - a cache in front of us must not fold the two together.
          Assert.Equal(["Accept"], message.Headers.Vary);
          // The window we hand the client is the one we revalidate on, which is upstream's own max-age.
          Assert.Equal(TimeSpan.FromMinutes(10), message.Headers.CacheControl?.MaxAge);
        },
        accept);
    }

    // Two representations, two fetches, four client requests: the second pair came off the cache.
    Assert.Equal(before + 2, myUpstreamServer.SimpleIndexRequestCount);
    // And each fetch carried the client's own Accept upstream. The proxy negotiates on the client's
    // behalf rather than picking a representation for it, so a type we have never heard of still works.
    Assert.Equal(
      [UpstreamTestServer.SimpleJsonMediaType, MediaTypeNames.Text.Html],
      myUpstreamServer.SimpleAcceptHeaders.ToArray());
  }

  [Fact]
  public async Task Pypi_Simple_Index_Links_Are_Rewritten_To_The_Public_Url()
  {
    // MRI-5318: a native pip or uv follows the file links the index names, so they have to name the redirector -
    // the files prefix for another host's files, this prefix for its own - with the #sha256= fragment as sent.
    const string path = "/real-pypi-index/simple/rewritepkg/";

    foreach (var status in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, status);
          Assert.Equal(
            $"""<a href="{PublicUrl}real-pypi-files/packages/aa/rewritepkg-1.0-py3-none-any.whl#sha256=abc">w</a><a href="{PublicUrl}real-pypi-index/download/rewritepkg-1.0.tar.gz#sha256%3Ddef">s</a><a href="https://elsewhere.example/x.whl">x</a>""",
            Encoding.UTF8.GetString(bytes));
        },
        MediaTypeNames.Text.Html);

      await AssertGetResponse(path, HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, status);
          Assert.Equal(
            $$$"""{"files":[{"url":"{{{PublicUrl}}}real-pypi-files/packages/aa/rewritepkg-1.0-py3-none-any.whl","hashes":{"sha256":"abc"}}]}""",
            Encoding.UTF8.GetString(bytes));
        },
        UpstreamTestServer.SimpleJsonMediaType);
    }
  }

  [Fact]
  public async Task Content_Type_Is_The_Upstreams_Own()
  {
    // The upstream sends text/html for a .jar and that is relayed verbatim: the type is the upstream's
    // own, never derived from the path's extension. Deliberate — an OCI manifest path has no usable
    // extension and its media type is what the client reads the manifest schema off. It also matches
    // what the S3 backend has always done, so both backends agree.
    //
    // MISS streams it off the response; HIT reads it back from the entry's metadata; both must agree.
    foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse("/real/wrong-content-type.jar", HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          Assert.Equal(MediaTypeNames.Text.Html, message.Content.Headers.ContentType?.ToString());
          Assert.Equal("some html", Encoding.UTF8.GetString(bytes));
        });
    }
  }

  [Fact]
  public async Task Content_Type_Falls_Back_To_Octet_Stream()
  {
    // This upstream route sends no Content-Type at all. MISS and HIT then both say octet-stream rather
    // than one of them saying nothing: on disk "absent" and "never sent" are the same thing, so the
    // fallback has to be the same on the way in and on the way out.
    foreach (var expectedStatus in new[] { CachingProxyStatus.MISS, CachingProxyStatus.HIT })
    {
      await AssertGetResponse("/real/artifact.pom", HttpStatusCode.OK,
        (message, bytes) =>
        {
          AssertStatusHeader(message, expectedStatus);
          Assert.Equal(MediaTypeNames.Application.Octet, message.Content.Headers.ContentType?.ToString());
          Assert.Equal("<project/>", Encoding.UTF8.GetString(bytes));
        });
    }
  }

  [Fact]
  public async Task Always_Cache_Directory_Index()
  {
    // A directory listing has no extension to derive a type from and the upstream serves it as HTML,
    // which is what gets relayed.
    await AssertGetResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz/",
      HttpStatusCode.OK, (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal(MediaTypeNames.Text.Html, message.Content.Headers.ContentType?.MediaType);
      });
  }

  [Fact]
  public async Task Always_Cache_Directory_Index_No_Trailing_Slash()
  {
    await AssertGetResponse("/repo1.maven.org/maven2/org/apache/ant/ant-xz",
      HttpStatusCode.OK, (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal(MediaTypeNames.Text.Html, message.Content.Headers.ContentType?.MediaType);
      });
  }

  [Fact]
  public async Task Maven_Metadata_Is_Cached_With_Hourly_Freshness()
  {
    // maven-metadata.xml is mutable: the maven profile caches it (no longer an ALWAYS_REDIRECT) and
    // advertises its 1-hour freshness window as the client max-age.
    await AssertGetResponse("/real/group/artifact/maven-metadata.xml", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("public, max-age=3600", message.Headers.CacheControl?.ToString());
        Assert.Equal("<metadata><versioning/></metadata>", Encoding.UTF8.GetString(bytes));
      });

    await AssertGetResponse("/real/group/artifact/maven-metadata.xml", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        Assert.Equal("public, max-age=3600", message.Headers.CacheControl?.ToString());
      });
  }

  [Fact]
  public async Task Maven_Metadata_On_A_Non_Maven_Prefix_Is_Refused_Without_Asking_The_Upstream()
  {
    // The upstream serves this route, so the unchanged counter is what proves nothing was fetched.
    var metadataRequestsBefore = myUpstreamServer.MavenMetadataRequestCount;

    foreach (var url in new[]
             {
               "/real-custom-ttl/group/artifact/maven-metadata.xml",
               "/real-custom-ttl/group/artifact/maven-metadata.xml.sha1",
               "/real-custom-ttl/group/artifact/maven-metadata.xml.sha512",
               "/real-custom-ttl/group/artifact/maven-metadata.xml.asc",
               "/real-custom-ttl/archetype-catalog.xml",
               // The coordinate-addressed names, which only a maven repository lays out.
               "/real-custom-ttl/group/artifact/1.0/artifact-1.0.pom",
               "/real-custom-ttl/group/artifact/1.0/artifact-1.0.pom.sha1",
               "/real-custom-ttl/group/artifact/1.0/artifact-1.0.module",
               // A profile of another kind is no more entitled than no profile.
               "/real-npm/group/artifact/maven-metadata.xml",
               "/v2/real-docker/group/artifact/maven-metadata.xml",
             })
      await AssertGetResponse(url, HttpStatusCode.BadRequest,
        (message, bytes) =>
        {
          AssertStatusHeader(message, CachingProxyStatus.BAD_REQUEST);
          Assert.Contains("not a Maven repository", Encoding.UTF8.GetString(bytes));
        });

    Assert.Equal(metadataRequestsBefore, myUpstreamServer.MavenMetadataRequestCount);

    // Same path on the entitled prefix, served as before.
    await AssertGetResponse("/real/group/artifact/maven-metadata.xml", HttpStatusCode.OK,
      (message, _) => AssertStatusHeader(message, CachingProxyStatus.MISS));
    Assert.Equal(metadataRequestsBefore + 1, myUpstreamServer.MavenMetadataRequestCount);
  }

  [Fact]
  public async Task A_Non_Maven_Prefix_Still_Serves_Everything_Else()
  {
    // Names that merely contain a reserved one, or carry the extension mid-path, are not it.
    foreach (var url in new[]
             {
               "/real-custom-ttl/maven-metadata.xml.bak",
               "/real-custom-ttl/group/artifact-1.0.pom/a.jar",
               "/real-custom-ttl/group/.pom",
             })
      await AssertGetResponse(url, HttpStatusCode.NotFound,
        (message, _) => AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS));

    await AssertGetResponse("/real-custom-ttl/a.jar", HttpStatusCode.OK,
      (message, _) => AssertStatusHeader(message, CachingProxyStatus.MISS));
  }

  [Fact]
  public async Task Maven_Per_Endpoint_Freshness_Windows_Differ()
  {
    // Prime both endpoints (MISS), then advance the clock past the metadata window (1h) but not the
    // snapshot window (1 day): the metadata revalidates while the snapshot is still a plain HIT — proof
    // the freshness window is resolved per endpoint, not globally.
    await AssertGetResponse("/real/group/artifact/maven-metadata.xml", HttpStatusCode.OK,
      (m, _) => AssertStatusHeader(m, CachingProxyStatus.MISS));
    await AssertGetResponse("/real/group/artifact/1.0-SNAPSHOT/artifact-1.0-SNAPSHOT.jar", HttpStatusCode.OK,
      (m, _) => AssertStatusHeader(m, CachingProxyStatus.MISS));

    myTimeProvider.Advance(TimeSpan.FromHours(2));

    // Metadata is stale (> 1h): revalidated against the upstream, which answers 304 => kept and served.
    await AssertGetResponse("/real/group/artifact/maven-metadata.xml", HttpStatusCode.OK,
      (m, bytes) =>
      {
        AssertStatusHeader(m, CachingProxyStatus.REVALIDATED);
        Assert.Equal("<metadata><versioning/></metadata>", Encoding.UTF8.GetString(bytes));
      });

    // The snapshot window (1 day) has not elapsed: still a plain HIT, with no upstream revalidation.
    var snapshotHitsBefore = myUpstreamServer.SnapshotRequestCount;
    await AssertGetResponse("/real/group/artifact/1.0-SNAPSHOT/artifact-1.0-SNAPSHOT.jar", HttpStatusCode.OK,
      (m, _) => AssertStatusHeader(m, CachingProxyStatus.HIT));
    Assert.Equal(snapshotHitsBefore, myUpstreamServer.SnapshotRequestCount);
  }

  [Fact]
  public async Task No_Route_To_Host()
  {
    // https://en.wikipedia.org/wiki/Reserved_IP_addresses
    // 198.51.100.0/24 reserved for documentation
    await AssertGetResponse("/198.51.100.9/a.txt", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        var cachedStatus = message.Headers.GetValues(CachingProxyConstants.CachedStatusHeader).First();
        Assert.True(cachedStatus == "503" || cachedStatus == "504",
          $"cached status should be 503 or 504: {cachedStatus}");
      });

    await AssertGetResponse("/198.51.100.9/a.txt", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        var cachedStatus = message.Headers.GetValues(CachingProxyConstants.CachedStatusHeader).First();
        Assert.True(cachedStatus == "503" || cachedStatus == "504",
          $"cached status should be 503 or 504: {cachedStatus}");
      });
  }

  [Fact]
  public async Task Unknown_Host()
  {
    await AssertGetResponse("/unknown_host.xyz/a.txt", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.ServiceUnavailable);
      });

    await AssertGetResponse("/unknown_host.xyz/a.txt", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.ServiceUnavailable);
      });
  }

  [Fact]
  public async Task Remote_NotFound()
  {
    await AssertGetResponse("/repo1.maven.org/maven2/not_found.txt", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.NotFound);
        Assert.Null(message.Headers.CacheControl);
      });

    await AssertGetResponse("/repo1.maven.org/maven2/not_found.txt", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.NotFound);
        Assert.Null(message.Headers.CacheControl);
      });
  }

  [Fact]
  public async Task Remote_Wrong_Content_Length()
  {
    await Assert.ThrowsAsync<HttpRequestException>(async () =>
    {
      await AssertGetResponse("/real/wrong-content-length.jar", HttpStatusCode.NotFound,
        (message, bytes) =>
        {
          AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
          AssertCachedStatusHeader(message, HttpStatusCode.NotFound);
        });
    });
  }

  [Fact]
  public async Task Remote_InternalError()
  {
    await AssertGetResponse("/real/500.jar", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.InternalServerError);
        Assert.Null(message.Headers.CacheControl);
      });

    await AssertGetResponse("/real/500.jar", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.InternalServerError);
        Assert.Null(message.Headers.CacheControl);
      });
  }

  [Theory]
  [InlineData("/real/401.jar", HttpStatusCode.Unauthorized)]
  [InlineData("/real/402.jar", HttpStatusCode.PaymentRequired)]
  [InlineData("/real/403.jar", HttpStatusCode.Forbidden)]
  public async Task Remote_AuthErrors_AreSurfacedVerbatim_AndNeverNegativelyCached(string url, HttpStatusCode status)
  {
    // Authentication / access errors must be surfaced to the client verbatim (not masked to 404).
    // They are also never negatively cached (their cache duration is zero): every request re-probes
    // upstream, so both requests are live NEGATIVE_MISS responses and neither carries the
    // Cached-Status header (the entry is never stored).
    for (var i = 0; i < 2; i++)
      await AssertGetResponse(url, status,
        (message, bytes) =>
        {
          AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
          AssertNoCachedStatusHeader(message);
          Assert.Null(message.Headers.CacheControl);
        });
  }

  [Fact]
  public async Task Remote_MethodNotAllowed_IsSurfacedVerbatim()
  {
    // An upstream 405 is relayed as 405, not masked to 404: the path exists, the verb was refused, and a
    // 404 would send the client looking for a missing artifact instead. Unlike the auth errors above its
    // cache duration is not zero (no CacheDuration entry => the 1-minute default), so the entry is stored
    // and the replay has to surface the same status the live response did.
    await AssertGetResponse("/real/405.jar", HttpStatusCode.MethodNotAllowed,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.MethodNotAllowed);
        Assert.Null(message.Headers.CacheControl);
      });

    await AssertGetResponse("/real/405.jar", HttpStatusCode.MethodNotAllowed,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.MethodNotAllowed);
        Assert.Null(message.Headers.CacheControl);
      });
  }

  [Fact]
  public async Task Remote_Conflict_IsMaskedTo404_AndNotLogged()
  {
    // Artifactory answers a SNAPSHOT path asked of a release-only repository with a 409 ("conflict in the
    // snapshot release handling policy"). That is an answer about the path, not the artifact or the
    // upstream's health, so it is masked and cached like any other non-success - and, unlike the 500 that
    // controls this test, it is not logged: a client fans a resolve out over every repository on its list,
    // and those probes were the bulk of what the proxy warned about.
    await AssertGetResponse("/real/409.jar", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.Conflict);
      });

    await AssertGetResponse("/real/409.jar", HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.Conflict);
      });

    Assert.False(myWarnings.Logged(Event.NegativeMiss(HttpStatusCode.Conflict)));

    await AssertGetResponse("/real/500.jar", HttpStatusCode.NotFound, (message, bytes) => {});
    Assert.True(myWarnings.Logged(Event.NegativeMiss(HttpStatusCode.InternalServerError)));
  }

  [Fact]
  public async Task Remote_TooManyRequests_IsSurfacedVerbatim_AndNeverNegativelyCached()
  {
    // A rate limit (GAR once its upstream read quota is spent) answers about the moment, not the artifact.
    // Masked to a cached 404 it made the artifact look missing for the whole TTL, so it is relayed with the
    // upstream's Retry-After, never stored, and marked no-store for every cache downstream.
    for (var i = 0; i < 2; i++)
      await AssertGetResponse("/real/429.jar", HttpStatusCode.TooManyRequests,
        (message, bytes) =>
        {
          AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
          AssertNoCachedStatusHeader(message);
          Assert.Equal(TimeSpan.FromSeconds(30), message.Headers.RetryAfter?.Delta);
          Assert.True(message.Headers.CacheControl?.NoStore);
        });
  }

  [Fact]
  public async Task More_Specific_Prefix_Wins_Over_Shorter_Overlapping_One()
  {
    // /overlap/nested/a.jar must be served by the more specific "/overlap/nested" prefix (-> upstream
    // "a.jar", body "a.jar"), NOT by the shorter "/overlap" prefix (-> upstream "wrong/nested/a.jar",
    // which 404s). This holds even though "/overlap" is declared first in the config.
    await AssertGetResponse("/overlap/nested/a.jar", HttpStatusCode.OK,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        Assert.Equal("a.jar", Encoding.UTF8.GetString(bytes));
      });

    // A path that only matches the shorter prefix is still routed there (-> upstream "wrong/a.jar",
    // which 404s), confirming the shorter prefix remains active for its own paths.
    await AssertGetResponse("/overlap/a.jar", HttpStatusCode.NotFound,
      (message, bytes) => AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS));
  }

  [Fact]
  public async Task Unknown_Prefix()
  {
    await AssertGetResponse("/some_unknown_prefix/a.txt", HttpStatusCode.NotFound,
      (message, bytes) => { AssertNoStatusHeader(message); });
  }

  [Fact]
  public async Task UserAgent()
  {
    await myServer.CreateRequest("/real/a.html").GetAsync();
    var agent = myUpstreamServer.LastUserAgent;
    myOutput.WriteLine("*** UserAgent: " + agent);
    Assert.StartsWith(typeof(ProxyHttpClient).Assembly.GetCustomAttribute<AssemblyProductAttribute>()!.Product, agent);
    Assert.EndsWith(myConfig.UserAgentComment, agent);
  }

  [Fact]
  public async Task Custom_Cache_Duration_Prefix_Extends_Head_Positive_Cache()
  {
    // Custom OK duration on this prefix is 30 minutes (default for OK is 5 minutes).
    // HEAD is used because GET would persist the file to disk and StaticFiles would
    // serve subsequent requests regardless of the in-memory cache state.
    const string url = "/real-custom-ttl/gzipEncoding.txt";
    var customOkDuration = TimeSpan.FromMinutes(30);

    myTimeProvider.AdjustTime(myTimeProvider.Start);

    await AssertHeadResponse(url, HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.OK);
        AssertCachedUntilHeader(message, myTimeProvider.GetUtcNow() + customOkDuration);
      });

    // Past the 5-minute default but still within the custom 30-minute window.
    // Cached-Until reflects the original MISS time (Start), not the time of this HIT.
    myTimeProvider.Advance(TimeSpan.FromMinutes(10));
    await AssertHeadResponse(url, HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.OK);
        AssertCachedUntilHeader(message, myTimeProvider.Start + customOkDuration);
      });

    // Past the 30-minute custom window — entry should be evicted.
    myTimeProvider.Advance(TimeSpan.FromMinutes(25));
    await AssertHeadResponse(url, HttpStatusCode.OK,
      message =>
      {
        AssertStatusHeader(message, CachingProxyStatus.MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.OK);
        AssertCachedUntilHeader(message, myTimeProvider.GetUtcNow() + customOkDuration);
      });
  }

  [Fact]
  public async Task Custom_Cache_Duration_Prefix_Extends_Negative_Cache()
  {
    // Custom NotFound duration on this prefix is 15 minutes (default is 5 minutes).
    const string url = "/real-custom-ttl/not_found.txt";
    var customNotFoundDuration = TimeSpan.FromMinutes(15);

    myTimeProvider.AdjustTime(myTimeProvider.Start);

    await AssertGetResponse(url, HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.NotFound);
        AssertCachedUntilHeader(message, myTimeProvider.GetUtcNow() + customNotFoundDuration);
      });

    // Past the 5-minute default but within the custom 15-minute window.
    // Cached-Until reflects the original MISS time (Start), not the time of this HIT.
    myTimeProvider.Advance(TimeSpan.FromMinutes(10));
    await AssertGetResponse(url, HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_HIT);
        AssertCachedStatusHeader(message, HttpStatusCode.NotFound);
        AssertCachedUntilHeader(message, myTimeProvider.Start + customNotFoundDuration);
      });

    // Past the 15-minute custom window — negative cache entry should be evicted.
    myTimeProvider.Advance(TimeSpan.FromMinutes(10));
    await AssertGetResponse(url, HttpStatusCode.NotFound,
      (message, bytes) =>
      {
        AssertStatusHeader(message, CachingProxyStatus.NEGATIVE_MISS);
        AssertCachedStatusHeader(message, HttpStatusCode.NotFound);
        AssertCachedUntilHeader(message, myTimeProvider.GetUtcNow() + customNotFoundDuration);
      });
  }

  [Fact]
  public async Task CleanupService()
  {
    myTimeProvider.AdjustTime(myTimeProvider.Start);

    foreach (var directory in Directory.EnumerateDirectories(myConfig.LocalCachePath, "*", SearchOption.TopDirectoryOnly))
    {
      Directory.Delete(directory, true);
    }
    await myServer.CreateRequest("/real/a.jar").GetAsync();
    var cachedFile = Assert.Single(GetArtifacts());
    File.SetLastAccessTimeUtc(cachedFile, myTimeProvider.Start.UtcDateTime);
    // Every stored copy also gets a metadata companion (see CacheEntryMetadata).
    Assert.True(File.Exists(CacheFileProvider.GetMetadataPath(cachedFile)));

    // Within the retention period: advancing by half of it must not delete the freshly-accessed file.
    // Its companion survives too - the cutoff does not apply to one whose artifact is still there.
    myTimeProvider.Advance(myConfig.CleanupPeriod / 2);
    await DrainAsync();
    Assert.Single(GetArtifacts());
    Assert.True(File.Exists(CacheFileProvider.GetMetadataPath(cachedFile)));

    // Past the retention period: the cron-driven cleanup runs on a background task whose cutoff is
    // computed from GetUtcNow() when its FakeTimeProvider timer continuation runs. Advance a cron
    // period at a time and let that continuation run, polling until the now-expired file is deleted.
    // Polling (rather than a single fixed delay) keeps this independent of the wall-clock hour the
    // test starts at and of the timer-scheduling race between advances.
    for (var i = 0; i < 10 && GetFiles().Any(); i++)
    {
      myTimeProvider.Advance(myConfig.CleanupPeriod);
      await DrainAsync();
    }
    // Both the artifact and the companion it orphaned are gone. The companion may need a second pass:
    // within one pass it is exempt while its artifact is still on disk, whichever order they are visited.
    Assert.Empty(GetFiles());
    return;

    IEnumerable<string> GetFiles() =>
      Directory.EnumerateFiles(myConfig.LocalCachePath, "*", SearchOption.AllDirectories);

    IEnumerable<string> GetArtifacts() => GetFiles().Where(f => !CacheFileProvider.IsMetadata(f));

    // Yield repeatedly so the background cleanup loop's continuation can run after a clock change.
    static async Task DrainAsync()
    {
      for (var i = 0; i < 20; i++)
        await Task.Delay(TimeSpan.FromMilliseconds(25));
    }
  }

  // Builds a second proxy host over the same cache directory and fake clock, with a profile whose
  // catch-all rule gives every path the requested freshness window — so the freshness/revalidation
  // behavior can be exercised on /real/revalidate.txt without touching the other tests.
  private TestServer CreateRefreshAfterServer(TimeSpan refreshAfter, string? retention = null)
  {
    var config = new CachingProxyConfig
    {
      LocalCachePath = myTempDirectory,
      CachingProfiles = new Dictionary<string, CachingProfile>
      {
        ["fresh"] = new() { Rules = [new CachingRule { Pattern = ".", RefreshAfter = refreshAfter }] }
      },
      Prefixes = [new CachingProxyPrefix($"/real={myUpstreamServer.Url}", Profile: "fresh", Retention: retention)],
      MinimumFreeDiskSpaceMb = 2,
    };
    return CreateExtraServer(config);
  }

  // A template, and a literal prefix inside its space that routing must prefer.
  private TestServer CreateTemplateServer() => CreateExtraServer(new CachingProxyConfig
  {
    LocalCachePath = myTempDirectory,
    Prefixes =
    [
      $"/t/{{owner}}/{{repo}}={myUpstreamServer.Url}{{owner}}/{{repo}}",
      $"/t/group/artifact={myUpstreamServer.Url}express/-",
    ],
    MinimumFreeDiskSpaceMb = 2,
  });

  private TestServer CreateExtraServer(CachingProxyConfig config)
  {
    var host = new HostBuilder()
      .ConfigureWebHost(webHostBuilder => webHostBuilder
        .UseTestServer()
        .ConfigureAppConfiguration(cfg =>
          cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config))))
        .ConfigureOurServices()
        .ConfigureServices(services => services
          .AddSingleton(config)
          .Replace(ServiceDescriptor.Singleton<TimeProvider>(myTimeProvider)))
        .Configure((context, builder) => builder.ConfigureOurApp(context.Configuration)))
      .Build();

    myExtraHosts.Add(host);
    host.Start();
    return host.GetTestServer();
  }

  [Fact]
  public async Task Prefix_Retention_Is_Recorded_In_The_Metadata_File()
  {
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var response = await CreateRefreshAfterServer(TimeSpan.FromHours(1), retention: "3d")
             .CreateRequest("/real/revalidate.txt").GetAsync())
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using (var response = await myServer.CreateRequest("/real/a.jar").GetAsync())
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);

    var revalidateFile = Path.Combine(myTempDirectory,
      new Uri(myUpstreamServer.Url, "revalidate.txt").GetFutureCacheFileLocation());
    var jarFile = Path.Combine(myTempDirectory, new Uri(myUpstreamServer.Url, "a.jar").GetFutureCacheFileLocation());

    Assert.Same(RetentionPolicy.ThreeDays, CacheEntryMetadata.TryParse(
      await File.ReadAllTextAsync(CacheFileProvider.GetMetadataPath(revalidateFile)))?.Retention);
    var jarMetadata = CacheEntryMetadata.TryParse(await File.ReadAllTextAsync(CacheFileProvider.GetMetadataPath(jarFile)));
    Assert.NotNull(jarMetadata);
    Assert.Null(jarMetadata.Retention);
  }

  [Fact]
  public async Task A_Template_Prefix_Fetches_And_Caches_The_Upstream_Its_Route_Values_Name()
  {
    var server = CreateTemplateServer();
    using (var response = await server.CreateRequest("/t/express/-/express-1.0.0.tgz").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal("npm-tarball-content", await response.Content.ReadAsStringAsync());
    }

    Assert.Equal("/express/-/express-1.0.0.tgz", myUpstreamServer.LastRawTarget);
    Assert.True(File.Exists(Path.Combine(myTempDirectory,
      new Uri(myUpstreamServer.Url, "express/-/express-1.0.0.tgz").GetFutureCacheFileLocation())));
  }

  [Fact]
  public async Task A_Literal_Prefix_Inside_A_Template_Wins()
  {
    // Through the template this would be /group/artifact/express-1.0.0.tgz, which the upstream 404s.
    using var response = await CreateTemplateServer().CreateRequest("/t/group/artifact/express-1.0.0.tgz").GetAsync();
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("/express/-/express-1.0.0.tgz", myUpstreamServer.LastRawTarget);
  }

  [Fact]
  public async Task A_Template_Value_That_Is_Not_One_Plain_Segment_Is_A_Bad_Request()
  {
    using var response = await CreateTemplateServer().CreateRequest("/t/express%2Fx/-/express-1.0.0.tgz").GetAsync();
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    AssertStatusHeader(response, CachingProxyStatus.BAD_REQUEST);
  }

  private IEnumerable<string> CacheFiles() =>
    // Exclude the Data Protection key ring persisted under the cache dir — only count cache artifacts.
    Directory.EnumerateFiles(myTempDirectory, "*", SearchOption.AllDirectories)
      .Where(f => !f.Contains(".dataprotection-keys"));

  [Fact]
  public async Task Cache_Control_Max_Age_Reflects_RefreshAfter()
  {
    // With a freshness window configured, the served Cache-Control max-age advertises that window
    // (not the eternal 365-day default) so downstream caches revalidate in step with the proxy.
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(5));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, miss.StatusCode);
      AssertStatusHeader(miss, CachingProxyStatus.MISS);
      Assert.Equal("public, max-age=300", miss.Headers.CacheControl?.ToString());
    }

    // A plain HIT served from disk advertises the same window.
    using var hit = await server.CreateRequest("/real/revalidate.txt").GetAsync();
    AssertStatusHeader(hit, CachingProxyStatus.HIT);
    Assert.Equal("public, max-age=300", hit.Headers.CacheControl?.ToString());
  }

  [Fact]
  public async Task Stale_Copy_Is_Revalidated_Once_While_The_Upstream_Fails()
  {
    // A failed revalidation caches nothing, so the copy stays stale. A request that waited for it to fail serves
    // the copy as it is rather than spend another upstream timeout on top of its wait: back to back, the two
    // would outlast the 30 s a client gives a response head.
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";
    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);

    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Forbidden;
    myUpstreamServer.RevalidateDelayMs = 500;
    try
    {
      var before = myUpstreamServer.RevalidateRequestCount;
      var responses = await Task.WhenAll(
        server.CreateRequest("/real/revalidate.txt").GetAsync(),
        server.CreateRequest("/real/revalidate.txt").GetAsync());

      Assert.Equal(before + 1, myUpstreamServer.RevalidateRequestCount);
      foreach (var response in responses)
      {
        AssertStatusHeader(response, CachingProxyStatus.STALE);
        Assert.Equal("v1", await response.Content.ReadAsStringAsync());
        response.Dispose();
      }
    }
    finally
    {
      myUpstreamServer.RevalidateDelayMs = 0;
    }
  }

  [Fact]
  public async Task Stale_Upstream_NotModified_Is_Kept_And_Window_Resets()
  {
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, miss.StatusCode);
      AssertStatusHeader(miss, CachingProxyStatus.MISS);
      Assert.Equal("v1", await miss.Content.ReadAsStringAsync());
    }

    // Past the window, upstream reports 304: keep & serve the stored copy and reset the window.
    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotModified;
    using (var reval = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, reval.StatusCode);
      AssertStatusHeader(reval, CachingProxyStatus.REVALIDATED);
      Assert.Equal("v1", await reval.Content.ReadAsStringAsync());
    }

    // Window was reset by the touch, so an immediate request is a plain HIT with no upstream call.
    var upstreamHitsBefore = myUpstreamServer.RevalidateRequestCount;
    using (var hit = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, hit.StatusCode);
      AssertStatusHeader(hit, CachingProxyStatus.HIT);
      Assert.Equal("v1", await hit.Content.ReadAsStringAsync());
    }
    Assert.Equal(upstreamHitsBefore, myUpstreamServer.RevalidateRequestCount);
  }

  [Fact]
  public async Task Content_Metric_Counts_Both_Revalidation_Outcomes_Once()
  {
    // Both outcomes of a revalidation report status=REVALIDATED and both serve a body, but from different
    // places: a 200 relays the replacement from the upstream, a 304 serves the copy already on disk. Each
    // counts once, and the head that announced the replacement must not count on top of the transfer that
    // delivered it.
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    using var metrics = new RequestMetricRecorder(server.Services);
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);

    // Past the window and the upstream has new content: the stored 2 bytes are replaced by 9, relayed to
    // the client on the way in.
    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.RevalidateContent = "v2-longer";
    using (var replaced = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      AssertStatusHeader(replaced, CachingProxyStatus.REVALIDATED);
      Assert.Equal("v2-longer", await replaced.Content.ReadAsStringAsync());
    }

    // Past it again, this time answered 304: the upstream sends no body, so the stored copy is what ships -
    // the same 9 bytes, off disk this time.
    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotModified;
    using (var kept = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      AssertStatusHeader(kept, CachingProxyStatus.REVALIDATED);
      Assert.Equal("v2-longer", await kept.Content.ReadAsStringAsync());
    }

    Assert.Equal(["MISS", "REVALIDATED", "REVALIDATED"], metrics.TagValues("status"));
    Assert.Equal([("MISS", 2L), ("REVALIDATED", 9L), ("REVALIDATED", 9L)], metrics.ContentBytes);
  }

  [Fact]
  public async Task Stale_Upstream_Changed_Is_Replaced()
  {
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);

    // Past the window, upstream returns new content (200): replace the stored copy and serve it.
    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.RevalidateContent = "v2-bigger";
    using (var reval = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, reval.StatusCode);
      AssertStatusHeader(reval, CachingProxyStatus.REVALIDATED);
      Assert.Equal("v2-bigger", await reval.Content.ReadAsStringAsync());
    }

    // The replaced copy is fresh: an immediate request is a HIT serving the new content.
    using var hit = await server.CreateRequest("/real/revalidate.txt").GetAsync();
    AssertStatusHeader(hit, CachingProxyStatus.HIT);
    Assert.Equal("v2-bigger", await hit.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task Fresh_Window_Is_Anchored_To_Our_Stored_Date_Not_Upstream_Last_Modified()
  {
    // The freshness window must be measured from when *we* stored the copy, never from a timestamp the
    // upstream controls. Real upstreams report a Last-Modified in the past (it is preserved as the
    // cache file's own write time so the served header survives), so anchoring the window to a file
    // timestamp the upstream can drag backwards would make every stored copy born stale and revalidate
    // on every single request — silently turning RefreshAfter into "no caching at all".
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(10));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";
    myUpstreamServer.RevalidateLastModified = "Tue, 10 Jul 2018 04:58:42 GMT";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      AssertStatusHeader(miss, CachingProxyStatus.MISS);
      Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", miss.Content.Headers.GetValues("Last-Modified").Single());
    }

    // Well inside the window: a plain HIT that never reaches the upstream.
    var upstreamHitsBefore = myUpstreamServer.RevalidateRequestCount;
    using (var hit = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      AssertStatusHeader(hit, CachingProxyStatus.HIT);
      Assert.Equal("v1", await hit.Content.ReadAsStringAsync());
    }
    Assert.Equal(upstreamHitsBefore, myUpstreamServer.RevalidateRequestCount);
  }

  [Fact]
  public async Task Revalidated_Copy_Keeps_Serving_Upstream_Last_Modified()
  {
    // Resetting the window must not disturb the artifact's own timestamps. The served Last-Modified —
    // and the ETag PhysicalFile derives from it — has to survive a 304 keep, otherwise every window
    // reset would invalidate downstream caches and make them re-download an unchanged body.
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";
    myUpstreamServer.RevalidateLastModified = "Tue, 10 Jul 2018 04:58:42 GMT";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);

    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotModified;

    string? revalidatedETag;
    using (var reval = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      AssertStatusHeader(reval, CachingProxyStatus.REVALIDATED);
      Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", reval.Content.Headers.GetValues("Last-Modified").Single());
      revalidatedETag = reval.Headers.ETag?.ToString();
    }

    // And the following HIT is byte-for-byte the same entity as far as a downstream cache can tell.
    using var hit = await server.CreateRequest("/real/revalidate.txt").GetAsync();
    AssertStatusHeader(hit, CachingProxyStatus.HIT);
    Assert.Equal("Tue, 10 Jul 2018 04:58:42 GMT", hit.Content.Headers.GetValues("Last-Modified").Single());
    Assert.Equal(revalidatedETag, hit.Headers.ETag?.ToString());
  }

  [Fact]
  public async Task Revalidation_Without_Upstream_Validators_Is_Unconditional()
  {
    // An upstream that sent neither ETag nor Last-Modified leaves nothing to be conditional on. Our store
    // date in their place moves with every window reset, so a change it overtook would draw 304s for good.
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.RevalidateETag = null;
    myUpstreamServer.RevalidateLastModified = null;
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);

    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.RevalidateContent = "v2";

    using var reval = await server.CreateRequest("/real/revalidate.txt").GetAsync();
    AssertStatusHeader(reval, CachingProxyStatus.REVALIDATED);
    Assert.Equal("v2", await reval.Content.ReadAsStringAsync());
    Assert.Null(myUpstreamServer.RevalidateIfNoneMatch);
    Assert.Null(myUpstreamServer.RevalidateIfModifiedSince);
  }

  [Fact]
  public async Task Stale_Upstream_Error_Serves_Stale_Copy()
  {
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);

    // Past the window, upstream fails: keep and still serve the stale copy.
    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.ServerError;
    using (var stale = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.OK, stale.StatusCode);
      AssertStatusHeader(stale, CachingProxyStatus.STALE);
      Assert.Equal("v1", await stale.Content.ReadAsStringAsync());
    }

    Assert.NotEmpty(CacheFiles()); // the stale copy was kept on disk
  }

  [Fact]
  public async Task Stale_Upstream_NotFound_Deletes_Cache()
  {
    var server = CreateRefreshAfterServer(TimeSpan.FromMinutes(1));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.Ok;
    myUpstreamServer.RevalidateContent = "v1";

    using (var miss = await server.CreateRequest("/real/revalidate.txt").GetAsync())
      AssertStatusHeader(miss, CachingProxyStatus.MISS);
    Assert.NotEmpty(CacheFiles());

    // Past the window, upstream is gone (404): delete the stale copy and return 404.
    myTimeProvider.Advance(TimeSpan.FromMinutes(2));
    myUpstreamServer.Revalidate = UpstreamTestServer.RevalidateBehavior.NotFound;
    using (var gone = await server.CreateRequest("/real/revalidate.txt").GetAsync())
    {
      Assert.Equal(HttpStatusCode.NotFound, gone.StatusCode);
      AssertStatusHeader(gone, CachingProxyStatus.NEGATIVE_MISS);
    }

    Assert.Empty(CacheFiles()); // the stale copy was removed
  }

  // A proxy host with the two upstream time bounds under test, over its own cache directory: these tests
  // share one upstream path and would otherwise HIT each other's stored copy instead of the upstream.
  // No profile, so the path is cached forever and no revalidation muddies the timing. Warnings carries what
  // the proxy logged, which is how a test tells a failure the proxy handled from one that escaped it: an
  // abandoned transfer looks the same to the client either way, but only the handled one is logged.
  private sealed record TimeoutProxy(TestServer Server, string CachePath, WarningCollector Warnings);

  // oci serves the upstream as an OCI registry at /v2/slow instead of /slow.
  private TimeoutProxy CreateTimeoutProxy(long requestTimeoutSec, long idleReadTimeoutSec, Uri? upstreamUrl = null, bool oci = false)
  {
    var cachePath = Path.Combine(myTempDirectory, Path.GetRandomFileName());
    Directory.CreateDirectory(cachePath);

    var config = new CachingProxyConfig
    {
      LocalCachePath = cachePath,
      CachingProfiles = oci ? new Dictionary<string, CachingProfile> { ["docker"] = new() { Oci = true } } : new(),
      Prefixes = oci
        ? [new CachingProxyPrefix($"/v2/slow={upstreamUrl ?? myUpstreamServer.Url}", Profile: "docker")]
        : [$"/slow={upstreamUrl ?? myUpstreamServer.Url}"],
      MinimumFreeDiskSpaceMb = 2,
      RequestTimeoutSec = requestTimeoutSec,
      IdleReadTimeoutSec = idleReadTimeoutSec,
    };

    var warnings = new WarningCollector();
    var host = new HostBuilder()
      .ConfigureWebHost(webHostBuilder => webHostBuilder
        .UseTestServer()
        .ConfigureAppConfiguration(cfg =>
          cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config))))
        .ConfigureOurServices()
        .ConfigureServices(services => services
          .AddSingleton(config)
          .AddSingleton<ILoggerProvider>(warnings)
          .Replace(ServiceDescriptor.Singleton<TimeProvider>(myTimeProvider)))
        .Configure((context, builder) => builder.ConfigureOurApp(context.Configuration)))
      .Build();

    myExtraHosts.Add(host);
    host.Start();
    return new TimeoutProxy(host.GetTestServer(), cachePath, warnings);
  }

  // Collects the event IDs the proxy logged at Warning or above.
  private sealed class WarningCollector : ILoggerProvider
  {
    private readonly ConcurrentQueue<EventId> myEvents = new();

    public bool Logged(EventId eventId) => myEvents.Contains(eventId);
    public ILogger CreateLogger(string categoryName) => new Sink(myEvents);
    public void Dispose() {}

    private sealed class Sink(ConcurrentQueue<EventId> events) : ILogger
    {
      public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
      public IDisposable BeginScope<TState>(TState state) where TState : notnull => NullScope.Instance;

      public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
      {
        if (IsEnabled(logLevel)) events.Enqueue(eventId);
      }
    }

    private sealed class NullScope : IDisposable
    {
      public static readonly NullScope Instance = new();
      public void Dispose() {}
    }
  }

  private IEnumerable<string> StoredFiles(string cachePath) =>
    Directory.EnumerateFiles(cachePath, "*", SearchOption.AllDirectories)
      .Where(f => !f.Contains(".dataprotection-keys"));

  [Fact]
  public async Task Request_Budget_Bounds_The_Response_Head()
  {
    // The control for the test below: RequestTimeoutSec does bound something, namely the wait for the
    // response head. Here the upstream stalls before answering at all, so the budget expires first and
    // the request is negative-cached and served as a 404.
    myUpstreamServer.SlowResponseDelayMs = 1500;
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60);

    var stopwatch = Stopwatch.StartNew();
    using var response = await proxy.Server.CreateRequest("/slow/slow.txt").GetAsync();
    stopwatch.Stop();

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    AssertStatusHeader(response, CachingProxyStatus.NEGATIVE_MISS);
    // A missing route would 404 immediately and an unbounded wait would return the upstream's 200, so
    // "404 after roughly the budget" is the only outcome that means the budget fired. Without the lower
    // bound this assertion would also pass against an upstream that simply has no such route.
    Assert.True(stopwatch.Elapsed > TimeSpan.FromMilliseconds(750),
      $"expected to wait out the 1s budget, but the request returned in {stopwatch.ElapsedMilliseconds}ms");
  }

  [Fact]
  public async Task Oci_Head_Timeout_Sends_The_Client_Back_Without_Caching()
  {
    // A registry filling a cold blob from its own upstream answers only once it holds all of it (GAR: 80 s for
    // 3 GB, MRI-5989), and Docker 29 gives up after 30 s without a head and never retries a 404. So an OCI timeout
    // is a redirect to the same URL, query included (it carries the redirector's signature), and nothing is
    // negative-cached: the next request asks the upstream again.
    myUpstreamServer.SlowResponseDelayMs = 1500;
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60, oci: true);
    try
    {
      using (var pending = await proxy.Server.CreateRequest("/v2/slow/slow.txt?a=1&b=2").GetAsync())
      {
        Assert.Equal(HttpStatusCode.TemporaryRedirect, pending.StatusCode);
        AssertStatusHeader(pending, CachingProxyStatus.UPSTREAM_PENDING);
        Assert.Equal("/v2/slow/slow.txt?a=1&b=2", pending.Headers.Location?.OriginalString);
        Assert.True(pending.Headers.CacheControl?.NoStore);
      }

      myUpstreamServer.SlowResponseDelayMs = 0;
      using var answered = await proxy.Server.CreateRequest("/v2/slow/slow.txt").GetAsync();
      Assert.Equal(HttpStatusCode.OK, answered.StatusCode);
      AssertStatusHeader(answered, CachingProxyStatus.MISS);
    }
    finally
    {
      myUpstreamServer.SlowResponseDelayMs = 1500;
    }
  }

  [Fact]
  public async Task Concurrent_Misses_Fetch_The_Object_Once()
  {
    // A herd that misses the CDN (a query string it keys on and we drop) used to fetch the object once per
    // request. ~1 s of body against a 20 s budget: everyone waits for the one fetch and serves its copy.
    myUpstreamServer.SlowBodyChunks = 5;
    myUpstreamServer.SlowBodyChunkDelayMs = 200;
    try
    {
      var proxy = CreateTimeoutProxy(requestTimeoutSec: 20, idleReadTimeoutSec: 60);
      var before = myUpstreamServer.SlowBodyRequestCount;

      var responses = await Task.WhenAll(Enumerable.Range(0, 5)
        .Select(i => proxy.Server.CreateRequest($"/slow/slow-body.bin?r={i}").GetAsync()));

      Assert.Equal(before + 1, myUpstreamServer.SlowBodyRequestCount);
      Assert.Equal([nameof(CachingProxyStatus.HIT), nameof(CachingProxyStatus.HIT), nameof(CachingProxyStatus.HIT),
          nameof(CachingProxyStatus.HIT), nameof(CachingProxyStatus.MISS)],
        responses.Select(r => r.Headers.GetValues(CachingProxyConstants.StatusHeader).Single()).Order());
      foreach (var response in responses)
      {
        Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 5, (await response.Content.ReadAsByteArrayAsync()).Length);
        response.Dispose();
      }
    }
    finally
    {
      myUpstreamServer.SlowBodyChunks = 20;
    }
  }

  [Fact]
  public async Task Oci_Request_Queued_Behind_A_Slow_Fetch_Is_Sent_Back_To_Ask_Again()
  {
    // The leader streams to its own client while it stores, so a waiter has no head to send until the whole body
    // is in, and Docker 29 gives up after 30 s without one. ~4 s of body against a 1 s budget: the waiter is
    // redirected to itself, query and all, and nothing is cached for it.
    myUpstreamServer.SlowBodyChunks = 8;
    myUpstreamServer.SlowBodyChunkDelayMs = 500;
    try
    {
      var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60, oci: true);
      var before = myUpstreamServer.SlowBodyRequestCount;

      var responses = await Task.WhenAll(
        proxy.Server.CreateRequest("/v2/slow/slow-body.bin?a=1").GetAsync(),
        proxy.Server.CreateRequest("/v2/slow/slow-body.bin?a=1").GetAsync());

      Assert.Equal(before + 1, myUpstreamServer.SlowBodyRequestCount);
      Assert.Equal([nameof(CachingProxyStatus.MISS), nameof(CachingProxyStatus.UPSTREAM_PENDING)],
        responses.Select(r => r.Headers.GetValues(CachingProxyConstants.StatusHeader).Single()).Order());
      var pending = responses.Single(r => r.StatusCode == HttpStatusCode.TemporaryRedirect);
      Assert.Equal("/v2/slow/slow-body.bin?a=1", pending.Headers.Location?.OriginalString);
      Assert.True(pending.Headers.CacheControl?.NoStore);
      foreach (var response in responses) response.Dispose();

      using var again = await proxy.Server.CreateRequest("/v2/slow/slow-body.bin?a=1").GetAsync();
      AssertStatusHeader(again, CachingProxyStatus.HIT);
    }
    finally
    {
      myUpstreamServer.SlowBodyChunks = 20;
      myUpstreamServer.SlowBodyChunkDelayMs = 200;
    }
  }

  [Fact]
  public async Task Request_Queued_Behind_A_Slow_Fetch_Fetches_On_Its_Own_Unless_Oci()
  {
    // Gradle's Apache HttpClient refuses a redirect to a URL it has already been sent to (CircularRedirectException;
    // through the redirector that is the first one), so outside OCI a waiter past the budget fetches the object
    // itself: one more upstream fetch, never a redirect.
    myUpstreamServer.SlowBodyChunks = 8;
    myUpstreamServer.SlowBodyChunkDelayMs = 500;
    try
    {
      var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60);
      var before = myUpstreamServer.SlowBodyRequestCount;

      var responses = await Task.WhenAll(
        proxy.Server.CreateRequest("/slow/slow-body.bin?a=1").GetAsync(),
        proxy.Server.CreateRequest("/slow/slow-body.bin?a=1").GetAsync());

      Assert.Equal(before + 2, myUpstreamServer.SlowBodyRequestCount);
      Assert.All(responses, r => Assert.Equal(HttpStatusCode.OK, r.StatusCode));
      foreach (var response in responses)
      {
        Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 8, (await response.Content.ReadAsByteArrayAsync()).Length);
        response.Dispose();
      }

      using var again = await proxy.Server.CreateRequest("/slow/slow-body.bin?a=1").GetAsync();
      AssertStatusHeader(again, CachingProxyStatus.HIT);
    }
    finally
    {
      myUpstreamServer.SlowBodyChunks = 20;
      myUpstreamServer.SlowBodyChunkDelayMs = 200;
    }
  }

  [Fact]
  public async Task Head_Does_Not_Queue_Behind_A_Fill()
  {
    // A HEAD stores no body, so it has nothing to wait for: behind a ~4 s fill with a 1 s budget it would be sent
    // back to ask again, though its answer never depended on the fill.
    myUpstreamServer.SlowBodyChunks = 8;
    myUpstreamServer.SlowBodyChunkDelayMs = 500;
    try
    {
      var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60);
      var fill = proxy.Server.CreateRequest("/slow/slow-body.bin").GetAsync();
      await Task.Delay(200);

      using var head = await proxy.Server.CreateRequest("/slow/slow-body.bin").SendAsync(HttpMethod.Head.Method);
      Assert.NotEqual(nameof(CachingProxyStatus.UPSTREAM_PENDING), head.Headers.GetValues(CachingProxyConstants.StatusHeader).Single());

      using var filled = await fill;
      AssertStatusHeader(filled, CachingProxyStatus.MISS);
    }
    finally
    {
      myUpstreamServer.SlowBodyChunks = 20;
      myUpstreamServer.SlowBodyChunkDelayMs = 200;
    }
  }

  [Fact]
  public async Task Oci_Request_Queued_Past_The_Limit_Fetches_On_Its_Own()
  {
    // An upstream that trickles keeps the leader's permit for as long as it trickles, and Docker 26 follows any
    // number of redirects. So once an object has been queuing for OciPendingUpstreams.Limit, its waiters stop
    // waiting and fetch it themselves, as they did before there was a lock.
    myUpstreamServer.SlowBodyChunks = 8;
    myUpstreamServer.SlowBodyChunkDelayMs = 500;
    try
    {
      var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60, oci: true);
      var before = myUpstreamServer.SlowBodyRequestCount;

      var leader = proxy.Server.CreateRequest("/v2/slow/slow-body.bin").GetAsync();
      await Task.Delay(200);

      using (var pending = await proxy.Server.CreateRequest("/v2/slow/slow-body.bin").GetAsync())
        AssertStatusHeader(pending, CachingProxyStatus.UPSTREAM_PENDING);

      myTimeProvider.Advance(OciPendingUpstreams.Limit);

      using var own = await proxy.Server.CreateRequest("/v2/slow/slow-body.bin").GetAsync();
      Assert.Equal(HttpStatusCode.OK, own.StatusCode);
      AssertStatusHeader(own, CachingProxyStatus.MISS);
      Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 8, (await own.Content.ReadAsByteArrayAsync()).Length);

      using var led = await leader;
      AssertStatusHeader(led, CachingProxyStatus.MISS);
      Assert.Equal(before + 2, myUpstreamServer.SlowBodyRequestCount);
    }
    finally
    {
      myUpstreamServer.SlowBodyChunks = 20;
      myUpstreamServer.SlowBodyChunkDelayMs = 200;
    }
  }

  [Fact]
  public async Task Oci_Object_Pending_Past_The_Limit_Is_Negative_Cached()
  {
    // Docker 26 follows any number of redirects, so the loop is bounded per object: once it has been pending for
    // OciPendingUpstreams.Limit, the next timeout is negative-cached like any other.
    myUpstreamServer.SlowResponseDelayMs = 1500;
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60, oci: true);

    using (var pending = await proxy.Server.CreateRequest("/v2/slow/slow.txt").GetAsync())
      AssertStatusHeader(pending, CachingProxyStatus.UPSTREAM_PENDING);

    myTimeProvider.Advance(OciPendingUpstreams.Limit);

    using var stuck = await proxy.Server.CreateRequest("/v2/slow/slow.txt").GetAsync();
    Assert.Equal(HttpStatusCode.NotFound, stuck.StatusCode);
    AssertStatusHeader(stuck, CachingProxyStatus.NEGATIVE_MISS);
  }

  [Fact]
  public async Task Request_Budget_Does_Not_Bound_The_Body_Transfer()
  {
    // Pins a load-bearing and easily-misread property of HttpClient.Timeout: under
    // HttpCompletionOption.ResponseHeadersRead it bounds the wait for the response head only, and stops
    // counting once the head arrives. So no request budget limits how long a body takes - which is the
    // entire download for an OCI layer, and why IdleReadTimeoutSec exists.
    //
    // Asserted rather than left implicit because the opposite is the intuitive reading, and sizing
    // RequestTimeoutSec for a large download would be cargo-culting a bound that was never applied. If a
    // future runtime starts charging the body against the budget, this test fails and the timeout
    // comments in CachingProxyConfig and appsettings.json need revisiting.
    myUpstreamServer.SlowBodyChunks = 8;
    myUpstreamServer.SlowBodyChunkDelayMs = 500; // ~4s of body against the 1s budget below
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 1, idleReadTimeoutSec: 60);

    var stopwatch = Stopwatch.StartNew();
    using var response = await proxy.Server.CreateRequest("/slow/slow-body.bin").GetAsync();
    var body = await response.Content.ReadAsByteArrayAsync();
    stopwatch.Stop();

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    AssertStatusHeader(response, CachingProxyStatus.MISS);
    Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 8, body.Length);
    Assert.True(stopwatch.Elapsed > TimeSpan.FromSeconds(2),
      $"expected the body to outlast the 1s budget, but the whole request took {stopwatch.ElapsedMilliseconds}ms");
  }

  [Fact]
  public async Task Idle_Read_Timeout_Abandons_A_Stalled_Body()
  {
    // The bound that does cover the body: the upstream sends a head and one chunk, then goes silent for
    // far longer than IdleReadTimeoutSec. Nothing else would stop this - the head budget is already spent
    // and RequestAborted only fires when our own client leaves.
    myUpstreamServer.SlowBodyChunks = 5;
    myUpstreamServer.SlowBodyChunkDelayMs = 5000;
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 20, idleReadTimeoutSec: 1);

    using var client = proxy.Server.CreateClient();
    var stopwatch = Stopwatch.StartNew();
    using var response = await client.GetAsync("/slow/slow-body.bin", HttpCompletionOption.ResponseHeadersRead);

    // The head was committed before the stall, so there is no error status to serve: 200 with a declared
    // Content-Length the body will never reach.
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 5, GetContentLength(response));

    // Which leaves aborting as the only honest signal, and HttpClient surfaces the short body as an error.
    var error = await Record.ExceptionAsync(() => response.Content.ReadAsByteArrayAsync());
    stopwatch.Stop();
    Assert.NotNull(error);
    Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(4),
      $"expected to give up ~1s into the stall, but took {stopwatch.ElapsedMilliseconds}ms");

    // Handled by the proxy rather than thrown out of it, which the client cannot tell apart.
    Assert.True(proxy.Warnings.Logged(Event.IncompleteUpstreamBody), "the abandoned transfer was not logged");

    // A partial body must never become a cache entry, and the temp file it was written to must be gone.
    Assert.Empty(StoredFiles(proxy.CachePath));
  }

  [Fact]
  public async Task Idle_Read_Timeout_Tolerates_A_Slow_But_Progressing_Body()
  {
    // The point of an idle bound rather than a total one: this transfer takes ~2.4s with a 1s timeout and
    // must still succeed, because no single gap exceeds it. A total budget generous enough for a
    // multi-gigabyte layer would be useless as a hang detector; this one stays useful at any size.
    myUpstreamServer.SlowBodyChunks = 8;
    myUpstreamServer.SlowBodyChunkDelayMs = 300;
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 20, idleReadTimeoutSec: 1);

    var stopwatch = Stopwatch.StartNew();
    using var response = await proxy.Server.CreateRequest("/slow/slow-body.bin").GetAsync();
    var body = await response.Content.ReadAsByteArrayAsync();
    stopwatch.Stop();

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    AssertStatusHeader(response, CachingProxyStatus.MISS);
    Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 8, body.Length);
    Assert.True(stopwatch.Elapsed > TimeSpan.FromSeconds(1),
      $"expected the transfer to outlast the 1s idle timeout, but it took {stopwatch.ElapsedMilliseconds}ms");

    // And it was stored, so the timeout did not quietly truncate what it let through.
    using var hit = await proxy.Server.CreateRequest("/slow/slow-body.bin").GetAsync();
    AssertStatusHeader(hit, CachingProxyStatus.HIT);
    Assert.Equal(UpstreamTestServer.SlowBodyChunkSize * 8, (await hit.Content.ReadAsByteArrayAsync()).Length);
  }

  [Fact]
  public async Task An_Upstream_That_Ends_The_Body_Early_Is_Abandoned()
  {
    // The sibling of the stall above, and the one production actually sees: the upstream sends a head, part
    // of the body, then ends the transfer. The read fails instead of hanging, so no timer is involved - only
    // whether the failure is handled where the stall is.
    using var upstream = new TruncatingUpstream();
    var proxy = CreateTimeoutProxy(requestTimeoutSec: 20, idleReadTimeoutSec: 60, upstreamUrl: upstream.Url);

    using var client = proxy.Server.CreateClient();
    using var response = await client.GetAsync("/slow/truncated-body.bin", HttpCompletionOption.ResponseHeadersRead);

    // Same shape as the stall: the head went out before the failure, so it carries the upstream's declared
    // Content-Length, which the body will never reach, and aborting is the only signal left.
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(TruncatingUpstream.DeclaredLength, GetContentLength(response));

    Assert.NotNull(await Record.ExceptionAsync(() => response.Content.ReadAsByteArrayAsync()));

    // The client cannot distinguish an abandoned transfer from one whose exception escaped the proxy - both
    // arrive as a short body - so the log is what says this was handled and not reported as a crash.
    Assert.True(proxy.Warnings.Logged(Event.IncompleteUpstreamBody), "the abandoned transfer was not logged");

    // A partial body must never become a cache entry, and its temp file must be gone.
    Assert.Empty(StoredFiles(proxy.CachePath));
  }

  // Several accept values are sent as several Accept header lines, the shape docker/distribution's puller
  // uses (one req.Header.Add per media type). RFC 9110 5.3 makes that identical to one comma-joined line,
  // and a reader that takes only the first line truncates the client's list (MRI-5282).
  private async Task AssertGetResponse(string url, HttpStatusCode expectedCode,
    Action<HttpResponseMessage, byte[]> assertions, params string[] accept)
  {
    myOutput.WriteLine($"*** GET {url}{(accept.Length == 0 ? "" : $" (Accept: {string.Join(" | ", accept)})")}");
    var request = myServer.CreateRequest(url);
    foreach (var value in accept) request.AddHeader("Accept", value);
    using var response = await request.GetAsync();
    var bytes = await response.Content.ReadAsByteArrayAsync();

    myOutput.WriteLine(response.ToString());
    if (bytes.All(c => c < 128) && bytes.Length < 200)
      myOutput.WriteLine("Body: " + Encoding.UTF8.GetString(bytes));

    Assert.Equal(expectedCode, response.StatusCode);
    assertions(response, bytes);
  }

  private async Task AssertHeadResponse(string url, HttpStatusCode expectedCode, Action<HttpResponseMessage> assertions)
  {
    myOutput.WriteLine("*** HEAD " + url);
    using var response = await myServer.CreateRequest(url).SendAsync(HttpMethod.Head.Method);
    myOutput.WriteLine(response.ToString());
    Assert.Equal(expectedCode, response.StatusCode);
    assertions(response);
  }

  private async Task AssertPostResponse(string url, HttpStatusCode expectedCode, Action<HttpResponseMessage> assertions)
  {
    myOutput.WriteLine("*** POST " + url);
    using var response = await myServer.CreateRequest(url).SendAsync(HttpMethod.Post.Method);
    myOutput.WriteLine(response.ToString());
    Assert.Equal(expectedCode, response.StatusCode);
    assertions(response);
  }

  private static long? GetContentLength(HttpResponseMessage response)
  {
    var values = response.Content.Headers.FirstOrDefault(x => x.Key == "Content-Length").Value;
    if (values == null) return null;
    return long.Parse(values.First());
  }

  private static void AssertStatusHeader(HttpResponseMessage response, CachingProxyStatus status)
  {
    var statusHeader = response.Headers.GetValues(CachingProxyConstants.StatusHeader).FirstOrDefault();
    Assert.Equal(status.ToString(), statusHeader);
  }

  private static void AssertCachedStatusHeader(HttpResponseMessage response, HttpStatusCode status)
  {
    var statusHeader = response.Headers.GetValues(CachingProxyConstants.CachedStatusHeader).FirstOrDefault();
    Assert.Equal(((int) status).ToString(), statusHeader);
  }

  private static void AssertCachedUntilHeader(HttpResponseMessage response, DateTimeOffset expected)
  {
    var untilHeader = response.Headers.GetValues(CachingProxyConstants.CachedUntilHeader).FirstOrDefault();
    Assert.Equal(expected.ToString("R"), untilHeader);
  }

  private static void AssertNoStatusHeader(HttpResponseMessage response)
  {
    if (response.Headers.TryGetValues(CachingProxyConstants.StatusHeader, out var headers))
    {
      throw new Exception($"Expected no {CachingProxyConstants.StatusHeader} header, but got: " + string.Join(", ", headers));
    }
  }

  private static void AssertNoCachedStatusHeader(HttpResponseMessage response)
  {
    if (response.Headers.TryGetValues(CachingProxyConstants.CachedStatusHeader, out var headers))
    {
      throw new Exception($"Expected no {CachingProxyConstants.CachedStatusHeader} header, but got: " + string.Join(", ", headers));
    }
  }

  // ReSharper disable once InconsistentNaming
  private static string SHA256(byte[] input)
  {
    var hash = System.Security.Cryptography.SHA256.HashData(input);
    return string.Join("", hash.Select(b => b.ToString("x2")).ToArray());
  }

  Task IAsyncLifetime.InitializeAsync()
  {
    Environment.SetEnvironmentVariable("SENTRY_RELEASE", "release@1.0.0");
    return myHost.StartAsync();
  }

  async Task IAsyncLifetime.DisposeAsync()
  {
    foreach (var host in myExtraHosts)
      await host.StopAsync();
    await myHost.StopAsync();
    Directory.Delete(myTempDirectory, true);
  }
}
