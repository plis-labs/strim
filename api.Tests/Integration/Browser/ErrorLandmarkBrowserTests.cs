using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Api.Tests.Integration.Browser;

[Trait("Category", "Browser")]
public sealed class ErrorLandmarkBrowserTests
{
  [BrowserFact]
  public Task TechnicalDifficulties_MainFollowsTheVisibleHeading() =>
    CheckAsync("500.html", 500, "Technical difficulties. Please stand by.");

  [BrowserFact]
  public Task Unavailable_MainFollowsTheVisibleHeading() =>
    CheckAsync("50x.html", 503, "We’ll be right back.");

  private static async Task CheckAsync(string file, int status, string expected)
  {
    using var host = new LiveStrimHost();
    await LiveBrowser.RunAsync(host, new Uri(host.BaseAddress, file), async page =>
    {
      var main = page.GetByRole(AriaRole.Main);
      var heading = page.Locator("main.site-main .error-copy h1");
      await Expect(page.Locator("main")).ToHaveCountAsync(1);
      await Expect(main).ToHaveCountAsync(1);
      await Expect(main).ToHaveAccessibleNameAsync(expected);
      await Expect(page.Locator("h1")).ToHaveCountAsync(1);
      await Expect(heading).ToBeVisibleAsync();
      await Expect(heading).ToHaveTextAsync(expected);
      await Expect(main.GetByRole(AriaRole.Heading, new() { Level = 1, Name = expected, Exact = true })).ToHaveCountAsync(1);
      await Expect(main.Locator(".tv")).ToHaveAttributeAsync("aria-hidden", "true");
      await Expect(page.Locator("main[aria-label], main[tabindex], h1[tabindex], [autofocus]")).ToHaveCountAsync(0);

      var reference = await main.GetAttributeAsync("aria-labelledby");
      Assert.NotNull(reference);
      Assert.Matches(@"^\S+$", reference);
      Assert.Equal(reference, await heading.GetAttributeAsync("id"));
      Assert.True(await heading.EvaluateAsync<bool>("""
        h1 => {
          const targets = [...document.querySelectorAll('[id]')].filter(element => element.id === h1.id);
          return targets.length === 1 && targets[0] === h1;
        }
        """));

      const string changed = "Temporary heading for the landmark test.";
      await heading.EvaluateAsync("(h1, text) => { h1.textContent = text; }", changed);
      await Expect(main).ToHaveAccessibleNameAsync(changed);

      // Retry the actual error response at the same nested address, including its query.
      var address = new Uri(host.BaseAddress, $"error/{status}?retry=1").AbsoluteUri;
      var initial = await page.GotoAsync(address);
      Assert.NotNull(initial);
      Assert.Equal(status, initial.Status);
      await Expect(main).ToHaveAccessibleNameAsync(expected);
      var retry = main.GetByRole(AriaRole.Link, new() { Name = "Try again", Exact = true });
      Assert.Equal(string.Empty, await retry.GetAttributeAsync("href"));
      await Expect(main.GetByRole(AriaRole.Link, new() { Name = "Open Strim", Exact = true })).ToHaveAttributeAsync("href", "/app");
      await Expect(main.GetByRole(AriaRole.Link, new() { Name = "Home", Exact = true })).ToHaveAttributeAsync("href", "/");

      var response = await page.RunAndWaitForResponseAsync(
        () => retry.ClickAsync(), r => r.Request.IsNavigationRequest && r.Url == address);
      Assert.Equal(status, response.Status);
      await page.WaitForLoadStateAsync(LoadState.DOMContentLoaded);
      await Expect(page).ToHaveURLAsync(address);
      await Expect(main).ToHaveCountAsync(1);
      await Expect(main).ToHaveAccessibleNameAsync(expected);
      await Expect(heading).ToHaveTextAsync(expected);
      Assert.Equal(reference, await main.GetAttributeAsync("aria-labelledby"));
      Assert.Equal(reference, await heading.GetAttributeAsync("id"));
    }, $"{nameof(ErrorLandmarkBrowserTests)}.Error{status}");
  }
}
