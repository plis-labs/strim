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

  private static Task RunAsync(Func<IPage, Task> test, [CallerMemberName] string name = "") =>
    LiveBrowser.RunAsync((_, session) => session.SearchAddress, (page, _, _) => test(page), $"{nameof(LibrarySearchBrowserTests)}.{name}");
}
