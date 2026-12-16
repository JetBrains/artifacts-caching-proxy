using System;
using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

// End-to-end coverage for HMAC redirect-signature validation: a cache-redirector signs a 307 to this
// proxy with cr_exp/cr_sig query parameters (the client JWT is dropped on the cross-host hop), and the
// proxy must accept that signature as sufficient authorization for a private prefix. The signing here
// is a faithful C# re-implementation of the redirector's Lua auth.lua, so these tests double as an
// interop contract. Asserts: valid signature -> proxied (and Cache-Control: private), every failure
// mode (no signature, tampered path, wrong key, expired) -> 401, except an expired signature of ours,
// which is sent back to the redirector with a 307 to be renewed. Also asserts that signatures are inert
// when no key is configured, and covers both inbound-auth shapes: a signature alongside JWT validation
// (JWT still accepted), and the deployed signature-only one, where a client JWT is rejected because the
// redirector is the layer that validates it.
//
// The rotation tests further down cover the three states of a rotation against a multi-key ring (active
// accepted, retiring still accepted, dropped rejected) plus a forgery attempt against one.
public class RedirectSignatureAuthTest : IAsyncLifetime
{
  private const string Issuer = "https://issuer.example.com";
  private const string Audience = "artifacts-caching-proxy";
  private const string SigningKey = "super-secret-shared-hmac-key-32bytes";
  // A second, distinct key of legal length, used for the rotation-overlap tests below.
  private const string RotatedSigningKey = "the-next-shared-hmac-key-32bytes-ok";
  private const string EdgeKey = "the-edge-only-hmac-key-32bytes-ok";

  private readonly RSA myRsa = RSA.Create(2048);
  private readonly ECDsa mySigningPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
  private readonly ECDsa myOtherPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
  private const string Kid = "test-key-1";

  private readonly WebApplication myAuthServer;
  private readonly WebApplication myUpstreamServer;
  private string myTempDirectory = "";
  private IHost? myProxyHost;
  // The path and Authorization the upstream last received.
  private volatile string myLastUpstreamRequest = "";

  public RedirectSignatureAuthTest()
  {
    myAuthServer = BuildKestrel(router =>
    {
      router.MapGet("jwks.json", (_, res, _) =>
      {
        res.ContentType = "application/json";
        return res.WriteAsync(JwksJson(myRsa));
      });
      // The /private upstream requires auth, so proxying it needs an upstream access token from here.
      router.MapPost("token", (_, res, _) =>
      {
        res.ContentType = "application/json";
        return res.WriteAsync(JsonSerializer.Serialize(new
        {
          access_token = "issued-access-token", token_type = "Bearer", expires_in = 3600,
        }));
      });
    });

    myUpstreamServer = BuildKestrel(router => router.MapGet("{*path}", (req, res, _) =>
    {
      myLastUpstreamRequest = $"{req.Path} {req.Headers.Authorization}";
      if (!req.Path.StartsWithSegments("/secure/v3/registration1"))
        return res.WriteSizedAsync("artifact-body");
      // A registration document, whose links name the upstream itself.
      res.ContentType = "application/json";
      return res.WriteAsync($"{{\"@id\":\"{UrlOf(myUpstreamServer!)}{req.Path.Value![1..]}\"}}");
    }));
  }

  // MRI-4855: Sandbox and Production share the proxy, so a signed request names the redirector it came
  // through (cr_host) and the links rewritten for it lead back there.
  private const string ConfiguredPublicUrl = "https://cache-redirector.example.test/";
  private const string RegistrationPath = "/private-nuget/v3/registration1/a/index.json";

  private static string RegistrationOn(string host) =>
    $"{{\"@id\":\"https://{host}/private-nuget/v3/registration1/a/index.json\"}}";

