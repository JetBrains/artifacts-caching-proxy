using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using JetBrains.CachingProxy;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

public class RedirectSignaturePrefixKeysTest
{
  private static CachingProxyConfig Config(string? keys, bool isPrivate = true) => new()
  {
    Prefixes =
    [
      new CachingProxyPrefix("/teamcity-artifacts=artifacts.example.com", IsPrivate: isPrivate,
        RedirectSignaturePublicKeys: keys),
    ],
  };

  [Fact]
  public void Invalid_Key_Fails_Startup_With_Prefix_Setting_Name()
  {
    var error = Assert.Throws<ArgumentException>(() => new RemoteServers(Config("not-base64"),
      NullLogger<RemoteServers>.Instance));

    Assert.Contains("Prefixes[0].RedirectSignaturePublicKeys", error.Message);
    Assert.Contains("not base64", error.Message);
  }

  [Fact]
  public void Keys_On_Ungated_Prefix_Fail_Startup()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var publicKey = Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo());

    var error = Assert.Throws<ArgumentException>(() => new RemoteServers(Config(publicKey, isPrivate: false),
      NullLogger<RemoteServers>.Instance));

    Assert.Contains("must set IsPrivate=true", error.Message);
  }

  [Fact]
  public void Keys_On_A_Prefix_Without_Explicit_IsPrivate_Fail_Startup()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var config = new CachingProxyConfig
    {
      Prefixes =
      [
        new CachingProxyPrefix("/teamcity-artifacts=artifacts.example.com",
          RedirectSignaturePublicKeys: Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo())),
      ],
    };

    var error = Assert.Throws<ArgumentException>(() => new RemoteServers(config, NullLogger<RemoteServers>.Instance));

    Assert.Contains("must set IsPrivate=true", error.Message);
  }

  [Fact]
  public void A_Prefix_Key_That_Is_Also_The_Redirectors_Fails_Startup()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var publicKey = Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo());
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
      ["Prefixes:0:Prefix"] = "/teamcity-artifacts=artifacts.example.com",
      ["Prefixes:0:IsPrivate"] = "true",
      ["Prefixes:0:RedirectSignaturePublicKeys"] = publicKey,
      ["InboundAuth:RedirectSignature:PublicKeys"] = publicKey,
    }).Build();

    var error = Assert.Throws<ArgumentException>(() =>
      new ServiceCollection().AddInboundAuth(configuration, new TestHostEnvironment()));

    Assert.Contains("Prefixes[0].RedirectSignaturePublicKeys", error.Message);
    Assert.Contains("also in InboundAuth.RedirectSignature.PublicKeys", error.Message);
  }

  private sealed class TestHostEnvironment : IHostEnvironment
  {
    public string ApplicationName { get; set; } = "artifacts-caching-proxy";
    public string EnvironmentName { get; set; } = Environments.Production;
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
  }

  [Fact]
  public void Keys_Are_Carried_By_Their_Routed_Endpoint()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var subjectPublicKeyInfo = pair.ExportSubjectPublicKeyInfo();
    var publicKey = Convert.ToBase64String(subjectPublicKeyInfo);

    var endpoint = Assert.Single(new RemoteServers(Config(publicKey), NullLogger<RemoteServers>.Instance).Endpoints);
    var server = endpoint.Metadata.GetMetadata<RemoteServers.RemoteServer>()!;

    Assert.Equal(RedirectSignaturePublicKeyRing.Fingerprint(subjectPublicKeyInfo),
      Assert.Single(server.RedirectSignaturePublicKeys!.Keys).Fingerprint);
  }

  [Fact]
  public void Keys_Bind_From_Environment_Variables()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var subjectPublicKeyInfo = pair.ExportSubjectPublicKeyInfo();
    var publicKey = Convert.ToBase64String(subjectPublicKeyInfo);
    var prefix = $"PREFIX_KEYS_TEST_{Guid.NewGuid():N}_";
    var values = new Dictionary<string, string>
    {
      [$"{prefix}Prefixes__0__Prefix"] = "/teamcity-artifacts=artifacts.example.com",
      [$"{prefix}Prefixes__0__IsPrivate"] = "true",
      [$"{prefix}Prefixes__0__RedirectSignaturePublicKeys"] = publicKey,
    };
    var originalValues = new Dictionary<string, string?>();
    foreach (var (name, value) in values)
    {
      originalValues[name] = Environment.GetEnvironmentVariable(name);
      Environment.SetEnvironmentVariable(name, value);
    }

    try
    {
      var config = new ConfigurationBuilder().AddEnvironmentVariables(prefix).Build().Get<CachingProxyConfig>()!;
      var endpoint = Assert.Single(new RemoteServers(config, NullLogger<RemoteServers>.Instance).Endpoints);
      var server = endpoint.Metadata.GetMetadata<RemoteServers.RemoteServer>()!;

      Assert.Equal(RedirectSignaturePublicKeyRing.Fingerprint(subjectPublicKeyInfo),
        Assert.Single(server.RedirectSignaturePublicKeys!.Keys).Fingerprint);
    }
    finally
    {
      foreach (var (name, value) in originalValues)
        Environment.SetEnvironmentVariable(name, value);
    }
  }
}