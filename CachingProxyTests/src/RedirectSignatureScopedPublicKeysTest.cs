using System;
using JetBrains.CachingProxy;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

// MRI-5563: parsing and validating ScopedPublicKeys, and the prefix check a scoped signature has to pass.
public class RedirectSignatureScopedPublicKeysTest
{
  // The same fixed P-256 keys as RedirectSignaturePublicKeyRingTest, fingerprints taken from openssl.
  private const string KeyA =
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEpzTSnFiVXCMtYRzXu+jZyxEmFBsBYbUNK6VQEk91++ibfM97gjSfNydEgWrgP+hPhKdiIVfUbqJAQRXS/1/E3A==";
  private const string KeyAFingerprint = "e1096d1d";
  private const string KeyB =
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE5Nb0HwrpcWhDfsvZKOQnU+snxjM3SS2Uj4mIfHfnkDTzHWcdVknRf+M4xUgVwEQIwjSIkiPDDGGdvT3gMJMTuw==";
  private const string KeyBFingerprint = "be08b95b";
  private const string P384Key =
    "MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAEIQGHBVd4xrAnA0mQz037O7I/IXKc6d9nSFR3JoMjD92s+UInJlE+SoUVhtLC9K+r1M5p24pkUfIoEtd3M/LAuzb9o6BIveQLxNbqkbfKM+u7Lmwbb1nHkwOQ2dvsBo1g";

  private static CachingProxyConfig.ScopedPublicKeyConfig Entry(string? key, params string[]? prefixes) =>
    new() { PublicKey = key, Prefixes = prefixes };

  private static RedirectSignatureScopedPublicKeys? Parse(params CachingProxyConfig.ScopedPublicKeyConfig?[] entries) =>
    RedirectSignatureScopedPublicKeys.Parse(entries, null);

  [Fact]
  public void Keys_And_Prefixes_Are_Kept_In_Configured_Order()
  {
    var keys = Parse(
      Entry(KeyB, "/teamcity-artifacts/", "/teamcity-other/"),
      Entry(KeyA, "/teamcity-artifacts/"))!;

    Assert.Equal(2, keys.Keys.Length);
    Assert.Equal(KeyBFingerprint, keys.Keys[0].Key.Fingerprint);
    Assert.Equal(["/teamcity-artifacts/", "/teamcity-other/"], keys.Keys[0].Prefixes);
    Assert.Equal(KeyAFingerprint, keys.Keys[1].Key.Fingerprint);
    Assert.Equal(
      $"{KeyBFingerprint} (/teamcity-artifacts/ /teamcity-other/), {KeyAFingerprint} (/teamcity-artifacts/)",
      keys.ToString());
  }

  [Fact]
  public void None_Configured_Is_Null()
  {
    Assert.Null(RedirectSignatureScopedPublicKeys.Parse(null, null));
    Assert.Null(RedirectSignatureScopedPublicKeys.Parse([], null));
  }

  [Theory]
  [InlineData(null, "exactly one key")]
  [InlineData("", "exactly one key")]
  [InlineData("   ", "exactly one key")]
  [InlineData(KeyA + " " + KeyB, "exactly one key")]
  [InlineData("not-base64!", "not base64")]
  [InlineData("AAAA", "not a SubjectPublicKeyInfo")]
  [InlineData(P384Key, "384-bit")]
  public void Missing_Or_Invalid_Key_Is_Rejected(string? key, string expected)
  {
    var thrown = Assert.Throws<ArgumentException>(() => Parse(Entry(key, "/teamcity-artifacts/")));

    Assert.Contains(expected, thrown.Message);
    Assert.Contains("ScopedPublicKeys[0].PublicKey", thrown.Message);
  }

  [Fact]
  public void Empty_Entry_Is_Rejected()
  {
    var thrown = Assert.Throws<ArgumentException>(() => Parse([null]));

    Assert.Contains("ScopedPublicKeys[0] is empty", thrown.Message);
  }

  [Fact]
  public void Key_Without_Prefixes_Is_Rejected()
  {
    Assert.Contains("at least one prefix",
      Assert.Throws<ArgumentException>(() => Parse(Entry(KeyA, null))).Message);
    Assert.Contains("at least one prefix",
      Assert.Throws<ArgumentException>(() => Parse(Entry(KeyA))).Message);
  }

