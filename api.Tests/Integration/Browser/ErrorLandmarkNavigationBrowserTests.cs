using Api.Services;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Api.Tests.Integration.Browser;

[Trait("Category", "Browser")]
public sealed class ErrorLandmarkNavigationBrowserTests
{
  [BrowserFact]
  public Task TechnicalDifficulties_PreservesLandmarksAndKeyboardNavigation() =>
    CheckNavigationAsync("500.html", "Something broke | Strim", "Error 500", true);

  [BrowserFact]
  public Task Unavailable_PreservesLandmarksAndKeyboardNavigation() =>
    CheckNavigationAsync("50x.html", "Strim is unavailable | Strim", "Error 503", false);

  [BrowserFact]
  public Task TooManyRequests_UsesTheRenderedHeading() => CheckRenderedHeadingAsync(429);

  [BrowserFact]
  public Task Forbidden_UsesTheRenderedHeading() => CheckRenderedHeadingAsync(403);

  private static async Task CheckNavigationAsync(string file, string title, string eyebrow, bool hasIssueLink)
  {
    using var host = new LiveStrimHost();
    await LiveBrowser.RunAsync(host, new Uri(host.BaseAddress, file), async page =>
    {
      await Expect(page).ToHaveTitleAsync(title);
      await Expect(page.Locator(".error-copy .eyebrow")).ToHaveTextAsync(eyebrow);
      await Expect(page.GetByRole(AriaRole.Banner)).ToHaveCountAsync(1);
      await Expect(page.GetByRole(AriaRole.Navigation)).ToHaveCountAsync(1);
      await Expect(page.GetByRole(AriaRole.Navigation)).ToHaveAccessibleNameAsync("Site");
      await Expect(page.GetByRole(AriaRole.Main)).ToHaveCountAsync(1);
      await Expect(page.GetByRole(AriaRole.Contentinfo)).ToHaveCountAsync(1);
      foreach (var role in new[] { AriaRole.Complementary, AriaRole.Form, AriaRole.Region, AriaRole.Search })
        await Expect(page.GetByRole(role)).ToHaveCountAsync(0);

      var links = new List<(string Name, string Href, string? Rel)>
      {
        ("Strim home", "/", null),
        ("Features", "/features.html", null),
        ("How to use", "/how-to-use.html", null),
        ("Compare", "/comparison.html", null),
        ("Open app", "/app", null),
      };
      if (hasIssueLink)
        links.Add(("open an issue on GitHub", "https://github.com/plis-labs/strim/issues", "noopener"));
      links.AddRange([
        ("Try again", "", null),
        ("Open Strim", "/app", null),
        ("Home", "/", null),
        ("GitHub", "https://github.com/plis-labs/strim", "noopener"),
      ]);

      var anchors = page.Locator("a");
      await Expect(anchors).ToHaveCountAsync(links.Count);
      await Expect(page.Locator("[tabindex], [autofocus], button, input, select, textarea, [contenteditable]")).ToHaveCountAsync(0);
      Assert.True(await page.EvaluateAsync<bool>("() => document.activeElement === document.body"));
      for (var i = 0; i < links.Count; i++)
      {
        var anchor = anchors.Nth(i);
        var (name, href, rel) = links[i];
        await Expect(anchor).ToHaveAccessibleNameAsync(name);
        Assert.Equal(href, await anchor.GetAttributeAsync("href"));
        Assert.Equal(rel, await anchor.GetAttributeAsync("rel"));
        Assert.Null(await anchor.GetAttributeAsync("target"));
        Assert.Null(await anchor.GetAttributeAsync("download"));
        await page.Keyboard.PressAsync("Tab");
        await Expect(anchor).ToBeFocusedAsync();
        Assert.True(await anchor.EvaluateAsync<bool>("a => a.matches(':focus-visible')"));
      }

      await Expect(page.Locator(".site-footer p")).ToHaveTextAsync("Free M3U playlist editor and library. Open source on GitHub.");
    }, $"{nameof(ErrorLandmarkNavigationBrowserTests)}.{Path.GetFileNameWithoutExtension(file)}");
  }

  private static async Task CheckRenderedHeadingAsync(int status)
  {
    using var host = new LiveStrimHost();
    var text = ErrorPages.For(status).Text!;
    await LiveBrowser.RunAsync(host, new Uri(host.BaseAddress, $"error/{status}"), async page =>
    {
      var main = page.GetByRole(AriaRole.Main);
      var heading = main.GetByRole(AriaRole.Heading, new() { Level = 1 });
      await Expect(main).ToHaveCountAsync(1);
      await Expect(heading).ToHaveCountAsync(1);
      await Expect(heading).ToBeVisibleAsync();
      await Expect(heading).ToHaveTextAsync(text.Heading);
      await Expect(heading).ToHaveAccessibleNameAsync(text.Heading);
      await Expect(page).ToHaveTitleAsync($"{text.Title} | Strim");
      await Expect(main.Locator(".eyebrow")).ToHaveTextAsync($"Error {text.Code}");
      await Expect(main.Locator(".lead")).ToHaveTextAsync(text.Lead);
      Assert.Null(await main.GetAttributeAsync("aria-label"));

      // The neutral 403 response inherits the unnamed landmark from 404.html.
      // The 429 response uses 50x.html and must retain its heading association.
      if (status == 403)
      {
        await Expect(main).ToHaveAccessibleNameAsync(string.Empty);
        Assert.Null(await main.GetAttributeAsync("aria-labelledby"));
        Assert.Null(await heading.GetAttributeAsync("id"));
        await Expect(page.Locator("main.site-main .error-copy h1")).ToHaveTextAsync(text.Heading);
        return;
      }

      await Expect(main).ToHaveAccessibleNameAsync(text.Heading);
      Assert.True(await heading.EvaluateAsync<bool>("""
        heading => {
          const main = heading.closest('main.site-main');
          const id = main?.getAttribute('aria-labelledby');
          return !!id && !/\s/.test(id) && heading.matches('.error-copy h1') &&
            heading.id === id && [...document.querySelectorAll('[id]')].filter(e => e.id === id).length === 1;
        }
        """));
    }, $"{nameof(ErrorLandmarkNavigationBrowserTests)}.Error{status}");
  }
}
