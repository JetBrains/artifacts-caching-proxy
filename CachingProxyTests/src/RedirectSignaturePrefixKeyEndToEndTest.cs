using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

/// <summary>
/// MRI-5563: a TeamCity buildserver proxy signs its redirects with a key pair configured on the routed
/// <c>/teamcity-artifacts/</c> prefix. Every request here carries a <em>valid</em> signature by that key -
/// what a leak of it would let anyone mint - so routing and the upstream containment checks keep other
/// gated prefixes shut, however the path is spelled.
/// <para>Runs on real Kestrel with raw request lines, as <see cref="NestedPublicPrefixTraversalTest"/> does:
/// TestServer skips Kestrel's decoding and dot-segment removal, and HttpClient would normalize the target.</para>
/// </summary>
public class RedirectSignaturePrefixKeyEndToEndTest : IAsyncLifetime
{
  private const string TeamCityArtifactBody = "teamcity-artifact";
  private const string PrivateMarker = "PRIVATE";

  private readonly ECDsa myRedirectorPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
  private readonly ECDsa myBuildserverPair = ECDsa.Create(ECCurve.NamedCurves.nistP256);

  private readonly WebApplication myUpstreamServer;
  private readonly ConcurrentQueue<string> myUpstreamTargets = new();
  private readonly TaskCompletionSource myReleaseSlowBodies = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private string myTempDirectory = "";
  private IHost? myProxyHost;

  public RedirectSignaturePrefixKeyEndToEndTest()
  {
    myUpstreamServer = BuildKestrel(router => router.MapGet("{*path}", async (req, res, _) =>
    {
      var target = req.HttpContext.Features.Get<IHttpRequestFeature>()!.RawTarget;
      myUpstreamTargets.Enqueue(target);
      if (target.Contains("slow", StringComparison.Ordinal))
      {
        res.ContentLength = TeamCityArtifactBody.Length;
        await res.Body.FlushAsync();
        await myReleaseSlowBodies.Task;
        await res.WriteAsync(TeamCityArtifactBody);
        return;
      }
      // Everything outside the TeamCity artifacts stands for another private prefix.
      await res.WriteSizedAsync(target.StartsWith("/tc/", StringComparison.Ordinal) ? TeamCityArtifactBody : PrivateMarker);
    }));
  }

  [Fact]
  public async Task Prefix_Key_Signature_Is_Served_Under_Its_Prefix()
  {
    using var verifications = new VerificationRecorder(myProxyHost!);

    var (status, body, _) = await GetAsync(SignEcdsa("/teamcity-artifacts/a/b.zip", myBuildserverPair));

    Assert.Equal(200, status);
    Assert.Equal(TeamCityArtifactBody, body);
    Assert.Equal([$"prefix/{FingerprintOf(myBuildserverPair)}"], verifications.Recorded);
  }

  [Theory]
  [InlineData("/Checked.%28263.0.20261223.142425%29.zip", "/Checked.(263.0.20261223.142425).zip")]
  [InlineData("/Checked.(263.0.20261223.142425).zip", "/Checked.(263.0.20261223.142425).zip")]
  [InlineData("/UploadingAndSigning$Layout.jar", "/UploadingAndSigning$Layout.jar")]
  [InlineData("/UploadingAndSigning%24Layout.jar", "/UploadingAndSigning$Layout.jar")]
  public async Task TeamCity_Artifact_Names_With_Parentheses_Or_A_Dollar_Are_Served(string name, string upstreamName)
  {
    var (status, body, _) = await GetAsync(SignEcdsa("/teamcity-artifacts/a" + name, myBuildserverPair));

    Assert.Equal(200, status);
    Assert.Equal(TeamCityArtifactBody, body);
    Assert.EndsWith("/a" + upstreamName, Uri.UnescapeDataString(Assert.Single(myUpstreamTargets)));
  }

  [Fact]
  public async Task A_Get_Queued_Behind_A_Fill_Is_Sent_Back_To_Its_Own_Signed_Url()
  {
    var target = SignEcdsa("/teamcity-artifacts/a/slow.%28263.0%29.zip", myBuildserverPair);
    var first = GetAsync(target);
    await WaitForUpstreamRequestsAsync(1);

    var (status, _, location) = await GetAsync(target);
    Assert.Equal(307, status);
    Assert.Equal(target, location);

    myReleaseSlowBodies.SetResult();
    Assert.Equal((200, TeamCityArtifactBody, null), await first);
    Assert.Equal((200, TeamCityArtifactBody, null), await GetAsync(location!));
    Assert.Single(myUpstreamTargets);
  }

