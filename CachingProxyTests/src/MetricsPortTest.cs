using System.Net;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OpenTelemetry.Metrics;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

// MRI-6098: with a MetricsPort the scrape answers on that local port alone. On the public port /metrics falls
// through to the proxy like any other path, which is what keeps a load balancer in front of it from
// publishing the metrics.
public class MetricsPortTest
{
  private const int MetricsPort = 9464;
  private const int PublicPort = 8080;

  [Theory]
  [InlineData(MetricsPort, "/metrics", HttpStatusCode.OK)]
  [InlineData(PublicPort, "/metrics", HttpStatusCode.NotFound)]
  [InlineData(PublicPort, "/METRICS", HttpStatusCode.NotFound)] // the path match ignores case
  public async Task Metrics_Answer_Only_On_The_Metrics_Port(int localPort, string path, HttpStatusCode expected)
  {
    using var host = await Start(MetricsPort);
    Assert.Equal((int)expected, await StatusOf(host, localPort, path));
  }

  [Fact]
  public async Task Without_A_Metrics_Port_The_Public_Port_Still_Answers()
  {
    using var host = await Start(null);
    Assert.Equal(StatusCodes.Status200OK, await StatusOf(host, PublicPort, "/metrics"));
  }

  private static async Task<int> StatusOf(IHost host, int localPort, string path)
  {
    var context = await host.GetTestServer().SendAsync(c =>
    {
      c.Request.Path = path;
      c.Connection.LocalPort = localPort;
    });
    return context.Response.StatusCode;
  }

  // The terminal 404 stands in for the proxy pipeline, which answers an unrouted path the same way.
  private static Task<IHost> Start(int? metricsPort) => new HostBuilder()
    .ConfigureWebHost(webHost => webHost
      .UseTestServer()
      .ConfigureServices(services => services.AddOpenTelemetry().WithMetrics(metrics => metrics.AddPrometheusExporter()))
      .Configure(app =>
      {
        app.UseOurPrometheusScrapingEndpoint(metricsPort);
        app.Run(static context =>
        {
          context.Response.StatusCode = StatusCodes.Status404NotFound;
          return Task.CompletedTask;
        });
      }))
    .StartAsync();
}
