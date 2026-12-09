using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Duende.AccessTokenManagement;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

// MRI-6098: with Redis configured, Duende's client-credentials tokens stay in memory. Every other upstream token
// already does; on the shared cache this one reached Redis (L2) in the clear.
public class ClientCredentialsTokenCacheTest
{
  [Fact]
  public async Task A_Client_Credentials_Token_Never_Reaches_L2()
  {
    var l2 = new RecordingDistributedCache();
    using var host = await Start(l2);

    var tokens = host.Services.GetRequiredKeyedService<HybridCache>(ServiceProviderKeys.ClientCredentialsTokenCache);
    var token = await tokens.GetOrCreateAsync("space-token", static _ => ValueTask.FromResult("an-access-token"));

    Assert.Equal("an-access-token", token);
    Assert.Empty(l2.Writes);
    // Read back from memory: the cache is a real one, not a pass-through.
    Assert.Equal("an-access-token",
      await tokens.GetOrCreateAsync("space-token", static _ => ValueTask.FromResult("minted-again")));
  }

  [Fact]
  public async Task The_Shared_Cache_Still_Reaches_L2()
  {
    // The control for the test above: the recording L2 is the one the proxy writes to, so its silence there
    // is the token cache's doing.
    var l2 = new RecordingDistributedCache();
    using var host = await Start(l2);

    await host.Services.GetRequiredService<HybridCache>()
      .GetOrCreateAsync("a-response", static _ => ValueTask.FromResult("a-body"));

    Assert.NotEmpty(l2.Writes);
  }

  [Fact]
  public async Task Duende_Caches_The_Space_Token_In_Memory_Only()
  {
    // The whole path: the proxy's own wiring asks Duende for the token, as an upstream request would. One
    // call to the token endpoint for two headers shows Duende cached it, and an empty L2 shows where.
    var calls = 0;
    var builder = WebApplication.CreateBuilder();
    builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
    await using var tokenServer = builder.Build();
    tokenServer.UseRouter(router => router.MapPost("token", (_, res, _) =>
    {
      Interlocked.Increment(ref calls);
      res.ContentType = "application/json";
      return res.WriteAsync(JsonSerializer.Serialize(new { access_token = "space-access-token", token_type = "Bearer", expires_in = 3600 }));
    }));
    await tokenServer.StartAsync();
    var tokenEndpoint = new Uri(new Uri(tokenServer.Services.GetRequiredService<IServer>()
      .Features.Get<IServerAddressesFeature>()!.Addresses.Single()), "token");

    var auth = new UpstreamAuth
    {
      UrlPrefixes = ["upstream.example.com/"],
      ClientId = "space-client",
      ClientSecret = "space-secret",
      TokenEndpoint = tokenEndpoint,
    };
    var l2 = new RecordingDistributedCache();
    using var host = await Start(l2, auth);
    var provider = host.Services.GetRequiredService<IUpstreamAuthorizationProvider>();

    Assert.NotNull(await provider.GetAuthorizationHeaderAsync(auth, CancellationToken.None));
    Assert.NotNull(await provider.GetAuthorizationHeaderAsync(auth, CancellationToken.None));

    Assert.Equal(1, calls);
    Assert.Empty(l2.Writes);
  }

  // Redis is configured, so the proxy wires its L2, and the recording cache stands in for it. Nothing here
  // connects: the multiplexer resolves lazily, and nothing that needs it is used.
  private static async Task<IHost> Start(RecordingDistributedCache l2, UpstreamAuth? client = null)
  {
    var directory = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName());
    Directory.CreateDirectory(directory);
    var config = new CachingProxyConfig
    {
      LocalCachePath = directory,
      Redis = new CachingProxyConfig.RedisConfig { ConnectionString = "localhost:1" },
      UpstreamAuth = client == null ? [] : new Dictionary<string, UpstreamAuth> { ["space"] = client },
    };
    return await new HostBuilder()
      .ConfigureWebHost(webHost => webHost
        .UseTestServer()
        .ConfigureAppConfiguration(cfg => cfg.AddJsonStream(new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(config))))
        .ConfigureOurServices()
        .ConfigureServices(services => services.AddSingleton(config).AddSingleton<IDistributedCache>(l2))
        .Configure((context, app) => app.ConfigureOurApp(context.Configuration)))
      .StartAsync();
  }

  private sealed class RecordingDistributedCache : IDistributedCache
  {
    private readonly MemoryDistributedCache myInner = new(Options.Create(new MemoryDistributedCacheOptions()));
    public ConcurrentQueue<string> Writes { get; } = new();

    public byte[]? Get(string key) => myInner.Get(key);
    public Task<byte[]?> GetAsync(string key, CancellationToken token = default) => myInner.GetAsync(key, token);
    public void Refresh(string key) => myInner.Refresh(key);
    public Task RefreshAsync(string key, CancellationToken token = default) => myInner.RefreshAsync(key, token);
    public void Remove(string key) => myInner.Remove(key);
    public Task RemoveAsync(string key, CancellationToken token = default) => myInner.RemoveAsync(key, token);

    public void Set(string key, byte[] value, DistributedCacheEntryOptions options)
    {
      Writes.Enqueue(key);
      myInner.Set(key, value, options);
    }

    public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default)
    {
      Writes.Enqueue(key);
      return myInner.SetAsync(key, value, options, token);
    }
  }
}