  [Fact]
  public async Task A_Get_Whose_Signature_Runs_Out_Fetches_Its_Own_Copy_Instead()
  {
    var first = GetAsync(SignEcdsa("/teamcity-artifacts/a/slow.zip", myBuildserverPair));
    await WaitForUpstreamRequestsAsync(1);

    var second = GetAsync(SignEcdsa("/teamcity-artifacts/a/slow.zip", myBuildserverPair, DateTimeOffset.UtcNow.AddMinutes(3)));
    await WaitForUpstreamRequestsAsync(2);

    myReleaseSlowBodies.SetResult();
    Assert.Equal((200, TeamCityArtifactBody, null), await first);
    Assert.Equal((200, TeamCityArtifactBody, null), await second);
  }

  private async Task WaitForUpstreamRequestsAsync(int count)
  {
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
    while (myUpstreamTargets.Count < count)
      await Task.Delay(20, timeout.Token);
  }

  [Fact]
  public async Task Prefix_Key_Signature_With_A_Query_Is_Served()
  {
    var (status, _, _) = await GetAsync(SignEcdsa("/teamcity-artifacts/a/b.zip?build=1", myBuildserverPair));

    Assert.Equal(200, status);
  }

  [Fact]
  public async Task Prefix_Key_Signature_Outside_Its_Prefix_Is_Unauthorized()
  {
    using var verifications = new VerificationRecorder(myProxyHost!);

    var (status, _, _) = await GetAsync(SignEcdsa("/private/x.jar", myBuildserverPair));

    Assert.Equal(401, status);
    Assert.Equal(["mismatch/none"], verifications.Recorded);
    Assert.DoesNotContain(myUpstreamTargets, target => target.StartsWith("/secure/", StringComparison.Ordinal));
  }

  [Fact]
  public async Task Prefix_Key_Signature_Never_Reaches_Another_Prefix_Whatever_The_Spelling()
  {
    string[] escapes =
    [
      "/private/x.jar",
      "/teamcity-artifacts-private/x.jar",
      "/TEAMCITY-ARTIFACTS/x.jar",
      "/teamcity-artifacts/../private/x.jar",
      "/teamcity-artifacts/./../private/x.jar",
      "/teamcity-artifacts/a/../../private/x.jar",
      "/teamcity-artifacts/%2e%2e/private/x.jar",
      "/teamcity-artifacts/%2E%2E/private/x.jar",
      "/teamcity-artifacts/.%2e/private/x.jar",
      "/teamcity-artifacts/%2E%2E%2Fprivate/x.jar",
      "/teamcity-artifacts/..%2fprivate/x.jar",
      "/teamcity-artifacts/%252e%252e/private/x.jar",
      "/teamcity-artifacts/%252e%252e%252fprivate/x.jar",
      "/teamcity-artifacts/..\\private/x.jar",
      "/teamcity-artifacts/..%5cprivate/x.jar",
      "/teamcity-artifacts/..%5Cprivate/x.jar",
      "/teamcity-artifacts//../private/x.jar",
      "/teamcity-artifacts/..",
      "/teamcity-artifacts/%2e%2e",
      "/teamcity-artifacts%2Fx.jar",
      "/teamcity-artifacts%2f..%2fprivate/x.jar",
      "//teamcity-artifacts/x.jar",
      "/teamcity-artifacts//x.jar",
      "/teamcity-artifacts/./x.jar",
      "/teamcity-artifacts",
    ];

    foreach (var target in escapes)
      await GetAsync(SignEcdsa(target, myBuildserverPair));

    Assert.DoesNotContain(myUpstreamTargets, target => target.StartsWith("/secure/", StringComparison.Ordinal));
  }

  [Theory]
  [InlineData("/private/x.jar")]
  [InlineData("/teamcity-artifacts-private/x.jar")]
  public async Task Redirector_Signature_Is_Still_Served_Outside_The_Prefix_Key_Prefix(string path)
  {
    using var verifications = new VerificationRecorder(myProxyHost!);

    var (status, body, _) = await GetAsync(SignEcdsa(path, myRedirectorPair), allowPrivate: true);

    Assert.Equal(200, status);
    Assert.Equal(PrivateMarker, body);
    Assert.Equal([$"active/{FingerprintOf(myRedirectorPair)}"], verifications.Recorded);
  }

  [Fact]
  public async Task Redirector_Signature_Is_Unauthorized_On_The_Prefix_Key_Prefix()
  {
    // The prefix is owned by its prefix key: TeamCity decides who reads its artifacts, not the redirector,
    // which signs for any jetbrains.team JWT.
    using var verifications = new VerificationRecorder(myProxyHost!);

    var (status, _, _) = await GetAsync(SignEcdsa("/teamcity-artifacts/a/b.zip", myRedirectorPair));

    Assert.Equal(401, status);
    Assert.Equal(["mismatch/none"], verifications.Recorded);
    Assert.Empty(myUpstreamTargets);
  }

