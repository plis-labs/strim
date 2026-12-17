using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Api.Tests.Integration.Browser;

[Trait("Category", "Browser")]
public sealed class ErrorLandmarkAppearanceBrowserTests
{
  [BrowserFact]
  public Task TechnicalDifficulties_LabellingPreservesAppearance() =>
    CompareAsync("500.html", "Technical difficulties. Please stand by.", ".tv-bars", ".tv-osd", "Please stand by");

  [BrowserFact]
  public Task Unavailable_LabellingPreservesAppearance() =>
    CompareAsync("50x.html", "We’ll be right back.", ".tv-card .wordmark", ".tv-card-note", "Back soon");

  private static async Task CompareAsync(string file, string expected, string decoration, string caption, string captionText)
  {
    using var host = new LiveStrimHost();
    var name = $"{nameof(ErrorLandmarkAppearanceBrowserTests)}.{Path.GetFileNameWithoutExtension(file)}";
    await LiveBrowser.RunAsync(host, new Uri(host.BaseAddress, file), async page =>
    {
      var main = page.Locator("main.site-main");
      var heading = main.Locator(".error-copy h1");
      var television = main.Locator(".tv");
      await Expect(television).ToHaveAttributeAsync("aria-hidden", "true");
      await Expect(television.Locator(decoration)).ToHaveCountAsync(1);
      await Expect(television.Locator(caption)).ToHaveTextAsync(captionText);
      await Expect(main).ToHaveAccessibleNameAsync(expected);
      var id = await heading.GetAttributeAsync("id");
      Assert.False(string.IsNullOrWhiteSpace(id));
      Assert.Equal(id, await main.GetAttributeAsync("aria-labelledby"));
      Assert.True(await page.EvaluateAsync<bool>("""
        () => ['/theme.css', '/site.css'].every(path =>
          [...document.styleSheets].some(sheet => sheet.href && new URL(sheet.href).pathname === path && sheet.cssRules.length > 0))
        """));

      foreach (var (width, height) in new[] { (390, 844), (1440, 900) })
      foreach (var scheme in new[] { ColorScheme.Light, ColorScheme.Dark })
      foreach (var motion in new[] { ReducedMotion.NoPreference, ReducedMotion.Reduce })
      {
        await page.SetViewportSizeAsync(width, height);
        await page.EmulateMediaAsync(new() { ColorScheme = scheme, ReducedMotion = motion });
        var scenario = $"{name}.{width}x{height}.{scheme}.{motion}";

        // Reconstruct the previous markup by removing only the two naming attributes.
        await main.EvaluateAsync("""
          main => {
            main.removeAttribute('aria-labelledby');
            main.querySelector('.error-copy h1').removeAttribute('id');
          }
          """);
        await Expect(main).ToHaveAccessibleNameAsync(string.Empty);
        var before = await CaptureAsync(page, $"{scenario}.before");

        await main.EvaluateAsync("""
          (main, id) => {
            main.querySelector('.error-copy h1').id = id;
            main.setAttribute('aria-labelledby', id);
          }
          """, id);
        await Expect(heading).ToBeVisibleAsync();
        await Expect(main).ToHaveAccessibleNameAsync(expected);
        var after = await CaptureAsync(page, $"{scenario}.after");
        Assert.True(before.SequenceEqual(after), $"The landmark attributes changed the rendering of {scenario}. See the paired screenshots.");
      }
    }, name);
  }

  private static async Task<byte[]> CaptureAsync(IPage page, string name)
  {
    await page.EvaluateAsync("async () => { await document.fonts.ready; }");
    var directory = Path.Combine(StrimAppFactory.RepositoryRoot(), "api.Tests", "bin", "screenshots");
    Directory.CreateDirectory(directory);
    return await page.ScreenshotAsync(new()
    {
      Path = Path.Combine(directory, $"{name}.png"),
      FullPage = true,
      Animations = ScreenshotAnimations.Disabled,
    });
  }
}
