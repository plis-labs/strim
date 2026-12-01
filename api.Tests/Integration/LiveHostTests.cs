using System.Net;
using Xunit;

namespace Api.Tests.Integration;

/// <summary>The live host serves the real app over a loopback socket, the way a browser reaches it.</summary>
public sealed class LiveHostTests
{
  [Fact]
  public async Task ServesRealPagesOverLoopback()
  {
    using var host = new LiveStrimHost();
    using var http = new HttpClient { BaseAddress = host.BaseAddress };

    Assert.Equal("127.0.0.1", host.BaseAddress.Host);
    Assert.NotEqual(0, host.BaseAddress.Port);
    foreach (var file in new[] { "app.html", "library.js" })
    {
      var response = await http.GetAsync("/" + file);
      Assert.Equal(HttpStatusCode.OK, response.StatusCode);
      Assert.Equal(
        await File.ReadAllTextAsync(Path.Combine(StrimAppFactory.RepositoryRoot(), file)),
        await response.Content.ReadAsStringAsync());
    }
  }

  [Fact]
  public async Task SendsSecurityHeaders()
  {
    using var host = new LiveStrimHost();
    using var http = new HttpClient { BaseAddress = host.BaseAddress };
    using var testServer = new StrimAppFactory { WebRoot = StrimAppFactory.RepositoryRoot() };

    foreach (var path in new[] { "/app.html", "/api/auth/me" })
    {
      var live = await http.GetAsync(path);
      var expected = await testServer.CreateClient().GetAsync(path);
      foreach (var header in new[] { "Content-Security-Policy", "X-Content-Type-Options", "Referrer-Policy", "X-Frame-Options" })
      {
        Assert.True(expected.Headers.TryGetValues(header, out var expectedValues), $"{path} {header}");
        Assert.True(live.Headers.TryGetValues(header, out var liveValues), $"{path} {header}");
        Assert.Equal(expectedValues, liveValues);
      }
    }
  }

  [Fact]
  public async Task UsesStubbedUpstream()
  {
    using var host = new LiveStrimHost();
    var client = new ApiClient(new HttpClient { BaseAddress = host.BaseAddress });

    // The editor loads a provider link through analyze; that is the request that reaches the upstream.
    var response = await client.PostAsync("/api/playlist/analyze", new { sourceUrl = StrimAppFactory.UpstreamUrl });

    response.EnsureSuccessStatusCode();
    Assert.Contains(StrimAppFactory.UpstreamUrl, host.Factory.UpstreamRequests);
  }

  [Fact]
  public async Task HostsAreIsolated()
  {
    var first = new LiveStrimHost();
    var second = new LiveStrimHost();
    try
    {
      Assert.NotEqual(first.BaseAddress.Port, second.BaseAddress.Port);
      Assert.NotEqual(first.Factory.DataDirectory, second.Factory.DataDirectory);
      // The same user name registers on both, so they do not share a database.
      await new ApiClient(new HttpClient { BaseAddress = first.BaseAddress }).RegisterAsync("live-isolated");
      await new ApiClient(new HttpClient { BaseAddress = second.BaseAddress }).RegisterAsync("live-isolated");
      Assert.True(File.Exists(Path.Combine(first.Factory.DataDirectory, "strim.db")));
      Assert.True(File.Exists(Path.Combine(second.Factory.DataDirectory, "strim.db")));
    }
    finally
    {
      first.Dispose();
      second.Dispose();
    }

    foreach (var host in new[] { first, second })
    {
      Assert.False(Directory.Exists(host.Factory.DataDirectory), host.Factory.DataDirectory);
      using var http = new HttpClient { BaseAddress = host.BaseAddress };
      await Assert.ThrowsAsync<HttpRequestException>(() => http.GetAsync("/app.html"));
    }
  }
}