  [Fact]
  public async Task Redirector_Signature_Never_Reaches_The_Prefix_Key_Prefix_Whatever_The_Spelling()
  {
    string[] spellings =
    [
      "/teamcity-artifacts/a/b.zip",
      "/teamcity-artifacts/a/b.zip?build=1",
      "/TEAMCITY-ARTIFACTS/a/b.zip",
      "/Teamcity-Artifacts/a/b.zip",
      "/teamcity-artifacts",
      "/teamcity-artifacts/",
      "//teamcity-artifacts/a/b.zip",
      "/teamcity-artifacts//a/b.zip",
      "/teamcity-artifacts/./a/b.zip",
      "/private/../teamcity-artifacts/a/b.zip",
      "/private/%2e%2e/teamcity-artifacts/a/b.zip",
      "/private/..%2fteamcity-artifacts/a/b.zip",
      "/private/%252e%252e%252fteamcity-artifacts/a/b.zip",
      "/private/..\\teamcity-artifacts/a/b.zip",
      "/%74eamcity-artifacts/a/b.zip",
      "/teamcity%2Dartifacts/a/b.zip",
    ];

    var leaks = new List<string>();
    foreach (var target in spellings)
    {
      var (status, body, _) = await GetAsync(SignEcdsa(target, myRedirectorPair), allowPrivate: true);
      if (status is >= 200 and < 300 && body == TeamCityArtifactBody)
        leaks.Add($"{target} -> {status}");
    }

    Assert.Empty(leaks);
    Assert.DoesNotContain(myUpstreamTargets, target => target.StartsWith("/tc/", StringComparison.Ordinal));
  }

  [Fact]
  public async Task Expired_Prefix_Key_Signature_Is_Unauthorized_Rather_Than_Sent_To_The_Redirector()
  {
    // The redirector does not sign /teamcity-artifacts/: a 307 there would only trade this 401 for its own.
    var (status, _, location) = await GetAsync(
      SignEcdsa("/teamcity-artifacts/a/b.zip", myBuildserverPair, DateTimeOffset.UtcNow.AddMinutes(-5)));

    Assert.Equal(401, status);
    Assert.Null(location);
  }

  [Fact]
  public async Task Expired_Redirector_Signature_On_The_Prefix_Key_Prefix_Is_Not_Renewed()
  {
    // The redirector's signature is not honoured there in the first place, so nor is renewing it.
    var (status, _, location) = await GetAsync(
      SignEcdsa("/teamcity-artifacts/a/b.zip", myRedirectorPair, DateTimeOffset.UtcNow.AddMinutes(-5)));

    Assert.Equal(401, status);
    Assert.Null(location);
  }

  [Fact]
  public async Task Expired_Redirector_Signature_Is_Still_Sent_Back_To_The_Redirector()
  {
    // Control for the tests above: same host, the renewal still works for the redirector's key elsewhere.
    var (status, _, location) = await GetAsync(
      SignEcdsa("/private/x.jar", myRedirectorPair, DateTimeOffset.UtcNow.AddMinutes(-5)));

    Assert.Equal(307, status);
    Assert.Equal("https://cache-redirector.example.test/private/x.jar", location);
  }


  [Fact]
  public async Task Signature_By_An_Unknown_Key_Is_Unauthorized()
  {
    using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    var (status, _, _) = await GetAsync(SignEcdsa("/teamcity-artifacts/a/b.zip", other));

    Assert.Equal(401, status);
  }

  // The redirector's ECDSA signing, as the buildserver proxies reproduce it: raw r||s, base64url, over the
  // request target and the expiry.
  private static string SignEcdsa(string pathAndQuery, ECDsa pair, DateTimeOffset? expiry = null)
  {
    var exp = (expiry ?? DateTimeOffset.UtcNow.AddMinutes(5)).ToUnixTimeSeconds();
    var signature = pair.SignData(Encoding.UTF8.GetBytes($"{pathAndQuery}\n{exp}"),
      HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    var separator = pathAndQuery.Contains('?') ? '&' : '?';
    return $"{pathAndQuery}{separator}cr_exp={exp}&cr_sig={Base64UrlEncoder.Encode(signature)}";
  }

  private static string PublicKeyOf(ECDsa pair) => Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo());

  private static string FingerprintOf(ECDsa pair) =>
    RedirectSignaturePublicKeyRing.Fingerprint(pair.ExportSubjectPublicKeyInfo());