  [Theory]
  [InlineData("", "start and end with '/'")]
  [InlineData("teamcity-artifacts/", "start and end with '/'")]
  [InlineData("/teamcity-artifacts", "start and end with '/'")]
  [InlineData("/", "covers every path")]
  [InlineData("/teamcity%2Dartifacts/", "contains '%'")]
  [InlineData("/teamcity\\artifacts/", "contains '%'")]
  [InlineData("/teamcity-artifacts?/", "contains '%'")]
  [InlineData("/teamcity artifacts/", "contains '%'")]
  [InlineData("//teamcity-artifacts/", "empty, '.' or '..' segment")]
  [InlineData("/teamcity-artifacts//", "empty, '.' or '..' segment")]
  [InlineData("/teamcity-artifacts/../", "empty, '.' or '..' segment")]
  [InlineData("/./teamcity-artifacts/", "empty, '.' or '..' segment")]
  public void Bad_Prefix_Is_Rejected(string prefix, string expected)
  {
    var thrown = Assert.Throws<ArgumentException>(() => Parse(Entry(KeyA, "/teamcity-artifacts/", prefix)));

    Assert.Contains(expected, thrown.Message);
    Assert.Contains("ScopedPublicKeys[0].Prefixes[1]", thrown.Message);
  }

  [Fact]
  public void Same_Key_Twice_Among_Scoped_Keys_Is_Rejected()
  {
    var thrown = Assert.Throws<ArgumentException>(() =>
      Parse(Entry(KeyA, "/teamcity-artifacts/"), Entry(KeyA, "/teamcity-other/")));

    Assert.Contains("more than once", thrown.Message);
    Assert.Contains(KeyAFingerprint, thrown.Message);
  }

  [Fact]
  public void Key_Both_In_PublicKeys_And_Scoped_Is_Rejected()
  {
    // Honoured everywhere through PublicKeys anyway, so the scope would be a promise the proxy does not keep.
    var thrown = Assert.Throws<ArgumentException>(() => RedirectSignatureScopedPublicKeys.Parse(
      [Entry(KeyA, "/teamcity-artifacts/")], RedirectSignaturePublicKeyRing.Parse($"{KeyB} {KeyA}")));

    Assert.Contains("more than once", thrown.Message);
    Assert.Contains(KeyAFingerprint, thrown.Message);
  }

  [Fact]
  public void Distinct_Keys_Across_The_Rings_Are_Accepted()
  {
    var keys = RedirectSignatureScopedPublicKeys.Parse(
      [Entry(KeyA, "/teamcity-artifacts/")], RedirectSignaturePublicKeyRing.Parse(KeyB));

    Assert.Single(keys!.Keys);
  }

  // The decoded path is what Kestrel hands routing: decoded once, except "%2F", with literal dot segments
  // removed. The raw path is the target before '?', as it arrived.
  [Theory]
  [InlineData("/teamcity-artifacts/a/b.zip", "/teamcity-artifacts/a/b.zip")]
  [InlineData("/teamcity-artifacts/", "/teamcity-artifacts/")]
  [InlineData("/teamcity-artifacts/a b.zip", "/teamcity-artifacts/a%20b.zip")]
  [InlineData("/teamcity-artifacts/a+b@1.zip", "/teamcity-artifacts/a%2Bb%401.zip")]
  [InlineData("/teamcity-artifacts/a%b.zip", "/teamcity-artifacts/a%25b.zip")]
  [InlineData("/teamcity-artifacts/a..b/c.zip", "/teamcity-artifacts/a..b/c.zip")]
  public void Path_Inside_The_Prefix_Is_Within(string decodedPath, string rawPath)
  {
    Assert.True(RedirectSignatureScopedPublicKeys.IsWithin("/teamcity-artifacts/", decodedPath, rawPath));
  }

