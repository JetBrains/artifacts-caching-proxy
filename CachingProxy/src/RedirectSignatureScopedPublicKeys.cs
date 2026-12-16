using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;

namespace JetBrains.CachingProxy;

/// <summary>
/// The ECDSA P-256 public keys of signers other than the cache-redirector, each honoured only under its own
/// path prefixes, parsed once at startup from
/// <see cref="CachingProxyConfig.RedirectSignatureConfig.ScopedPublicKeys"/>.
/// <para>
/// MRI-5563. The TeamCity buildserver proxies sign their redirects to this proxy themselves, in exactly the
/// redirector's format (<c>cr_exp</c>, <c>cr_sig</c> = raw r||s ECDSA-P256-SHA256 over
/// <c>path_and_query + "\n" + cr_exp</c>), with a key pair of their own. Their private half lives on more
/// hosts than the redirector's, so a signature by it opens only the prefixes listed next to it - e.g.
/// <c>/teamcity-artifacts/</c> - and never another private prefix. Tried after
/// <see cref="RedirectSignatureKeyRing"/> and <see cref="RedirectSignaturePublicKeyRing"/>, and never renewed
/// through the redirector once expired: the redirector does not sign these prefixes.
/// </para>
/// <para>
/// The prefixes are also <em>owned</em> by their scoped keys: TeamCity artifacts carry TeamCity's own
/// per-project access control, so on a path under one of them (see <see cref="OwningPrefix(HttpContext)"/>)
/// neither the redirector's keys nor a client JWT grant anything - only a scoped key covering the path does.
/// <see cref="RedirectSignatureAuthenticationHandler"/> refuses the redirector's signatures there, the
/// CombinedInbound policy scheme never forwards such a request to JwtBearer, and <see cref="RemoteServers"/>
/// refuses to start when an owned prefix is served by an un-gated caching prefix.
/// </para>
/// </summary>
public sealed class RedirectSignatureScopedPublicKeys
{
  /// <summary>One configured key and the prefixes, each starting and ending with '/', it may open.</summary>
  public sealed record ScopedKey(RedirectSignaturePublicKeyRing.Key Key, string[] Prefixes)
  {
    /// <summary>Whether a request with this decoded path and raw path lies inside one of <see cref="Prefixes"/>.</summary>
    public bool Allows(string decodedPath, string rawPath) =>
      Prefixes.Any(prefix => IsWithin(prefix, decodedPath, rawPath));

    /// <summary><see cref="Allows(string, string)"/> for the request <paramref name="context"/> carries.</summary>
    public bool Allows(HttpContext context) => Allows(DecodedPathOf(context), RawPathOf(context));
  }

  private RedirectSignatureScopedPublicKeys(ScopedKey[] keys) => Keys = keys;

  /// <summary>The keys to try, in configured order.</summary>
  public ScopedKey[] Keys { get; }

  private const string Setting = "InboundAuth.RedirectSignature.ScopedPublicKeys";

  /// <summary>
  /// Parses and validates every entry, or returns null when there are none. Every key is imported here, and
  /// every prefix checked, so a typo fails startup rather than 401ing - or worse, opening - a prefix later.
  /// <paramref name="unscoped"/> is the redirector's ring: a key listed there as well would be honoured
  /// everywhere anyway, which is a misconfiguration whichever of the two was meant.
  /// </summary>
  public static RedirectSignatureScopedPublicKeys? Parse(
    IReadOnlyList<CachingProxyConfig.ScopedPublicKeyConfig?>? entries, RedirectSignaturePublicKeyRing? unscoped)
  {
    if (entries == null || entries.Count == 0)
      return null;

    var keys = new ScopedKey[entries.Count];
    for (var i = 0; i < entries.Count; i++)
    {
      var setting = $"{Setting}[{i}]";
      if (entries[i] is not { } entry)
        throw new ArgumentException($"{setting} is empty: it needs a PublicKey and at least one prefix in Prefixes.");

      var encoded = RedirectSignatureKeyRing.Split(entry.PublicKey);
      if (encoded.Length != 1)
        throw new ArgumentException(
          $"{setting}.PublicKey must contain exactly one key, base64 of the SubjectPublicKeyInfo DER; " +
          $"found {encoded.Length}. Rotate by adding a second entry with the same Prefixes.");
      var key = RedirectSignaturePublicKeyRing.Decode(encoded[0], $"{setting}.PublicKey");

      if (entry.Prefixes is not { Length: > 0 } prefixes)
        throw new ArgumentException(
          $"{setting}.Prefixes must contain at least one prefix: a scoped key honoured nowhere is a " +
          "misconfiguration, and one honoured everywhere belongs in PublicKeys.");
      for (var j = 0; j < prefixes.Length; j++)
        ValidatePrefix($"{setting}.Prefixes[{j}]", prefixes[j]);

      keys[i] = new ScopedKey(key, prefixes.ToArray());
    }

    var unscopedFingerprints = unscoped?.Keys.Select(key => key.Fingerprint) ?? [];
    var duplicate = unscopedFingerprints
      .Concat(keys.Select(key => key.Key.Fingerprint))
      .GroupBy(fingerprint => fingerprint)
      .FirstOrDefault(group => group.Count() > 1);
    if (duplicate != null)
      throw new ArgumentException(
        $"InboundAuth.RedirectSignature.PublicKeys and {Setting} list the same key more than once " +
        $"(fingerprint: {duplicate.Key}). A key is either the redirector's, honoured on every prefix, or " +
        "scoped to its Prefixes - list it once.");

    return new RedirectSignatureScopedPublicKeys(keys);
  }

