using Microsoft.Playwright;

namespace Api.Tests.Integration.Browser;

/// <summary>Runs one browser test against its own live host, seeded session and headless Chromium.</summary>
internal static class LiveBrowser
{
  private static readonly string ScreenshotFolder = Path.Combine(StrimAppFactory.RepositoryRoot(), "api.Tests", "bin", "screenshots");

  /// <summary>
  /// Opens the address <paramref name="start"/> picks for the session and runs <paramref name="test"/>; the full-page
  /// screenshot <paramref name="screenshotName"/>.png is saved at the end, also on failure.
  /// </summary>
  public static async Task RunAsync(
    Func<LiveStrimHost, LiveLibrarySession, Uri> start,
    Func<IPage, LiveStrimHost, LiveLibrarySession, Task> test,
    string screenshotName)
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
      await page.GotoAsync(start(host, session).ToString());
      await test(page, host, session);
    }
    finally
    {
      Directory.CreateDirectory(ScreenshotFolder);
      await page.ScreenshotAsync(new() { Path = Path.Combine(ScreenshotFolder, $"{screenshotName}.png"), FullPage = true });
    }
  }
}