  [Theory]
  // Another prefix outright, or one sharing the leading characters but not the segment.
  [InlineData("/private/x.jar", "/private/x.jar")]
  [InlineData("/teamcity-artifacts-private/x.jar", "/teamcity-artifacts-private/x.jar")]
  [InlineData("/teamcity-artifacts", "/teamcity-artifacts")]
  // Ordinal: routing matches prefixes case-insensitively, the scope does not.
  [InlineData("/TEAMCITY-ARTIFACTS/x.jar", "/TEAMCITY-ARTIFACTS/x.jar")]
  // Dot segments Kestrel resolved: the decoded path has left the prefix, the raw one still claims it.
  [InlineData("/private/x.jar", "/teamcity-artifacts/../private/x.jar")]
  [InlineData("/private/x.jar", "/teamcity-artifacts/%2e%2e/private/x.jar")]
  [InlineData("/private/x.jar", "/teamcity-artifacts/%2E%2E/private/x.jar")]
  // The decoded path still looks inside: only the raw one gives the escape away.
  [InlineData("/teamcity-artifacts/..%2Fprivate/x.jar", "/teamcity-artifacts/%2E%2E%2Fprivate/x.jar")]
  [InlineData("/teamcity-artifacts/..%2fprivate/x.jar", "/teamcity-artifacts/..%2fprivate/x.jar")]
  [InlineData("/teamcity-artifacts/a%2Fb.zip", "/teamcity-artifacts/a%2Fb.zip")]
  [InlineData("/teamcity-artifacts/..\\private/x.jar", "/teamcity-artifacts/..%5cprivate/x.jar")]
  [InlineData("/teamcity-artifacts/..\\private/x.jar", "/teamcity-artifacts/..%5Cprivate/x.jar")]
  [InlineData("/teamcity-artifacts/..\\private/x.jar", "/teamcity-artifacts/..\\private/x.jar")]
  [InlineData("/teamcity-artifacts/%2e%2e/private/x.jar", "/teamcity-artifacts/%252e%252e/private/x.jar")]
  [InlineData("/teamcity-artifacts/%2e%2e%2fprivate/x.jar", "/teamcity-artifacts/%252e%252e%252fprivate/x.jar")]
  [InlineData("/teamcity-artifacts/%2fx.jar", "/teamcity-artifacts/%25252fx.jar")]
  [InlineData("/teamcity-artifacts//x.jar", "/teamcity-artifacts//x.jar")]
  [InlineData("/teamcity-artifacts/x.jar", "/teamcity-artifacts/./x.jar")]
  [InlineData("/teamcity-artifacts/x.jar", "//teamcity-artifacts/x.jar")]
  [InlineData("/teamcity-artifacts%2Fx.jar", "/teamcity-artifacts%2Fx.jar")]
  // An absolute-form target: whatever it names, it does not start with the prefix.
  [InlineData("/teamcity-artifacts/x.jar", "http://proxy.example.test/teamcity-artifacts/x.jar")]
  public void Path_Leaving_Or_Disguising_The_Prefix_Is_Not_Within(string decodedPath, string rawPath)
  {
    Assert.False(RedirectSignatureScopedPublicKeys.IsWithin("/teamcity-artifacts/", decodedPath, rawPath));
  }

  // Ownership is the lenient mirror of IsWithin: any spelling that may reach the prefix makes the request
  // one only a scoped key can open.
  [Theory]
  [InlineData("/teamcity-artifacts", "/teamcity-artifacts/a.zip", "/teamcity-artifacts/a.zip")]
  [InlineData(null, "/teamcity-artifacts/a.zip", "/teamcity-artifacts/a.zip")]
  [InlineData(null, "/teamcity-artifacts", "/teamcity-artifacts")]
  [InlineData(null, "/TEAMCITY-ARTIFACTS/a.zip", "/TEAMCITY-ARTIFACTS/a.zip")]
  [InlineData(null, "//teamcity-artifacts/a.zip", "//teamcity-artifacts/a.zip")]
  [InlineData(null, "/teamcity-artifacts/a.zip", "/private/../teamcity-artifacts/a.zip")]
  [InlineData("/private", "/private/..%2fteamcity-artifacts/a.zip", "/private/..%2fteamcity-artifacts/a.zip")]
  [InlineData("/private", "/private/%2e%2e%2fteamcity-artifacts/a.zip", "/private/%252e%252e%252fteamcity-artifacts/a.zip")]
  [InlineData("/private", "/private/..\\teamcity-artifacts/a.zip", "/private/..%5Cteamcity-artifacts/a.zip")]
  [InlineData(null, "/teamcity-artifacts/a.zip", "http://proxy.example.test/teamcity-artifacts/a.zip")]
  // Routed into the prefix, however the rest reads.
  [InlineData("/TeamCity-Artifacts", "/elsewhere", "/elsewhere")]
  public void Any_Spelling_That_May_Reach_The_Prefix_Is_Owned(string? routed, string decodedPath, string rawPath)
  {
    Assert.True(RedirectSignatureScopedPublicKeys.Owns("/teamcity-artifacts/", routed, decodedPath, rawPath));
  }

