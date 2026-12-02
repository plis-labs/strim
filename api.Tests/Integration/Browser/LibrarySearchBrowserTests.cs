using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Api.Tests.Integration.Browser;

/// <summary>The real Library search page (app.html + library.js) in headless Chromium against the live app (#660).</summary>
[Trait("Category", "Browser")]
public sealed class LibrarySearchBrowserTests
{
  private static readonly string ScreenshotFolder = Path.Combine(StrimAppFactory.RepositoryRoot(), "api.Tests", "bin", "screenshots");

  [BrowserFact]
  public Task SearchShowsMatchingTitle() => RunAsync(async page =>
  {
    await SearchInput(page).FillAsync("Copper Lantern");

    await Expect(Results(page)).ToContainTextAsync("Copper Lantern");
  });

  [BrowserFact]
  public Task SearchLeavesOutDisabledGroup() => RunAsync(async page =>
  {
    await SearchInput(page).FillAsync("Paper Comet");

    // The answer for this query is in once the status counts the title of the switched-off group.
    await Expect(page.Locator(".lib-status[role=status]")).ToContainTextAsync("1 more in switched-off groups");
    await Expect(Results(page)).Not.ToContainTextAsync("Paper Comet");
  });

  [BrowserFact]
  public Task TypeChipNarrowsResults() => RunAsync(async page =>
  {
    // "ar" matches the film "The Quiet Orchard" and the series "Salt Marsh Station".
    await SearchInput(page).FillAsync("ar");
    await Expect(Results(page).Locator("section.lib-sec[data-type=Movies]")).ToContainTextAsync("The Quiet Orchard");
    // The Groups tab has a Series chip of its own.
    var series = page.Locator(".library-search .lib-chip[data-value=series]");

    await series.ClickAsync();

    await Expect(series).ToHaveAttributeAsync("aria-pressed", "true");
    await Expect(Results(page)).Not.ToContainTextAsync("The Quiet Orchard");
    await Expect(Results(page)).ToContainTextAsync("Salt Marsh Station");
    await Expect(Results(page).Locator("section.lib-sec:not([data-type=Series])")).ToHaveCountAsync(0);
  });

  [BrowserFact]
  public Task SearchQueryLandsInAddress() => RunAsync(async page =>
  {
    await SearchInput(page).FillAsync("Copper");

    await Expect(page).ToHaveURLAsync(new Regex(@"[?&]q=Copper(&|$)"));
  });

  // The Home tab has a .lib-search field of its own; this is the one of the Search tab.
  private static ILocator SearchInput(IPage page) => page.Locator(".library-search .lib-search input[type=search]");

  private static ILocator Results(IPage page) => page.Locator("[role=region][aria-label=\"Search results\"]");

  // Each test owns its host, session and browser; the full-page screenshot is saved at the end, also on failure.
  private static async Task RunAsync(Func<IPage, Task> test, [CallerMemberName] string name = "")
  {
    using var host = new LiveStrimHost();
    var session = await LiveLibrarySession.CreateAsync(host);
    using var playwright = await Playwright.CreateAsync();
    // The executable [BrowserFact] checks; the default headless launch would use the separate headless shell instead.
    await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = playwright.Chromium.ExecutablePath });
    await using var context = await browser.NewContextAsync();
    // On a loopback port other than 5000 main.js expects the split local setup and asks :5000; this host serves both.
    await context.AddInitScriptAsync("window.STRIM_API_BASE = '/api';");
    await context.AddCookiesAsync(session.Cookies.Select(c => new Cookie { Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path }));
    var page = await context.NewPageAsync();
    try
    {
      await page.GotoAsync(session.SearchAddress.ToString());
      await test(page);
    }
    finally
    {
      Directory.CreateDirectory(ScreenshotFolder);
      await page.ScreenshotAsync(new() { Path = Path.Combine(ScreenshotFolder, $"{nameof(LibrarySearchBrowserTests)}.{name}.png"), FullPage = true });
    }
  }
}
