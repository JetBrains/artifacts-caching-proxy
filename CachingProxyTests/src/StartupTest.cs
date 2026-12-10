using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace JetBrains.CachingProxy.Tests;

public class StartupTest
{
  // The other tests build their hosts from ConfigureOurServices, which leaves out Program.Main, appsettings.json and
  // Sentry. Sentry 7 threw at startup over a key appsettings.json kept under Logging:Sentry, and they all passed.
  // A process of its own, as the image runs it, because UseSentry initializes a process-wide SDK.
  [Fact]
  public async Task The_Shipped_App_Starts_With_Sentry_Enabled()
  {
    var appDirectory = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
    var cacheDirectory = Directory.CreateTempSubdirectory("startup-test-").FullName;
    var port = FreePort();

    var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
    {
      WorkingDirectory = appDirectory,
      RedirectStandardOutput = true,
      RedirectStandardError = true,
      UseShellExecute = false,
    };
    startInfo.ArgumentList.Add(Path.Combine(appDirectory, "CachingProxy.dll"));
    startInfo.Environment.Remove("DOTNET_ENVIRONMENT");
    startInfo.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
    startInfo.Environment["ASPNETCORE_URLS"] = $"http://127.0.0.1:{port}";
    // A refused port: the SDK starts, nothing leaves the machine.
    startInfo.Environment["SENTRY_DSN"] = "http://public@127.0.0.1:9/1";
    startInfo.Environment["LocalCachePath"] = cacheDirectory;

    var output = new StringBuilder();
    using var process = new Process { StartInfo = startInfo };
    process.OutputDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
    process.ErrorDataReceived += (_, e) => { lock (output) output.AppendLine(e.Data); };
    process.Start();
    process.BeginOutputReadLine();
    process.BeginErrorReadLine();
    try
    {
      using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
      var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
      while (true)
      {
        if (process.HasExited)
          Assert.Fail($"The app exited with {process.ExitCode}:\n{Output()}");
        try
        {
          var response = await client.GetAsync($"http://127.0.0.1:{port}/health");
          Assert.True(response.StatusCode == HttpStatusCode.OK, $"/health answered {response.StatusCode}:\n{Output()}");
          return;
        }
        catch (HttpRequestException) when (DateTime.UtcNow < deadline)
        {
          await Task.Delay(250);
        }
      }
    }
    finally
    {
      if (!process.HasExited)
      {
        process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync();
      }
      Directory.Delete(cacheDirectory, recursive: true);
    }

    string Output()
    {
      process.WaitForExit(1000);
      lock (output) return output.ToString();
    }
  }

  private static int FreePort()
  {
    using var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return ((IPEndPoint)listener.LocalEndpoint).Port;
  }
}