  [Theory]
  [InlineData("/private", "/private/x.jar", "/private/x.jar")]
  [InlineData("/teamcity-artifacts-private", "/teamcity-artifacts-private/x.jar", "/teamcity-artifacts-private/x.jar")]
  [InlineData("/private", "/private/teamcity-artifacts/x.jar", "/private/teamcity-artifacts/x.jar")]
  [InlineData(null, "/", "/")]
  // A routed prefix containing the owned one does not own the rest of itself.
  [InlineData("/teamcity", "/teamcity/other/x.jar", "/teamcity/other/x.jar")]
  public void Other_Prefixes_Are_Not_Owned(string? routed, string decodedPath, string rawPath)
  {
    Assert.False(RedirectSignatureScopedPublicKeys.Owns("/teamcity-artifacts/", routed, decodedPath, rawPath));
  }

  [Fact]
  public void Owning_Prefix_Names_The_Scoped_Prefix()
  {
    var keys = Parse(Entry(KeyA, "/teamcity-artifacts/"), Entry(KeyB, "/teamcity/other/"))!;

    Assert.Equal("/teamcity/other/", keys.OwningPrefix("/teamcity", "/teamcity/other/x", "/teamcity/other/x"));
    Assert.Null(keys.OwningPrefix("/teamcity", "/teamcity/x", "/teamcity/x"));
  }

  // Startup: a scoped prefix accepts only its scoped keys, which is only asked on a gated caching prefix.
  private static CachingProxyConfig ProxyConfig(string scopedPrefix, params CachingProxyPrefix[] prefixes) => new()
  {
    Prefixes = prefixes,
    InboundAuth = new CachingProxyConfig.InboundAuthConfig
    {
      RedirectSignature = new CachingProxyConfig.RedirectSignatureConfig
      {
        PublicKeys = KeyB,
        ScopedPublicKeys = [Entry(KeyA, scopedPrefix)],
      },
    },
  };

  [Theory]
  [InlineData("/teamcity-artifacts/", "/teamcity-artifacts=https://tc.example.test/")]
  [InlineData("/TeamCity-Artifacts/", "/teamcity-artifacts=https://tc.example.test/")]
  // A caching prefix containing the scoped one serves it too, and so does one inside it.
  [InlineData("/teamcity-artifacts/project/", "/teamcity-artifacts=https://tc.example.test/")]
  [InlineData("/teamcity-artifacts/", "/teamcity-artifacts/public=https://tc.example.test/public/")]
  public void Scoped_Prefix_Served_By_An_Ungated_Prefix_Fails_Startup(string scopedPrefix, string ungated)
  {
    var config = ProxyConfig(scopedPrefix,
      new CachingProxyPrefix("/private=https://private.example.test/", IsPrivate: true),
      new CachingProxyPrefix(ungated, IsPrivate: false));

    var thrown = Assert.Throws<ArgumentException>(() => new RemoteServers(config, NullLogger<RemoteServers>.Instance));

    Assert.Contains("ungated", thrown.Message);
    Assert.Contains(scopedPrefix, thrown.Message);
  }

  [Fact]
  public void Scoped_Prefix_Served_By_A_Gated_Prefix_Starts()
  {
    var config = ProxyConfig("/teamcity-artifacts/",
      new CachingProxyPrefix("/teamcity-artifacts=https://tc.example.test/", IsPrivate: true),
      // Shares the leading characters, not the segment: may stay public.
      new CachingProxyPrefix("/teamcity-artifacts-public=https://public.example.test/", IsPrivate: false));

    Assert.Equal(2, new RemoteServers(config, NullLogger<RemoteServers>.Instance).Endpoints.Count);
  }

  [Fact]
  public void Any_Of_A_Keys_Prefixes_Allows_It()
  {
    var key = Parse(Entry(KeyA, "/teamcity-artifacts/", "/teamcity-other/"))!.Keys[0];

    Assert.True(key.Allows("/teamcity-other/x.zip", "/teamcity-other/x.zip"));
    Assert.True(key.Allows("/teamcity-artifacts/x.zip", "/teamcity-artifacts/x.zip"));
    Assert.False(key.Allows("/private/x.zip", "/private/x.zip"));
  }
}
