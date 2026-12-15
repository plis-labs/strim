using Microsoft.Playwright;

namespace Api.Tests.Integration.Browser;

/// <summary>Runs one browser test against its own live host and headless Chromium.</summary>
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
    await RunAsync(host, start(host, session), page => test(page, host, session), screenshotName, session.Cookies);
  }

  /// <summary>
  /// Opens <paramref name="start"/> on <paramref name="host"/> with the given cookies and request headers (sent with
  /// every request, as Cloudflare Access adds its token) and runs <paramref name="test"/>; the screenshot as above.
  /// </summary>
  public static async Task RunAsync(
    LiveStrimHost host,
    Uri start,
    Func<IPage, Task> test,
    string screenshotName,
    IEnumerable<LiveCookie>? cookies = null,
    IDictionary<string, string>? headers = null)
  {
    using var playwright = await Playwright.CreateAsync();
    // The executable [BrowserFact] checks; the default headless launch would use the separate headless shell instead.
    await using var browser = await playwright.Chromium.LaunchAsync(new() { ExecutablePath = playwright.Chromium.ExecutablePath });
    await using var context = await browser.NewContextAsync(new() { ExtraHTTPHeaders = headers });
    // On a loopback port other than 5000 main.js expects the split local setup and asks :5000; this host serves both.
    await context.AddInitScriptAsync("window.STRIM_API_BASE = '/api';");
    if (cookies is not null)
    {
      await context.AddCookiesAsync(cookies.Select(c => new Cookie { Name = c.Name, Value = c.Value, Domain = c.Domain, Path = c.Path }));
    }
    var page = await context.NewPageAsync();
    try
    {
      await page.GotoAsync(start.ToString());
      await test(page);
    }
    finally
    {
      await ScreenshotAsync(page, screenshotName);
    }
  }

  /// <summary>Saves a full-page screenshot <paramref name="name"/>.png, for a state in the middle of a test.</summary>
  public static async Task ScreenshotAsync(IPage page, string name)
  {
    Directory.CreateDirectory(ScreenshotFolder);
    // Finished animations, so a sheet that has just opened is shown as the user sees it a moment later.
    await page.ScreenshotAsync(new() { Path = Path.Combine(ScreenshotFolder, $"{name}.png"), FullPage = true, Animations = ScreenshotAnimations.Disabled });
  }
}
