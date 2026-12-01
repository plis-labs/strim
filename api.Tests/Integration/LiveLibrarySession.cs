using System.Net;
using System.Net.Http.Json;
using System.Text.Json;

namespace Api.Tests.Integration;

/// <summary>A cookie as a browser context takes it over.</summary>
public sealed record LiveCookie(string Name, string Value, string Domain, string Path);

/// <summary>
/// A signed-in user on a <see cref="LiveStrimHost"/> with a playlist of <see cref="TestPlaylists.Library"/>, prepared
/// through the API, so a browser test opens the Library search without signing in through the UI.
/// </summary>
public sealed record LiveLibrarySession(IReadOnlyList<LiveCookie> Cookies, Guid PlaylistId, Uri SearchAddress)
{
  public const string DisabledGroup = "Archive Films";

  public static async Task<LiveLibrarySession> CreateAsync(LiveStrimHost host)
  {
    host.Factory.UpstreamPlaylists[StrimAppFactory.UpstreamUrl] = TestPlaylists.Library;
    var cookies = new CookieContainer();
    using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = host.BaseAddress };
    var client = new ApiClient(http);
    await client.RegisterAsync("library-" + Guid.NewGuid().ToString("N")[..10]);
    var created = await client.PostAsync("/api/playlists",
      new { name = "Library list", sourceUrl = StrimAppFactory.UpstreamUrl, disabledGroups = new[] { DisabledGroup } });
    var id = (await created.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

    return new LiveLibrarySession(
      cookies.GetAllCookies().Select(c => new LiveCookie(c.Name, c.Value, c.Domain, c.Path)).ToList(),
      id,
      new Uri(host.BaseAddress, $"app.html#/p/{id}/library/search"));
  }
}
