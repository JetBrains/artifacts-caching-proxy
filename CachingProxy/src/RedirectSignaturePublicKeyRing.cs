using System;
using System.Linq;
using System.Security.Cryptography;

namespace JetBrains.CachingProxy;

/// <summary>
/// The ECDSA P-256 public keys a redirect signature may be validated against, parsed once at startup from
/// <see cref="CachingProxyConfig.RedirectSignatureConfig.PublicKeys"/>.
/// <para>
/// MRI-6068. The HMAC ring it replaces had to hold the key that <em>mints</em> signatures, in every proxy
/// deployment and in the CloudFront KeyValueStore. These are public, so they ship as ordinary
/// configuration and a leak of one is worth nothing. Rotation keeps the same overlap window as
/// <see cref="RedirectSignatureKeyRing"/>: the signer rolls over task by task, so the retiring key stays
/// here until it has.
/// </para>
/// </summary>
public sealed class RedirectSignaturePublicKeyRing
{
  /// <summary>
  /// One key, kept as the SubjectPublicKeyInfo DER it was configured as rather than a live
  /// <see cref="ECDsa"/>: instance members of the cryptographic primitives are not thread-safe, and this
  /// is read concurrently. An import per verification is tens of microseconds against an artifact fetch.
  /// </summary>
  public sealed record Key(byte[] SubjectPublicKeyInfo, string Fingerprint);

  private RedirectSignaturePublicKeyRing(Key[] keys) => Keys = keys;

  /// <summary>The keys to try, in configured order; the first is the one the redirector should be using.</summary>
  public Key[] Keys { get; }

  /// <summary>
  /// First 4 bytes of SHA-256(SubjectPublicKeyInfo DER), hex. Fingerprinting the key material rather than
  /// its base64 text is what lets the redirector print the same value for the private half of the pair,
  /// which is what the rotation runbook compares.
  /// </summary>
  public static string Fingerprint(byte[] subjectPublicKeyInfo) =>
    Convert.ToHexString(SHA256.HashData(subjectPublicKeyInfo)[..4]).ToLowerInvariant();

  /// <summary>
  /// Parses base64 SubjectPublicKeyInfo DER, whitespace-separated. Every key is imported here so a
  /// malformed or non-P-256 one fails startup rather than 401ing every private download later.
  /// </summary>
  public static RedirectSignaturePublicKeyRing Parse(string? raw)
  {
    var encoded = RedirectSignatureKeyRing.Split(raw);
    if (encoded.Length == 0)
      throw new ArgumentException(
        "InboundAuth.RedirectSignature.PublicKeys must contain at least one key (whitespace-separated).");

    var keys = encoded.Select(key => Decode(key, Setting)).ToArray();

    var duplicate = keys
      .GroupBy(key => key.Fingerprint)
      .FirstOrDefault(group => group.Count() > 1);
    if (duplicate != null)
      throw new ArgumentException(
        "InboundAuth.RedirectSignature.PublicKeys lists the same key more than once (fingerprint: " +
        $"{duplicate.Key}). Use one entry per distinct key.");

    return new RedirectSignaturePublicKeyRing(keys);
  }

  private const string Setting = "InboundAuth.RedirectSignature.PublicKeys";

  /// <summary>
  /// One base64 SubjectPublicKeyInfo DER key, imported to prove it is a P-256 public key.
  /// <paramref name="setting"/> names where it was configured, for the error message; MRI-5563 shares this
  /// with <see cref="RedirectSignatureScopedPublicKeys"/>.
  /// </summary>
  internal static Key Decode(string encoded, string setting)
  {
    byte[] der;
    try
    {
      der = Convert.FromBase64String(encoded);
    }
    catch (FormatException e)
    {
      throw new ArgumentException(
        $"{setting} contains a key that is not base64: " + e.Message +
        " Expected base64 of the SubjectPublicKeyInfo DER, as produced by " +
        "`openssl ec -in key.pem -pubout -outform DER | base64 -w0`.");
    }

    using var ecdsa = ECDsa.Create();
    try
    {
      ecdsa.ImportSubjectPublicKeyInfo(der, out var read);
      if (read != der.Length)
        throw new ArgumentException(
          $"{setting} contains a key with {der.Length - read} trailing " +
          "byte(s) after its SubjectPublicKeyInfo.");
    }
    catch (CryptographicException e)
    {
      throw new ArgumentException(
        $"{setting} contains a key that is not a SubjectPublicKeyInfo: " +
        e.Message);
    }

    if (ecdsa.KeySize != 256)
      throw new ArgumentException(
        $"{setting} contains a {ecdsa.KeySize}-bit key; redirect signatures " +
        "are ECDSA P-256.");

    return new Key(der, Fingerprint(der));
  }

  /// <summary>
  /// The index of the first key the signature verifies against, or -1. <paramref name="signature"/> is the
  /// raw r||s pair the redirector produces (`ecdsa_use_raw`), not DER.
  /// </summary>
  public int Matching(byte[] signature, byte[] payload)
  {
    for (var i = 0; i < Keys.Length; i++)
      if (Verifies(Keys[i], signature, payload))
        return i;

    return -1;
  }

  /// <summary>Whether <paramref name="signature"/>, raw r||s, verifies against <paramref name="key"/>.</summary>
  internal static bool Verifies(Key key, byte[] signature, byte[] payload)
  {
    using var ecdsa = ECDsa.Create();
    ecdsa.ImportSubjectPublicKeyInfo(key.SubjectPublicKeyInfo, out _);
    return ecdsa.VerifyData(payload, signature, HashAlgorithmName.SHA256,
      DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
  }

  /// <summary>Fingerprints in configured order, active first — for diagnostic logging.</summary>
  public override string ToString() => string.Join(", ", Keys.Select(key => key.Fingerprint));
}
