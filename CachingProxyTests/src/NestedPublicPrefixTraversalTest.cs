using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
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
using Xunit;

namespace JetBrains.CachingProxy.Tests;

/// <summary>
/// A public prefix nested in a private one over the same upstream, as cache-redirector serves the S3 copies of
/// Space files repos: <c>/files</c> is gated, <c>/files/ij/intellij-build-dependencies</c> is not. The proxy
/// signs every S3 request with a role that reads the whole bucket, so the upstream refuses nothing, and the
/// prefix boundary is the only thing that keeps an anonymous caller out of the private repos.
/// <para>Runs on real Kestrel with raw request lines: TestServer skips Kestrel's decoding and dot-segment
/// removal, and HttpClient would normalize the target before sending it.</para>
/// </summary>
public class NestedPublicPrefixTraversalTest : IAsyncLifetime
{
  private const string PublicBody = "public-artifact";
  private const string PrivateMarker = "PRIVATE";

  private const string SigningKey = "nested-prefix-traversal-test-hmac-key-32bytes";

  private readonly WebApplication myUpstreamServer;
  private readonly ConcurrentQueue<string> myUpstreamTargets = new();
  private string myTempDirectory = "";
  private IHost? myProxyHost;

  public NestedPublicPrefixTraversalTest()
  {
    myUpstreamServer = BuildKestrel(router => router.MapGet("{*path}", (req, res, _) =>
    {
      var target = req.HttpContext.Features.Get<IHttpRequestFeature>()!.RawTarget;
      myUpstreamTargets.Enqueue(target);
      // Everything outside the public repo stands for a private one: its body must never reach a client.
      return res.WriteSizedAsync(target.StartsWith("/ij/pub/", StringComparison.Ordinal) ? PublicBody : PrivateMarker);
    }));
  }

  [Fact]
  public async Task Anonymous_Request_Through_The_Public_Prefix_Never_Reaches_The_Private_Parent()
  {
    // Controls: the public prefix serves anonymously, the private one challenges.
    Assert.Equal((200, true), await GetAsync("/files/ij/pub/a.jar"));
    Assert.Equal(401, (await GetAsync("/files/ij/priv/a.jar")).Status);

    string[] escapes =
    [
      "/files/ij/pub/../priv/a.jar",
      "/files/ij/pub/./../priv/a.jar",
      "/files/ij/pub/a/../../priv/a.jar",
      "/files/ij/pub//../priv/a.jar",
      "/files/ij/pub/%2e%2e/priv/a.jar",
      "/files/ij/pub/%2E%2E/priv/a.jar",
      "/files/ij/pub/.%2e/priv/a.jar",
      "/files/ij/pub/%252e%252e/priv/a.jar",
      "/files/ij/pub/..%2fpriv/a.jar",
      "/files/ij/pub/%2e%2e%2fpriv%2fa.jar",
      "/files/ij/pub/%2e%2e%252fpriv/a.jar",
      "/files/ij/pub/..\\priv/a.jar",
      "/files/ij/pub/..%5cpriv/a.jar",
      "/files/ij/pub/%2e%2e%5cpriv%5ca.jar",
      "/files/ij/pub/%c0%ae%c0%ae/priv/a.jar",
      "/files/ij/pub/%u002e%u002e/priv/a.jar",
      "/files/ij/pub/;/../priv/a.jar",
      "/files/ij/pub/%00/../priv/a.jar",
      "/files/ij/pub/..",
      "/files/ij/pub/%2e%2e",
      "/files/ij/pub%2f..%2fpriv/a.jar",
      "/files/ij/pubx/a.jar",
      "/FILES/IJ/PUB/../priv/a.jar",
      "/files/ij/pub/?x=/../priv/a.jar",
      "/files/ij/pub/http:%2f%2fevil.example.com/a.jar",
      "/files/ij/pub///evil.example.com/a.jar",
      "/files/ij/pub/@evil.example.com/a.jar",
    ];

    var leaks = new List<string>();
    foreach (var target in escapes)
    {
      var (status, isPublic) = await GetAsync(target);
      if (status == 200 && !isPublic) leaks.Add($"{target} -> {status} with a private body");
    }

    Assert.Empty(leaks);
    var outside = myUpstreamTargets.Where(t => !t.StartsWith("/ij/pub/", StringComparison.Ordinal)).ToList();
    Assert.Empty(outside);
    // The positive control did reach the upstream, so an empty list above is not a dead upstream.
    Assert.Contains("/ij/pub/a.jar", myUpstreamTargets);
  }

  /// <summary>Sends <paramref name="target"/> byte for byte, with no credential. A body is public only if it is <see cref="PublicBody"/>.</summary>
  private async Task<(int Status, bool IsPublic)> GetAsync(string target)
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
    var body = response[(response.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..];
    Assert.DoesNotContain(PrivateMarker, body);
    return (status, body.Contains(PublicBody, StringComparison.Ordinal));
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
      Prefixes =
      [
        new CachingProxyPrefix($"/files={upstreamUrl}", IsPrivate: true),
        new CachingProxyPrefix($"/files/ij/pub={upstreamUrl}ij/pub", IsPrivate: false),
      ],
      // As deployed: the redirector checks the client's JWT and signs its redirect; the proxy checks only the signature.
      InboundAuth = new CachingProxyConfig.InboundAuthConfig
      {
        RedirectSignature = new CachingProxyConfig.RedirectSignatureConfig { Key = SigningKey },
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
