using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Api.Tests.Integration.Browser;

/// <summary>The real editor (app.html + main.js) switches a group in headless Chromium against the live app (#661).</summary>
[Trait("Category", "Browser")]
public sealed class EditorGroupsBrowserTests
{
  [BrowserFact]
  public Task EditorShowsDisabledGroupOff() => RunAsync(async (page, _, _) =>
    await Expect(DisabledGroupSwitch(page)).Not.ToBeCheckedAsync());

  [BrowserFact]
  public Task SwitchingGroupOnPersists() => RunAsync(async (page, host, session) =>
  {
    await DisabledGroupSwitch(page).CheckAsync();
    // The editor's own Save, which sends the antiforgery token like any other change.
    await page.GetByRole(AriaRole.Button, new() { Name = "Save", Exact = true }).ClickAsync();
    await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Saved", Exact = true })).ToBeVisibleAsync();

    await page.ReloadAsync();

    await Expect(DisabledGroupSwitch(page)).ToBeCheckedAsync();
    Assert.DoesNotContain(LiveLibrarySession.DisabledGroup, await DisabledGroupsAsync(host, session));
  });

  // The row's switch is labelled with the group title, its type and the channel count.
  private static ILocator DisabledGroupSwitch(IPage page) =>
    page.GetByRole(AriaRole.Switch, new() { NameRegex = new Regex($"^{Regex.Escape(LiveLibrarySession.DisabledGroup)} ") });

  // The saved playlist as the API reports it to the same signed-in user.
  private static async Task<List<string>> DisabledGroupsAsync(LiveStrimHost host, LiveLibrarySession session)
  {
    var cookies = new CookieContainer();
    foreach (var c in session.Cookies) cookies.Add(new System.Net.Cookie(c.Name, c.Value, c.Path, c.Domain));
    using var http = new HttpClient(new HttpClientHandler { CookieContainer = cookies }) { BaseAddress = host.BaseAddress };
    var playlist = await (await http.GetAsync($"/api/playlists/{session.PlaylistId}")).EnsureSuccessStatusCode()
      .Content.ReadFromJsonAsync<JsonElement>();
    return playlist.GetProperty("disabledGroups").EnumerateArray().Select(g => g.GetString()!).ToList();
  }

  private static Task RunAsync(Func<IPage, LiveStrimHost, LiveLibrarySession, Task> test, [CallerMemberName] string name = "") =>
    LiveBrowser.RunAsync(
      (host, session) => new Uri(host.BaseAddress, $"app.html#/p/{session.PlaylistId}"), test, $"{nameof(EditorGroupsBrowserTests)}.{name}");
}
