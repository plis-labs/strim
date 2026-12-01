using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace Api.Tests.Integration;

/// <summary>The seeded Library session (#656) carries a browser context to the Library search without a UI sign-in.</summary>
public sealed class LiveLibrarySessionTests
{
  [Fact]
  public async Task CreateAsyncReturnsCookiesPlaylistAndSearchAddress()
  {
    using var host = new LiveStrimHost();

    var session = await LiveLibrarySession.CreateAsync(host);

    Assert.NotEqual(Guid.Empty, session.PlaylistId);
    Assert.Equal($"{host.BaseAddress}app.html#/p/{session.PlaylistId}/library/search", session.SearchAddress.ToString());
    var auth = Assert.Single(session.Cookies, c => c.Name == "strim.auth");
    Assert.Equal("127.0.0.1 /", $"{auth.Domain} {auth.Path}");
    Assert.NotEmpty(auth.Value);
  }

  [Fact]
  public void FixtureIsFictional()
  {
    var urls = Regex.Matches(TestPlaylists.Library, @"\w+://[^\s""]+").Select(m => new Uri(m.Value)).ToList();
    var groups = Regex.Matches(TestPlaylists.Library, "group-title=\"([^\"]+)\"").Select(m => m.Groups[1].Value).Distinct().ToList();

    Assert.NotEmpty(urls);
    Assert.All(urls, url => Assert.True(IsDocumentationOrTestHost(url.Host), url.Host));
    Assert.True(groups.Count >= 2, string.Join(", ", groups));
    Assert.Contains(LiveLibrarySession.DisabledGroup, groups);
  }

  [Fact]
  public async Task TitlesRouteAnswersForSeededSession()
  {
    using var host = new LiveStrimHost();
    var session = await LiveLibrarySession.CreateAsync(host);
    var client = new ApiClient(CookieClient(host, session.Cookies));
    var key = await CacheKeyAsync(client);

    Assert.Equal("Copper Lantern", await TitlesAsync(client.Http, session.PlaylistId, key + "&q=lantern"));
    Assert.Equal("", await TitlesAsync(client.Http, session.PlaylistId, key + "&q=comet"));
    Assert.Equal("Paper Comet", await TitlesAsync(client.Http, session.PlaylistId, key + "&q=comet&includeDisabled=true"));
  }

  [Fact]
  public async Task TitlesRouteNeedsTheSession()
  {
    using var host = new LiveStrimHost();
    var session = await LiveLibrarySession.CreateAsync(host);
    var key = await CacheKeyAsync(new ApiClient(CookieClient(host, session.Cookies)));
    using var anonymous = CookieClient(host, []);

    var response = await anonymous.GetAsync($"/api/playlists/{session.PlaylistId}/library/titles?{key}&q=lantern");

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  // Reserved for documentation and tests: RFC 2606 and RFC 6761 names, RFC 5737 addresses.
  private static bool IsDocumentationOrTestHost(string host) =>
    Regex.IsMatch(host, @"(^|\.)(example|test|invalid|localhost|example\.(com|net|org))$")
    || Regex.IsMatch(host, @"^(192\.0\.2|198\.51\.100|203\.0\.113)\.\d+$");

  private static HttpClient CookieClient(LiveStrimHost host, IEnumerable<LiveCookie> cookies)
  {
    var container = new CookieContainer();
    foreach (var c in cookies) container.Add(new Cookie(c.Name, c.Value, c.Path, c.Domain));
    return new HttpClient(new HttpClientHandler { CookieContainer = container }) { BaseAddress = host.BaseAddress };
  }

  // The owner's Library takes its key from analysing the playlist's source, as main.js does.
  private static async Task<string> CacheKeyAsync(ApiClient client)
  {
    var analysis = await client.PostAsync("/api/playlist/analyze", new { sourceUrl = StrimAppFactory.UpstreamUrl });
    var cacheKey = (await analysis.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cacheKey").GetString()!;
    return "cacheKey=" + Uri.EscapeDataString(cacheKey);
  }

  private static async Task<string> TitlesAsync(HttpClient http, Guid id, string query)
  {
    var body = await (await http.GetAsync($"/api/playlists/{id}/library/titles?{query}")).EnsureSuccessStatusCode()
      .Content.ReadFromJsonAsync<JsonElement>();
    return string.Join(", ", body.GetProperty("titles").EnumerateArray().Select(t => t.GetProperty("title").GetString()));
  }
}
