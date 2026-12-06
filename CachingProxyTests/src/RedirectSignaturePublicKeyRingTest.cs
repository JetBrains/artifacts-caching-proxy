using System;
using System.Security.Cryptography;
using System.Text;
using JetBrains.CachingProxy;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

public class RedirectSignaturePublicKeyRingTest
{
  // Fixed P-256 public keys, base64 SubjectPublicKeyInfo DER, with fingerprints taken from openssl rather
  // than from this code:
  //   openssl ec -in key.pem -pubout -outform DER | openssl dgst -sha256 -binary | od -An -tx1 \
  //     | tr -d ' \n' | cut -c1-8
  private const string KeyA =
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAEpzTSnFiVXCMtYRzXu+jZyxEmFBsBYbUNK6VQEk91++ibfM97gjSfNydEgWrgP+hPhKdiIVfUbqJAQRXS/1/E3A==";
  private const string KeyAFingerprint = "e1096d1d";
  private const string KeyB =
    "MFkwEwYHKoZIzj0CAQYIKoZIzj0DAQcDQgAE5Nb0HwrpcWhDfsvZKOQnU+snxjM3SS2Uj4mIfHfnkDTzHWcdVknRf+M4xUgVwEQIwjSIkiPDDGGdvT3gMJMTuw==";
  private const string KeyBFingerprint = "be08b95b";
  private const string P384Key =
    "MHYwEAYHKoZIzj0CAQYFK4EEACIDYgAEIQGHBVd4xrAnA0mQz037O7I/IXKc6d9nSFR3JoMjD92s+UInJlE+SoUVhtLC9K+r1M5p24pkUfIoEtd3M/LAuzb9o6BIveQLxNbqkbfKM+u7Lmwbb1nHkwOQ2dvsBo1g";

  [Fact]
  public void Single_Key_Ring()
  {
    var ring = RedirectSignaturePublicKeyRing.Parse(KeyA);

    Assert.Single(ring.Keys);
    Assert.Equal(KeyAFingerprint, ring.Keys[0].Fingerprint);
  }

  [Fact]
  public void Configured_Order_Is_Preserved()
  {
    var ring = RedirectSignaturePublicKeyRing.Parse($"{KeyB} {KeyA}");

    Assert.Equal(KeyBFingerprint, ring.Keys[0].Fingerprint);
    Assert.Equal(KeyAFingerprint, ring.Keys[1].Fingerprint);
  }

  [Theory]
  [InlineData(" ")]
  [InlineData("\n")]
  [InlineData("\t")]
  [InlineData("  \n  ")]
  public void Keys_Split_On_Any_Whitespace(string separator)
  {
    var ring = RedirectSignaturePublicKeyRing.Parse($"{KeyA}{separator}{KeyB}");

    Assert.Equal(2, ring.Keys.Length);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("")]
  [InlineData("   ")]
  public void Empty_Is_Rejected(string? raw)
  {
    var thrown = Assert.Throws<ArgumentException>(() => RedirectSignaturePublicKeyRing.Parse(raw));

    Assert.Contains("at least one key", thrown.Message);
  }

  [Fact]
  public void Not_Base64_Is_Rejected()
  {
    var thrown = Assert.Throws<ArgumentException>(() => RedirectSignaturePublicKeyRing.Parse("not-base64!!"));

    Assert.Contains("not base64", thrown.Message);
  }

  [Fact]
  public void Base64_That_Is_Not_A_Public_Key_Is_Rejected()
  {
    var thrown = Assert.Throws<ArgumentException>(
      () => RedirectSignaturePublicKeyRing.Parse(Convert.ToBase64String("not a key at all"u8.ToArray())));

    Assert.Contains("not a SubjectPublicKeyInfo", thrown.Message);
  }

  [Fact]
  public void A_Curve_The_Redirector_Does_Not_Sign_With_Is_Rejected()
  {
    // Anything but P-256 means the two sides disagree about the scheme, which would 401 every download.
    var thrown = Assert.Throws<ArgumentException>(() => RedirectSignaturePublicKeyRing.Parse(P384Key));

    Assert.Contains("384-bit", thrown.Message);
  }

  [Fact]
  public void Duplicate_Key_Is_Rejected()
  {
    var thrown = Assert.Throws<ArgumentException>(() => RedirectSignaturePublicKeyRing.Parse($"{KeyA} {KeyA}"));

    Assert.Contains("more than once", thrown.Message);
    Assert.Contains(KeyAFingerprint, thrown.Message);
  }

  [Fact]
  public void Fingerprint_Is_Eight_Lowercase_Hex_Characters()
  {
    var ring = RedirectSignaturePublicKeyRing.Parse($"{KeyA} {KeyB}");

    foreach (var key in ring.Keys)
    {
      Assert.Matches("^[0-9a-f]{8}$", key.Fingerprint);
    }
  }

  [Fact]
  public void Matching_Finds_The_Key_That_Signed()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var ring = RedirectSignaturePublicKeyRing.Parse(
      $"{KeyA} {Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo())}");
    var payload = Encoding.UTF8.GetBytes("/private/one.jar\n1800000000");

    var signature = pair.SignData(payload, HashAlgorithmName.SHA256,
      DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    Assert.Equal(1, ring.Matching(signature, payload));
  }

  [Fact]
  public void Matching_Rejects_Another_Payload()
  {
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var ring = RedirectSignaturePublicKeyRing.Parse(Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo()));

    var signature = pair.SignData(Encoding.UTF8.GetBytes("/private/one.jar\n1800000000"),
      HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);

    Assert.Equal(-1, ring.Matching(signature, Encoding.UTF8.GetBytes("/private/two.jar\n1800000000")));
  }

  [Fact]
  public void Matching_Rejects_A_Der_Encoded_Signature()
  {
    // The redirector signs with ecdsa_use_raw, so a DER signature means the two sides drifted apart.
    using var pair = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var ring = RedirectSignaturePublicKeyRing.Parse(Convert.ToBase64String(pair.ExportSubjectPublicKeyInfo()));
    var payload = Encoding.UTF8.GetBytes("/private/one.jar\n1800000000");

    var der = pair.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

    Assert.Equal(-1, ring.Matching(der, payload));
  }

  [Fact]
  public void Matching_Rejects_Garbage()
  {
    var ring = RedirectSignaturePublicKeyRing.Parse(KeyA);

    Assert.Equal(-1, ring.Matching(Base64UrlEncoder.DecodeBytes("bm90LWEtc2lnbmF0dXJl"),
      Encoding.UTF8.GetBytes("/private/one.jar\n1800000000")));
  }

  [Fact]
  public void ToString_Lists_Fingerprints_Active_First()
  {
    var ring = RedirectSignaturePublicKeyRing.Parse($"{KeyB} {KeyA}");

    Assert.Equal($"{KeyBFingerprint}, {KeyAFingerprint}", ring.ToString());
  }
}
