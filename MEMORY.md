# Memory

## Index
- [[build/dotnet-environment-setup]] Building the .NET solution: the ICU library requirement, the SDK version pinned in global.json and how it is installed, and running the CachingProxyTests project with `dotnet test`
- [[testing/caching-proxy-unit-tests]] Running the CachingProxyTests unit suite with `dotnet test`, its test count, and the ContentStore last-access test
- [[config/caching-proxy-settings]] How the config binder handles unknown or removed configuration keys
- [[caching/oci-self-redirect]] OCI self-redirects in RemoteProxy and which caching profiles follow them
- [[caching/local-cache-writes]] Temp-file naming and move-into-place when two fetches write the same cache key
- [[caching/github-profile-rules]] Which github.com ref shapes the caching profile treats as tags, and how the version-shaped regex treats branches such as `6.1.x`
- [[caching/caching-profile-matching]] Caching profile rules are matched against the request path, the first matching rule wins, and a request with no match is cached forever
