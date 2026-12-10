# Memory

## Index
- [[build/dotnet-environment-setup]] Building the artifacts-caching-proxy .NET solution requires the ICU library: dotnet (installed via dotnet-install.sh to 
- [[testing/caching-proxy-unit-tests]] The unit test suite (CachingProxyTests, net10.0) runs with `dotnet test` and has 734 tests, all passing on a clean build
- [[config/caching-proxy-settings]] The config binder ignores unknown configuration keys: CachingProxyConfig is loaded with `Get<CachingProxyConfig>()` from
- [[caching/oci-self-redirect]] The `OciPendingUpstreams` class and `RemoteProxy.RedirectToSelfAsync` handle OCI self-redirects; `RemoteProxy.FollowsSel
- [[caching/local-cache-writes]] Temporary files in CachingProxy are written as `<cachedFile>.tmp.<Guid>` and then moved into place with `File.Move(sourc
