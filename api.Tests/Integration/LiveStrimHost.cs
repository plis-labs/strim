using System.Net;
using Microsoft.AspNetCore.Hosting;

namespace Api.Tests.Integration;

/// <summary>
/// Runs the real app with the real pages on Kestrel at 127.0.0.1 on a free port, so a real browser can reach it.
/// Database, cache and stubbed upstream are those of <see cref="StrimAppFactory"/>.
/// </summary>
public sealed class LiveStrimHost : IDisposable
{
  /// <param name="configure">Extra host configuration, for example the Cloudflare Access settings and a certs stub.</param>
  public LiveStrimHost(Action<IWebHostBuilder>? configure = null)
  {
    Factory = new() { WebRoot = StrimAppFactory.RepositoryRoot(), Configure = configure };
    Factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
    Factory.StartServer();
    BaseAddress = Factory.ClientOptions.BaseAddress;
  }

  public StrimAppFactory Factory { get; }

  /// <summary>The address the app listens on, for example http://127.0.0.1:54321/.</summary>
  public Uri BaseAddress { get; }

  /// <summary>A client of the app that sends the given cookies, for example those of a <see cref="LiveLibrarySession"/>.</summary>
  public HttpClient CookieClient(IEnumerable<LiveCookie> cookies)
  {
    var container = new CookieContainer();
    foreach (var c in cookies) container.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain));
    return new HttpClient(new HttpClientHandler { CookieContainer = container }) { BaseAddress = BaseAddress };
  }

  public void Dispose() => Factory.Dispose();
}