  [Fact]
  public async Task Signed_Public_Host_Moves_Rewritten_Links_In_A_Cache_Entry_Of_Its_Own()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    // Alternated, so each answer also proves the other host's stored copy did not leak into it.
    foreach (var _ in new[] { 1, 2 })
    {
      Assert.Equal(RegistrationOn("sandbox.example.test"),
        await client.GetStringAsync(Sign($"{RegistrationPath}?cr_host=sandbox.example.test")));
      Assert.Equal(RegistrationOn("cache-redirector.example.test"), await client.GetStringAsync(Sign(RegistrationPath)));
    }
  }

  [Fact]
  public async Task Public_Host_Is_Honoured_Only_When_Signed()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    // Appended after signing: the signature no longer covers the query.
    var forged = await client.GetAsync(Sign(RegistrationPath) + "&cr_host=evil.example.test");
    Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);

    // A JWT client is not a redirector deployment.
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken());
    Assert.Equal(RegistrationOn("cache-redirector.example.test"),
      await client.GetStringAsync($"{RegistrationPath}?cr_host=evil.example.test"));
  }

  [Fact]
  public async Task Signed_Public_Host_That_Is_Not_A_Host_Name_Is_Ignored()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    Assert.Equal(RegistrationOn("cache-redirector.example.test"),
      await client.GetStringAsync(Sign($"{RegistrationPath}?cr_host=evil.example.test%2Fpath")));
  }

  [Fact]
  public async Task Redirect_Location_Drops_The_Public_Host()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private-redirect/-/v1/search?text=express&cr_host=sandbox.example.test"));

    Assert.Equal(HttpStatusCode.RedirectKeepVerb, response.StatusCode);
    Assert.Equal($"{UrlOf(myUpstreamServer)}secure/-/v1/search?text=express", response.Headers.Location?.ToString());
  }

  [Fact]
  public async Task A_Credentialed_Template_Is_Gated_And_Fetches_With_Its_Credential()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/private-t/some-repo/one.jar")).StatusCode);

    Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Sign("/private/some-repo/two.jar"))).StatusCode);
    var credential = myLastUpstreamRequest.Split(' ', 2)[1];
    Assert.NotEmpty(credential);

    var response = await client.GetAsync(Sign("/private-t/some-repo/one.jar"));
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal($"/secure/some-repo/one.jar {credential}", myLastUpstreamRequest);
  }

  [Fact]
  public async Task Valid_Signature_Is_Served()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar"));

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("artifact-body", await response.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task Valid_Signature_With_Existing_Query_Is_Served()
  {
    // path_and_query includes a pre-existing query string; cr_exp/cr_sig are appended after it and must
    // be stripped back off in the exact same way to recompute the signature.
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar?classifier=sources&ext=jar"));

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
  }

  [Fact]
  public async Task Redirect_Location_Keeps_The_Query_But_Not_The_Signature()
  {
    // A Redirect rule forwards the request's own query in its Location, and cr_exp/cr_sig must not travel
    // with it: they are a credential for this proxy, so at the origin they buy nothing and cost the
    // disclosure of our signature, replayable here until it expires.
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private-redirect/-/v1/search?text=express&size=1"));

    Assert.Equal(HttpStatusCode.RedirectKeepVerb, response.StatusCode);
    Assert.Equal($"{UrlOf(myUpstreamServer)}secure/-/v1/search?text=express&size=1",
      response.Headers.Location?.ToString());
  }

  // MRI-6068: an unstripped cr_esig lands inside the signed payload and 401s every signed request.

  [Fact]
  public async Task Signature_With_An_Edge_Parameter_Is_Served()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar", edgeKey: EdgeKey));

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("artifact-body", await response.Content.ReadAsStringAsync());
  }

  [Fact]
  public async Task Edge_Parameter_Is_Not_Verified_Here()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar") + "&cr_esig=not-a-signature");

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
  }

  [Fact]
  public async Task Redirect_Location_Drops_The_Edge_Parameter()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(
      Sign("/private-redirect/-/v1/search?text=express&size=1", edgeKey: EdgeKey));

    Assert.Equal(HttpStatusCode.RedirectKeepVerb, response.StatusCode);
    Assert.Equal($"{UrlOf(myUpstreamServer)}secure/-/v1/search?text=express&size=1",
      response.Headers.Location?.ToString());
  }

  [Fact]
  public async Task Expired_Signature_With_An_Edge_Parameter_Is_Sent_Back_Without_It()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(
      Sign("/private/one.jar", expiry: DateTimeOffset.UtcNow.AddMinutes(-5), edgeKey: EdgeKey));

    Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
    Assert.Equal("https://cache-redirector.example.test/private/one.jar",
      response.Headers.Location?.ToString());
  }

  [Fact]
  public async Task Valid_Signature_Response_Is_Cache_Control_Private()
  {
    // A signature authorizes exactly one client's redirect, so the artifact must not be stored by
    // shared caches — same treatment as a JWT-authenticated request.
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar"));

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("max-age=31536000, private", response.Headers.CacheControl?.ToString());
  }

  // MRI-5711: edge verification. A signed request the CloudFront edge verified itself may be stored there,
  // so it is answered public plus the flag the viewer-response function turns back into private. Every
  // other combination keeps today's private header and carries no flag.

  [Fact]
  public async Task Edge_Verified_Signature_Is_Public_With_Flag()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await SendAsync(client, Sign("/private/one.jar"), edgeVerified: "1");

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("public, max-age=31536000", response.Headers.CacheControl?.ToString());
    Assert.Equal("1", Assert.Single(response.Headers.GetValues(CachingProxyConstants.EdgeCacheableHeader)));

    // The second request is served off the local cache file, a different code path to the same header.
    var cached = await SendAsync(client, Sign("/private/one.jar"), edgeVerified: "1");
    Assert.Equal("public, max-age=31536000", cached.Headers.CacheControl?.ToString());
    Assert.True(cached.Headers.Contains(CachingProxyConstants.EdgeCacheableHeader));
  }

  [Fact]
  public async Task Edge_Flag_Without_Signature_Is_Unauthorized()
  {
    // The flag is no credential: the proxy still authorizes on the signature alone.
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await SendAsync(client, "/private/one.jar", edgeVerified: "1");

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.False(response.Headers.Contains(CachingProxyConstants.EdgeCacheableHeader));
  }

  [Fact]
  public async Task Edge_Flag_With_Bad_Signature_Is_Unauthorized()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await SendAsync(client, Sign("/private/one.jar", key: "the-wrong-key"), edgeVerified: "1");

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.False(response.Headers.Contains(CachingProxyConstants.EdgeCacheableHeader));
  }

  [Theory]
  [InlineData("0")]
  [InlineData("true")]
  [InlineData("")]
  public async Task Signature_With_Other_Edge_Flag_Value_Stays_Private(string value)
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await SendAsync(client, Sign("/private/one.jar"), edgeVerified: value);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("max-age=31536000, private", response.Headers.CacheControl?.ToString());
    Assert.False(response.Headers.Contains(CachingProxyConstants.EdgeCacheableHeader));
  }

  [Fact]
  public async Task Jwt_With_Edge_Flag_Stays_Private()
  {
    // Each credential would be its own edge entry, so only signatures are ever made edge-cacheable.
    using var client = myProxyHost!.GetTestServer().CreateClient();
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken());

    var response = await SendAsync(client, "/private/one.jar", edgeVerified: "1");

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("max-age=31536000, private", response.Headers.CacheControl?.ToString());
    Assert.False(response.Headers.Contains(CachingProxyConstants.EdgeCacheableHeader));
  }

  [Fact]
  public async Task Edge_Verdict_Is_Counted_Against_Proxy_Decision()
  {
    using var verdicts = new EdgeVerdictRecorder(myProxyHost!);
    using var client = myProxyHost!.GetTestServer().CreateClient();

    await SendAsync(client, Sign("/private/one.jar"), edgeVerdict: "valid");
    await SendAsync(client, Sign("/private/one.jar", key: "the-wrong-key"), edgeVerdict: "valid");
    await SendAsync(client, Sign("/private/one.jar"), edgeVerdict: "mismatch");
    await SendAsync(client, Sign("/private/one.jar"), edgeVerdict: "made-up");
    await SendAsync(client, Sign("/private/one.jar"));
    // No signature, no verification: nothing to compare.
    await SendAsync(client, "/private/one.jar", edgeVerdict: "absent");

    Assert.Equal(
      ["valid/accept", "valid/reject", "mismatch/accept", "other/accept", "none/accept"],
      verdicts.Recorded);
  }

  private static Task<HttpResponseMessage> SendAsync(
    HttpClient client, string pathAndQuery, string? edgeVerified = null, string? edgeVerdict = null)
  {
    var request = new HttpRequestMessage(HttpMethod.Get, pathAndQuery);
    if (edgeVerified != null)
      request.Headers.TryAddWithoutValidation(CachingProxyConstants.EdgeVerifiedHeader, edgeVerified);
    if (edgeVerdict != null)
      request.Headers.TryAddWithoutValidation(CachingProxyConstants.EdgeVerdictHeader, edgeVerdict);
    return client.SendAsync(request);
  }

  // caching_edge_signature_verdicts as "edge/proxy", in order. Bound to this host's Meter, like
  // RequestMetricRecorder, so other test hosts publishing the same counter do not leak in.
  private sealed class EdgeVerdictRecorder : IDisposable
  {
    private readonly MeterListener myListener = new();
    private readonly ConcurrentQueue<string> myRecorded = new();

    public EdgeVerdictRecorder(IHost host)
    {
      var meter = host.Services.GetRequiredService<CachingProxyMetrics>().Meter;
      myListener.InstrumentPublished = (instrument, listener) =>
      {
        if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == "caching_edge_signature_verdicts")
          listener.EnableMeasurementEvents(instrument);
      };
      myListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
      {
        string? edge = null, proxy = null;
        foreach (var tag in tags)
        {
          if (tag.Key == "edge") edge = tag.Value as string;
          if (tag.Key == "proxy") proxy = tag.Value as string;
        }
        myRecorded.Enqueue($"{edge}/{proxy}");
      });
      myListener.Start();
    }

    public string[] Recorded => [.. myRecorded];

    public void Dispose() => myListener.Dispose();
  }

  [Fact]
  public async Task No_Signature_Is_Unauthorized()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync("/private/one.jar");

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task Tampered_Path_Is_Unauthorized()
  {
    // Sign one path, then request a different one with the same cr_exp/cr_sig: the recomputed HMAC over
    // the actual request line must not match.
    using var client = myProxyHost!.GetTestServer().CreateClient();
    var signed = Sign("/private/one.jar");
    var tampered = signed.Replace("/private/one.jar", "/private/evil.jar");

    var response = await client.GetAsync(tampered);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task Wrong_Key_Is_Unauthorized()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar", key: "the-wrong-key"));

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Theory]
  // Expired well beyond the default 30s clock-skew tolerance.
  [InlineData("/private/one.jar", "https://cache-redirector.example.test/private/one.jar")]
  [InlineData("/private/one.jar?classifier=sources", "https://cache-redirector.example.test/private/one.jar?classifier=sources")]
  [InlineData("/private/one.jar?cr_host=sandbox.example.test", "https://sandbox.example.test/private/one.jar")]
  [InlineData("/private-t/some-repo/one.jar", "https://cache-redirector.example.test/private-t/some-repo/one.jar")]
  public async Task Expired_Signature_Of_Ours_Is_Sent_Back_To_The_Redirector(string pathAndQuery, string redirector)
  {
    // CACHE-REDIRECTOR-4Q: a resumed download re-requests the signed URL long after it expired.
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign(pathAndQuery, expiry: DateTimeOffset.UtcNow.AddMinutes(-5)));

    Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
    Assert.Equal(redirector, response.Headers.Location?.ToString());
    Assert.True(response.Headers.CacheControl?.NoStore);
  }

  [Fact]
  public async Task Expired_Signature_Not_Of_Ours_Is_Unauthorized()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(
      Sign("/private/one.jar", key: "the-wrong-key-of-legal-length-32b", expiry: DateTimeOffset.UtcNow.AddMinutes(-5)));

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    Assert.Null(response.Headers.Location);
  }

  [Fact]
  public async Task Expired_Signature_Is_Unauthorized_With_No_Redirector_To_Renew_It()
  {
    using var host = BuildProxyHost(BuildConfig(publicUrl: null));
    await host.StartAsync();
    try
    {
      using var client = host.GetTestServer().CreateClient();
      var response = await client.GetAsync(Sign("/private/one.jar", expiry: DateTimeOffset.UtcNow.AddMinutes(-5)));
      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
    finally
    {
      await host.StopAsync();
    }
  }

  [Fact]
  public async Task Expired_Signature_On_An_Ungated_Prefix_Is_Served()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/public/one.jar", expiry: DateTimeOffset.UtcNow.AddMinutes(-5)));

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
  }

  [Fact]
  public async Task Excessively_Long_Lived_Signature_Is_Unauthorized()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync(Sign("/private/one.jar", expiry: DateTimeOffset.UtcNow.AddDays(1)));

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task Garbage_Signature_Is_Unauthorized()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();
    var exp = DateTimeOffset.UtcNow.AddMinutes(5).ToUnixTimeSeconds();

    var response = await client.GetAsync($"/private/one.jar?cr_exp={exp}&cr_sig=not-a-real-signature");

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task Out_Of_Range_Expiry_Is_Unauthorized_Not_Server_Error()
  {
    using var client = myProxyHost!.GetTestServer().CreateClient();

    var response = await client.GetAsync($"/private/one.jar?cr_exp={long.MaxValue}&cr_sig=AA");

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Fact]
  public async Task Jwt_Still_Works_When_Signature_Is_Configured()
  {
    // A request without cr_sig forwards to the JwtBearer scheme, so direct clients presenting a JWT keep
    // working even though redirect-signature validation is enabled.
    using var client = myProxyHost!.GetTestServer().CreateClient();
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken());

    var response = await client.GetAsync("/private/one.jar");

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
  }

  [Fact]
  public async Task Signature_Is_Inert_When_Not_Configured()
  {
    // Without RedirectSignature configured, cr_sig is meaningless: JwtBearer is the sole scheme and a
    // signed-but-tokenless request fails closed.
    using var host = BuildProxyHost(BuildConfig(withSignature: false));
    await host.StartAsync();
    try
    {
      using var client = host.GetTestServer().CreateClient();

      var response = await client.GetAsync(Sign("/private/one.jar"));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
    finally
    {
      await host.StopAsync();
    }
  }

  [Fact]
  public async Task Valid_Signature_Is_Served_When_Jwt_Validation_Is_Off()
  {
    // The deployed configuration: no JWT parameters at all, so the signature handler is the only scheme
    // and a signed redirect has to be sufficient on its own.
    await WithJwtValidationOff(async client =>
    {
      var response = await client.GetAsync(Sign("/private/one.jar"));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal("artifact-body", await response.Content.ReadAsStringAsync());
    });
  }

  [Fact]
  public async Task Jwt_Is_Rejected_When_Jwt_Validation_Is_Off()
  {
    // A token this proxy would have accepted when the JWT scheme was registered: right issuer, right
    // audience, unexpired. With the scheme gone it establishes no identity, so the gated prefix answers
    // 401. That is the point of the split - the redirector is the only layer that validates a client
    // token, because it is the only one that also asks Space whether the token is still live (MRI-4847).
    await WithJwtValidationOff(async client =>
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken());

      var response = await client.GetAsync("/private/one.jar");

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  [Fact]
  public async Task Basic_Password_Jwt_Is_Rejected_When_Jwt_Validation_Is_Off()
  {
    // The same credential in the form a build tool sends it, the Basic password: nothing extracts a token
    // from it once the JWT scheme is unregistered, so the JWT cannot re-enter by the path Maven/Gradle
    // actually use.
    await WithJwtValidationOff(async client =>
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
        "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"user:{MintToken()}")));

      var response = await client.GetAsync("/private/one.jar");

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
      // Basic and only Basic, as on every other 401: the rejection looks the same whichever scheme
      // produced it, and never advertises Bearer (which an OCI client reads as a token endpoint).
      Assert.Equal("Basic", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
    });
  }

  // MRI-5563: a prefix with RedirectSignaturePublicKeys is owned by that key ring. Here /private-nuget/ is - a
  // gated prefix like /private/, on the same upstream - with the redirector's HMAC key and JWT validation on.

  [Fact]
  public async Task Jwt_Is_Rejected_On_A_Prefix_Owned_By_A_Prefix_Key()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, _) =>
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken());

      var response = await client.GetAsync("/private-nuget/one.jar");

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
      Assert.Equal("Basic", Assert.Single(response.Headers.WwwAuthenticate).Scheme);
    });
  }

  [Fact]
  public async Task Basic_Password_Jwt_Is_Rejected_On_A_Prefix_Owned_By_A_Prefix_Key()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, _) =>
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
        "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"user:{MintToken()}")));

      var response = await client.GetAsync("/PRIVATE-NUGET/one.jar");

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  [Fact]
  public async Task Jwt_Is_Still_Accepted_Off_The_Owned_Prefix()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, _) =>
    {
      client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", MintToken());

      var response = await client.GetAsync("/private/one.jar");

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    });
  }

  [Fact]
  public async Task Redirector_Signature_Is_Rejected_On_A_Prefix_Owned_By_A_Prefix_Key()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, host) =>
    {
      using var verifications = new RedirectSignaturePrefixKeyEndToEndTest.VerificationRecorder(host);

      var response = await client.GetAsync(Sign("/private-nuget/one.jar"));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
      Assert.Equal(["mismatch/none"], verifications.Recorded);
    });
  }

  [Fact]
  public async Task Redirector_Signature_Is_Still_Accepted_Off_The_Owned_Prefix()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, _) =>
    {
      var response = await client.GetAsync(Sign("/private/one.jar"));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    });
  }

  [Fact]
  public async Task Prefix_Key_Signature_Is_Accepted_On_Its_Owned_Prefix()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, host) =>
    {
      using var verifications = new RedirectSignaturePrefixKeyEndToEndTest.VerificationRecorder(host);

      var response = await client.GetAsync(SignEcdsa("/private-nuget/one.jar", mySigningPair));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal("artifact-body", await response.Content.ReadAsStringAsync());
      Assert.Equal(
        [$"prefix/{RedirectSignaturePublicKeyRing.Fingerprint(mySigningPair.ExportSubjectPublicKeyInfo())}"],
        verifications.Recorded);
    });
  }

  [Fact]
  public async Task Prefix_Key_Signature_Is_Rejected_Off_Its_Owned_Prefix()
  {
    await WithPrefixKeyOnPrivateNuget(async (client, _) =>
    {
      var response = await client.GetAsync(SignEcdsa("/private/one.jar", mySigningPair));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  private async Task WithPrefixKeyOnPrivateNuget(Func<HttpClient, IHost, Task> body)
  {
    using var host = BuildProxyHost(BuildConfig(privateNugetPublicKeys: PublicKeyOf(mySigningPair)));
    await host.StartAsync();
    try
    {
      using var client = host.GetTestServer().CreateClient();
      await body(client, host);
    }
    finally
    {
      await host.StopAsync();
    }
  }

  // The three states of a key rotation, exercised end to end. The wire format is unchanged in all of
  // them — nothing on the URL says which key was used.

  [Fact]
  public async Task Signature_From_Active_Key_Is_Served_During_Rotation()
  {
    // Mid-rotation ring: new key staged first, retiring key second.
    await WithSignatureKeyRing($"{RotatedSigningKey} {SigningKey}", async client =>
    {
      var response = await client.GetAsync(Sign("/private/one.jar", key: RotatedSigningKey));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    });
  }

  [Fact]
  public async Task Signature_From_Retiring_Key_Is_Served_During_Rotation()
  {
    // The point of the whole feature: redirector tasks that have not rolled over yet keep working, so
    // private artifacts do not 401 for the duration of the rotation.
    await WithSignatureKeyRing($"{RotatedSigningKey} {SigningKey}", async client =>
    {
      var response = await client.GetAsync(Sign("/private/one.jar", key: SigningKey));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal("artifact-body", await response.Content.ReadAsStringAsync());
    });
  }

  [Fact]
  public async Task Signature_From_Key_Dropped_From_The_Ring_Is_Unauthorized()
  {
    // Final rotation step: dropping the retiring key must actually revoke it, otherwise nothing rotated.
    await WithSignatureKeyRing(RotatedSigningKey, async client =>
    {
      var response = await client.GetAsync(Sign("/private/one.jar", key: SigningKey));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  // MRI-6068 stage 2: the same scheme verified with a public key, so no proxy holds the key that mints
  // signatures. Both kinds are accepted while the redirector moves from one to the other.

  [Fact]
  public async Task Ecdsa_Signature_Is_Served()
  {
    await WithPublicKeyRing(null, PublicKeyOf(mySigningPair), async client =>
    {
      var response = await client.GetAsync(SignEcdsa("/private/one.jar", mySigningPair));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal("artifact-body", await response.Content.ReadAsStringAsync());
    });
  }

  [Fact]
  public async Task Ecdsa_Signature_With_Existing_Query_Is_Served()
  {
    await WithPublicKeyRing(null, PublicKeyOf(mySigningPair), async client =>
    {
      var response = await client.GetAsync(
        SignEcdsa("/private/one.jar?classifier=sources&ext=jar", mySigningPair));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    });
  }

  [Fact]
  public async Task Both_Kinds_Verify_While_The_Signer_Moves()
  {
    await WithPublicKeyRing(SigningKey, PublicKeyOf(mySigningPair), async client =>
    {
      var hmac = await client.GetAsync(Sign("/private/one.jar"));
      var ecdsa = await client.GetAsync(SignEcdsa("/private/one.jar", mySigningPair));

      Assert.Equal(HttpStatusCode.OK, hmac.StatusCode);
      Assert.Equal(HttpStatusCode.OK, ecdsa.StatusCode);
    });
  }

  [Fact]
  public async Task Hmac_Signature_Is_Unauthorized_Once_Only_Public_Keys_Remain()
  {
    // The last rotation step: dropping Key must actually revoke it.
    await WithPublicKeyRing(null, PublicKeyOf(mySigningPair), async client =>
    {
      var response = await client.GetAsync(Sign("/private/one.jar"));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  [Fact]
  public async Task Ecdsa_Signature_From_Another_Key_Is_Unauthorized()
  {
    await WithPublicKeyRing(null, PublicKeyOf(mySigningPair), async client =>
    {
      var response = await client.GetAsync(SignEcdsa("/private/one.jar", myOtherPair));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  [Fact]
  public async Task Tampered_Path_Is_Unauthorized_With_An_Ecdsa_Signature()
  {
    await WithPublicKeyRing(null, PublicKeyOf(mySigningPair), async client =>
    {
      var signed = SignEcdsa("/private/one.jar", mySigningPair).Replace("one.jar", "two.jar");

      var response = await client.GetAsync(signed);

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  [Fact]
  public async Task Ecdsa_Signature_From_A_Retiring_Key_Is_Served_During_Rotation()
  {
    var ring = $"{PublicKeyOf(myOtherPair)} {PublicKeyOf(mySigningPair)}";
    await WithPublicKeyRing(null, ring, async client =>
    {
      var response = await client.GetAsync(SignEcdsa("/private/one.jar", mySigningPair));

      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    });
  }

  [Fact]
  public async Task Expired_Ecdsa_Signature_Of_Ours_Is_Sent_Back_To_The_Redirector()
  {
    await WithPublicKeyRing(null, PublicKeyOf(mySigningPair), async client =>
    {
      var response = await client.GetAsync(
        SignEcdsa("/private/one.jar", mySigningPair, DateTimeOffset.UtcNow.AddMinutes(-5)));

      Assert.Equal(HttpStatusCode.TemporaryRedirect, response.StatusCode);
      Assert.Equal("https://cache-redirector.example.test/private/one.jar",
        response.Headers.Location?.ToString());
    });
  }

  [Fact]
  public async Task Tampered_Path_Is_Unauthorized_With_A_Multi_Key_Ring()
  {
    // A larger ring must not become a way in: a forgery has to fail against every key, not just the active one.
    await WithSignatureKeyRing($"{RotatedSigningKey} {SigningKey}", async client =>
    {
      var signed = Sign("/private/one.jar", key: SigningKey);

      var response = await client.GetAsync(signed.Replace("/private/one.jar", "/private/evil.jar"));

      Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    });
  }

  // A second host with the given (possibly multi-key) value, since the ring is parsed once at startup.
  private async Task WithSignatureKeyRing(string keyRing, Func<HttpClient, Task> assertions)
  {
    using var host = BuildProxyHost(BuildConfig(signatureKey: keyRing));
    await host.StartAsync();
    try
    {
      using var client = host.GetTestServer().CreateClient();
      await assertions(client);
    }
    finally
    {
      await host.StopAsync();
    }
  }

  // A second host with inbound JWT validation off and the signature ring intact - the deployed shape.
  private async Task WithJwtValidationOff(Func<HttpClient, Task> assertions)
  {
    using var host = BuildProxyHost(BuildConfig(withJwt: false));
    await host.StartAsync();
    try
    {
      using var client = host.GetTestServer().CreateClient();
      await assertions(client);
    }
    finally
    {
      await host.StopAsync();
    }
  }

  // Faithful C# port of the redirector's auth.lua signing: sig = base64url(HMAC-SHA256(key,
  // path_and_query + "\n" + exp)), URL-safe base64 without padding, cr_exp/cr_sig appended last.
  // With edgeKey, cr_esig follows them: base64url(HMAC-SHA256(edgeKey, path_and_query + "\n" + exp
  // + "\n" + cr_sig)).
  private static string Sign(string pathAndQuery, string key = SigningKey, DateTimeOffset? expiry = null,
    string? edgeKey = null)
  {
    var exp = (expiry ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds();
    var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes($"{pathAndQuery}\n{exp}"));
    var sig = Base64UrlEncoder.Encode(mac);
    var separator = pathAndQuery.Contains('?') ? '&' : '?';
    var signed = $"{pathAndQuery}{separator}cr_exp={exp}&cr_sig={sig}";
    if (edgeKey == null)
      return signed;

    var edgeMac = HMACSHA256.HashData(
      Encoding.UTF8.GetBytes(edgeKey), Encoding.UTF8.GetBytes($"{pathAndQuery}\n{exp}\n{sig}"));
    return $"{signed}&cr_esig={Base64UrlEncoder.Encode(edgeMac)}";
  }

  // The redirector's ECDSA signing (MRI-6068 stage 2): raw r||s, base64url, over the same payload.
  private static string SignEcdsa(string pathAndQuery, ECDsa pair, DateTimeOffset? expiry = null)
  {
    var exp = (expiry ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds();
    var signature = pair.SignData(Encoding.UTF8.GetBytes($"{pathAndQuery}\n{exp}"),
      HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    var separator = pathAndQuery.Contains('?') ? '&' : '?';
    return $"{pathAndQuery}{separator}cr_exp={exp}&cr_sig={Base64UrlEncoder.Encode(signature)}";
  }

  // What the deployment configures: base64 of the SubjectPublicKeyInfo DER.
  private static string PublicKeyOf(ECDsa pair) => Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo());

  private async Task WithPublicKeyRing(string? hmacRing, string publicRing, Func<HttpClient, Task> body)
  {
    using var host = BuildProxyHost(BuildConfig(signatureKey: hmacRing, publicKeys: publicRing));
    await host.StartAsync();
    try
    {
      using var client = host.GetTestServer().CreateClient();
      await body(client);
    }
    finally
    {
      await host.StopAsync();
    }
  }

  private string MintToken()
  {
    var key = new RsaSecurityKey(myRsa) { KeyId = Kid };
    var token = new System.IdentityModel.Tokens.Jwt.JwtSecurityToken(
      issuer: Issuer, audience: Audience, claims: null, notBefore: null,
      expires: DateTime.UtcNow.AddMinutes(5),
      signingCredentials: new SigningCredentials(key, SecurityAlgorithms.RsaSha256));
    return new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().WriteToken(token);
  }

  private static string JwksJson(RSA rsa)
  {
    var p = rsa.ExportParameters(includePrivateParameters: false);
    return JsonSerializer.Serialize(new
    {
      keys = new[]
      {
        new { kty = "RSA", use = "sig", kid = Kid, alg = "RS256", n = Base64UrlEncoder.Encode(p.Modulus), e = Base64UrlEncoder.Encode(p.Exponent) },
      },
    });
  }

  public async Task InitializeAsync()
  {
    myTempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(myTempDirectory);

    await myAuthServer.StartAsync();
    await myUpstreamServer.StartAsync();

    myProxyHost = BuildProxyHost(BuildConfig());
    await myProxyHost.StartAsync();
  }

  private CachingProxyConfig BuildConfig(
    bool withSignature = true, string? signatureKey = SigningKey, string? publicKeys = null,
    bool withJwt = true,
    string? publicUrl = ConfiguredPublicUrl,
    string? privateNugetPublicKeys = null)
  {
    var upstreamUrl = UrlOf(myUpstreamServer);
    return new CachingProxyConfig
    {
      LocalCachePath = myTempDirectory,
      MinimumFreeDiskSpaceMb = 2,
      // A second gated prefix whose every path is redirected rather than proxied, so a signed request
      // can be pointed at the one branch that forwards a query string of its own.
      Prefixes =
      [
        $"/private={upstreamUrl}secure",
        // A template inside the same scope: every repository under it is fetched with that credential.
        $"/private-t/{{repo}}={upstreamUrl}secure/{{repo}}",
        new CachingProxyPrefix($"/private-redirect={upstreamUrl}secure", Profile: "redirect-all"),
        // A prefix with its own keys must say IsPrivate explicitly; the matched UpstreamAuth alone is not enough.
        new CachingProxyPrefix($"/private-nuget={upstreamUrl}secure", Profile: "rewrite",
          IsPrivate: privateNugetPublicKeys != null ? true : null,
          RedirectSignaturePublicKeys: privateNugetPublicKeys),
        $"/public={upstreamUrl}open",
      ],
      PublicUrl = publicUrl,
      CachingProfiles =
      {
        ["redirect-all"] = new() { Rules = [new CachingRule { Pattern = ".", Redirect = true }] },
        ["rewrite"] = new() { Rules = [new CachingRule { Pattern = "/v3/registration", RewriteUrls = true }] },
      },
      UpstreamAuth =
      {
        ["test"] = new UpstreamAuth
        {
          UrlPrefixes = [new Uri(upstreamUrl, "secure/").GetHostPortPath()],
          TokenEndpoint = new Uri(UrlOf(myAuthServer), "token"),
          ClientId = "svc-proxy",
          ClientSecret = "s3cr3t",
        },
      },
      InboundAuth = new CachingProxyConfig.InboundAuthConfig
      {
        // All three unset in the deployed configuration, which leaves the client JWT to the redirector.
        Issuer = withJwt ? Issuer : null,
        Audiences = withJwt ? new[] { Audience } : null,
        JwksUrl = withJwt ? new Uri(UrlOf(myAuthServer), "jwks.json") : null,
        RedirectSignature = withSignature
          ? new CachingProxyConfig.RedirectSignatureConfig
          {
            Key = signatureKey, PublicKeys = publicKeys,
          }
          : null,
      },
    };
  }

  private static IHost BuildProxyHost(CachingProxyConfig config) =>
    new HostBuilder()
      .ConfigureWebHost(webHostBuilder => webHostBuilder
        .UseTestServer()
        .ConfigureAppConfiguration(cfg =>
          cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config))))
        .ConfigureOurServices()
        .ConfigureServices(services => services.AddSingleton(config))
        .Configure((context, builder) => builder.ConfigureOurApp(context.Configuration)))
      .Build();

  public async Task DisposeAsync()
  {
    if (myProxyHost != null) await myProxyHost.StopAsync();
    myProxyHost?.Dispose();
    await myUpstreamServer.StopAsync();
    await myAuthServer.StopAsync();
    myRsa.Dispose();
    try { Directory.Delete(myTempDirectory, recursive: true); } catch { /* best effort */ }
  }

  private static WebApplication BuildKestrel(Action<IRouteBuilder> configure)
  {
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
    var app = builder.Build();
    app.UseRouter(configure);
    return app;
  }

  private static Uri UrlOf(WebApplication app) =>
    new(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
}