  // A prefix is compared literally against the raw request line as well as the decoded path, so anything a
  // client could spell two ways is refused here: an escape, a backslash, an empty or a dot segment.
  private static void ValidatePrefix(string setting, string? prefix)
  {
    if (string.IsNullOrEmpty(prefix) || !prefix.StartsWith('/') || !prefix.EndsWith('/'))
      throw new ArgumentException(
        $"{setting} is '{prefix}', which does not start and end with '/'. Write it as a whole path segment, " +
        "e.g. /teamcity-artifacts/, so that /teamcity-artifacts-private/ does not match it.");
    if (prefix == "/")
      throw new ArgumentException(
        $"{setting} is '/', which covers every path: such a key belongs in PublicKeys, if anywhere.");
    if (prefix.IndexOfAny(['%', '\\', '?', '#']) >= 0 || prefix.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
      throw new ArgumentException(
        $"{setting} is '{prefix}', which contains '%', '\\', '?', '#', whitespace or a control character. " +
        "Write the path decoded, as plain segments.");
    if (prefix.Contains("//", StringComparison.Ordinal) ||
        prefix.Split('/').Any(static segment => segment is "." or ".."))
      throw new ArgumentException(
        $"{setting} is '{prefix}', which contains an empty, '.' or '..' segment.");
  }

  /// <summary>The first key the signature verifies against, or null. Raw r||s, as for the redirector's keys.</summary>
  public ScopedKey? Matching(byte[] signature, byte[] payload) =>
    Keys.FirstOrDefault(key => RedirectSignaturePublicKeyRing.Verifies(key.Key, signature, payload));

  /// <summary>
  /// Whether a request lies inside <paramref name="prefix"/>, judged on both forms of its path, ordinally:
  /// <list type="bullet">
  /// <item><paramref name="decodedPath"/>, what routing and the upstream see (<c>PathBase + Path</c>, decoded
  /// and dot segments resolved by Kestrel), must start with it;</item>
  /// <item><paramref name="rawPath"/>, the request target as it arrived, before '?', must start with it too,
  /// and so must every decoding of it down to the one that changes nothing more - with no '\', "//", "." or
  /// ".." segment and no escaped separator (<c>%2F</c>, <c>%5C</c>, any case) at any of them.</item>
  /// </list>
  /// The signature covers the raw form, so a leaked key can sign any spelling of a path. Kestrel resolves the
  /// dot segments it can see, but "%2F" stays data to it while an upstream may decode it before resolving -
  /// see <see cref="RemoteServers"/>' hidden-dot-segment check, MRI-6098 - and a double-encoded
  /// "%252e%252e" only becomes ".." one decoding later. No legitimate artifact path is spelled that way.
  /// </summary>
  public static bool IsWithin(string prefix, string decodedPath, string rawPath)
  {
    if (!decodedPath.StartsWith(prefix, StringComparison.Ordinal))
      return false;

    // Each decoding that changes anything is shorter than the last, so this ends.
    for (var level = rawPath;;)
    {
      if (!level.StartsWith(prefix, StringComparison.Ordinal) ||
          level.Contains('\\') || level.Contains("//", StringComparison.Ordinal) ||
          level.Contains("%2f", StringComparison.OrdinalIgnoreCase) ||
          level.Contains("%5c", StringComparison.OrdinalIgnoreCase) ||
          level.Split('/').Any(static segment => segment is "." or ".."))
        return false;

      var decoded = Uri.UnescapeDataString(level);
      if (decoded == level)
        return true;
      level = decoded;
    }
  }

  /// <summary>
  /// The configured prefix that owns this request, or null when none does: then the redirector's keys and a
  /// JWT are honoured as before. See <see cref="Owns"/>.
  /// </summary>
  public string? OwningPrefix(HttpContext context)
  {
    var routedPrefix = RemoteServers.GetRemoteServer(context) is { } routed
      ? (context.Request.PathBase + routed.Prefix).Value
      : null;
    return OwningPrefix(routedPrefix, DecodedPathOf(context), RawPathOf(context));
  }

  /// <summary><see cref="OwningPrefix(HttpContext)"/> on the parts of a request it is judged by.</summary>
  public string? OwningPrefix(string? routedPrefix, string decodedPath, string rawPath) =>
    Keys.SelectMany(static key => key.Prefixes)
      .FirstOrDefault(prefix => Owns(prefix, routedPrefix, decodedPath, rawPath));

  /// <summary>
  /// Whether a request may reach anything under <paramref name="prefix"/>, and so needs a scoped key. The
  /// mirror image of <see cref="IsWithin"/>: that one decides when a scoped key may open a path, strictly, so
  /// any doubt answers no; this one decides when every other credential must be refused, so any doubt answers
  /// yes. A request is owned when, compared case-insensitively - routing matches prefixes so -
  /// <list type="bullet">
  /// <item><paramref name="routedPrefix"/>, the caching prefix routing picked (null for none), lies inside
  /// <paramref name="prefix"/>: whatever the rest of the path, the request is served from there;</item>
  /// <item>or <paramref name="decodedPath"/>, or any decoding of <paramref name="rawPath"/>, starts with it
  /// once '\' is read as '/', empty and '.' segments dropped and '..' resolved - however an upstream would
  /// read it.</item>
  /// </list>
  /// </summary>
  public static bool Owns(string prefix, string? routedPrefix, string decodedPath, string rawPath)
  {
    if (routedPrefix != null && $"{routedPrefix.TrimEnd('/')}/".StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      return true;
    if (Normalize(decodedPath).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
      return true;

    // An absolute-form target names its path after the authority.
    var level = rawPath;
    var scheme = level.IndexOf("://", StringComparison.Ordinal);
    if (!level.StartsWith('/') && scheme >= 0)
      level = level.IndexOf('/', scheme + 3) is var pathStart and >= 0 ? level[pathStart..] : "/";

    // Each decoding that changes anything is shorter than the last, so this ends.
    for (;;)
    {
      if (Normalize(level).StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        return true;
      var decoded = Uri.UnescapeDataString(level);
      if (decoded == level)
        return false;
      level = decoded;
    }
  }

  // The path as the most lenient reader would resolve it, always ending with '/' so that a prefix matches
  // "/teamcity-artifacts" too - routing sends that to the /teamcity-artifacts prefix.
  private static string Normalize(string path)
  {
    var segments = new List<string>();
    foreach (var segment in path.Replace('\\', '/').Split('/'))
    {
      if (segment is "" or ".")
        continue;
      if (segment == "..")
      {
        if (segments.Count > 0)
          segments.RemoveAt(segments.Count - 1);
        continue;
      }
      segments.Add(segment);
    }

    return segments.Count == 0 ? "/" : $"/{string.Join('/', segments)}/";
  }

  /// <summary>The decoded path routing matched the prefix on: <c>PathBase + Path</c>, as Kestrel decoded it.</summary>
  public static string DecodedPathOf(HttpContext context) =>
    (context.Request.PathBase + context.Request.Path).Value ?? "";

  /// <summary>
  /// The request target as it arrived, before '?' - the form the signature covers - falling back to the
  /// decoded path and query, as the signed payload does, where the server keeps no raw target.
  /// </summary>
  public static string RawPathOf(HttpContext context)
  {
    var rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget;
    if (string.IsNullOrEmpty(rawTarget))
      rawTarget = context.Request.PathBase + context.Request.Path + context.Request.QueryString;
    var queryStart = rawTarget.IndexOf('?');
    return queryStart < 0 ? rawTarget : rawTarget[..queryStart];
  }

  /// <summary>Fingerprints with their prefixes, in configured order — for diagnostic logging.</summary>
  public override string ToString() => string.Join(", ",
    Keys.Select(key => $"{key.Key.Fingerprint} ({string.Join(" ", key.Prefixes)})"));
}
