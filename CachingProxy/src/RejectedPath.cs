using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace JetBrains.CachingProxy;

/// <summary>
/// A request shape reserved to the caching profiles in <see cref="Profiles"/>. Every other prefix is
/// refused it with 400 before any upstream work, see <see cref="RemoteProxy.ValidateRequestAsync"/>.
/// 400 and not 404, or a resolver reads it as an ordinary miss and keeps asking the alias.
/// </summary>
public class RejectedPath
{
  /// <summary>Matched unanchored against the whole inbound path, alias included, like a <see cref="CachingRule.Pattern"/>.</summary>
  public required string Pattern { get; init; }

  /// <summary>
  /// Profile names allowed to serve <see cref="Pattern"/>. A prefix declaring no profile is never one of
  /// them; empty refuses every prefix.
  /// </summary>
  public string[] Profiles { get; init; } = [];

  /// <summary>Response body. Name the misconfiguration - a build log is where this gets read.</summary>
  public string? Message { get; init; }

  public bool AppliesTo(string? profileName) =>
    profileName == null || !Profiles.Contains(profileName, StringComparer.Ordinal);

  public bool IsMatch(string path) => (myRegex ??= new Regex(Pattern, RegexOptions.Compiled)).IsMatch(path);

  public CachedResponse Response => myResponse ??= new CachedResponse(HttpStatusCode.BadRequest,
    new HeaderDictionary(), Encoding.UTF8.GetBytes(Message ?? DefaultMessage));

  private const string DefaultMessage = "This alias does not serve requests of this kind";

  // Warms both, so a bad pattern fails at startup rather than on the first request that matches.
  internal RejectedPath Compile()
  {
    myRegex ??= new Regex(Pattern, RegexOptions.Compiled);
    _ = Response;
    return this;
  }

  private Regex? myRegex;
  private CachedResponse? myResponse;
}