  /// <summary>
  /// Sends <paramref name="target"/> byte for byte. The body must never be another prefix's, unless
  /// <paramref name="allowPrivate"/>: the redirector's key may read them.
  /// </summary>
  private async Task<(int Status, string Body, string? Location)> GetAsync(string target, bool allowPrivate = false)
  {
    var address = UrlOf(myProxyHost!.Services);
    using var client = new TcpClient();
    await client.ConnectAsync(address.Host, address.Port);
    await using var stream = client.GetStream();
    var request = $"GET {target} HTTP/1.1\r\nHost: {address.Authority}\r\nConnection: close\r\n\r\n";
    await stream.WriteAsync(Encoding.Latin1.GetBytes(request));
    using var reader = new StreamReader(stream, Encoding.Latin1);
    var response = await reader.ReadToEndAsync();
    var status = int.Parse(response.Split(' ', 3)[1]);
    var headEnd = response.IndexOf("\r\n\r\n", StringComparison.Ordinal);
    var body = response[(headEnd + 4)..];
    var location = response[..headEnd].Split("\r\n")
      .FirstOrDefault(line => line.StartsWith("Location:", StringComparison.OrdinalIgnoreCase))?[9..].Trim();
    if (!allowPrivate)
      Assert.DoesNotContain(PrivateMarker, body);
    return (status, body, location);
  }

  // caching_redirect_signature_verifications as "key_role/key_fingerprint", in order, from this host only.
  internal sealed class VerificationRecorder : IDisposable
  {
    private readonly MeterListener myListener = new();
    private readonly ConcurrentQueue<string> myRecorded = new();

    public VerificationRecorder(IHost host)
    {
      var meter = host.Services.GetRequiredService<CachingProxyMetrics>().Meter;
      myListener.InstrumentPublished = (instrument, listener) =>
      {
        if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == "caching_redirect_signature_verifications")
          listener.EnableMeasurementEvents(instrument);
      };
      myListener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
      {
        string? role = null, fingerprint = null;
        foreach (var tag in tags)
        {
          if (tag.Key == "key_role") role = tag.Value as string;
          if (tag.Key == "key_fingerprint") fingerprint = tag.Value as string;
        }
        myRecorded.Enqueue($"{role}/{fingerprint}");
      });
      myListener.Start();
    }

    public string[] Recorded => [.. myRecorded];

    public void Dispose() => myListener.Dispose();
  }

  public async Task InitializeAsync()
  {
    myTempDirectory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(myTempDirectory);
    await myUpstreamServer.StartAsync();

    var upstreamUrl = UrlOf(myUpstreamServer.Services);
    var config = new CachingProxyConfig
    {
      LocalCachePath = myTempDirectory,
      MinimumFreeDiskSpaceMb = 2,
      RequestTimeoutSec = 1,
      Prefixes =
      [
        new CachingProxyPrefix($"/teamcity-artifacts={upstreamUrl}tc", IsPrivate: true,
          RedirectSignaturePublicKeys: PublicKeyOf(myBuildserverPair),
          SelfRedirectWhileSignatureLasts: TimeSpan.FromSeconds(200)),
        // Shares the prefix-key prefix's leading characters, not its segment.
        new CachingProxyPrefix($"/teamcity-artifacts-private={upstreamUrl}tcp", IsPrivate: true),
        new CachingProxyPrefix($"/private={upstreamUrl}secure", IsPrivate: true),
      ],
      PublicUrl = "https://cache-redirector.example.test/",
      InboundAuth = new CachingProxyConfig.InboundAuthConfig
      {
        RedirectSignature = new CachingProxyConfig.RedirectSignatureConfig
        {
          PublicKeys = PublicKeyOf(myRedirectorPair),
        },
      },
    };

    myProxyHost = new HostBuilder()
      .ConfigureWebHost(webHostBuilder => webHostBuilder
        .UseKestrel(options => options.Listen(IPAddress.Loopback, 0))
        .ConfigureAppConfiguration(cfg =>
          cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config))))
        .ConfigureOurServices()
        .ConfigureServices(services => services.AddSingleton(config))
        .Configure((context, builder) => builder.ConfigureOurApp(context.Configuration)))
      .Build();
    await myProxyHost.StartAsync();
  }

  public async Task DisposeAsync()
  {
    if (myProxyHost != null) await myProxyHost.StopAsync();
    myProxyHost?.Dispose();
    await myUpstreamServer.StopAsync();
    myRedirectorPair.Dispose();
    myBuildserverPair.Dispose();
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

  private static Uri UrlOf(IServiceProvider services) =>
    new(services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
}
