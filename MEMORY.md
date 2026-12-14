# Memory

## Index
- [[build/dotnet-environment-setup]] Building the .NET solution: the ICU library requirement and the SDK version pinned in global.json
- [[testing/caching-proxy-unit-tests]] Running the CachingProxyTests unit suite with `dotnet test`, its test count, and the ContentStore last-access test
- [[config/caching-proxy-settings]] How the config binder handles unknown or removed configuration keys
- [[caching/oci-self-redirect]] OCI self-redirects in RemoteProxy and which caching profiles follow them
- [[caching/local-cache-writes]] Temp-file naming and move-into-place when two fetches write the same cache key
- [[caching/github-profile-rules]] The github.com caching profile in CachingProxy/appsettings.json uses a version-shaped regex (`v?\d+(?:\.\d+)+[0-9A-Za-z.
- [[caching/caching-profile-matching]] Profile rules are matched against the request path, and the first matching rule wins; a request with no matching rule is
