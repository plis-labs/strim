using Microsoft.Playwright;
using Xunit;

namespace Api.Tests.Integration.Browser;

/// <summary>
/// A test that drives Chromium through Playwright. It skips when Chromium is not installed, so a fresh checkout stays
/// green, unless <c>STRIM_BROWSER_TESTS=required</c> is set (CI): then a missing Chromium fails the test.
/// </summary>
public sealed class BrowserFactAttribute : FactAttribute
{
  public const string RequiredVariable = "STRIM_BROWSER_TESTS";
  public const string InstallCommand = "pwsh api.Tests/bin/Debug/net10.0/playwright.ps1 install chromium";

  // The browser tests launch this executable. Asking the Playwright driver for its path starts a process, so the
  // answer is kept for the whole run.
  private static readonly Lazy<bool> ChromiumInstalled = new(() =>
  {
    using var playwright = Playwright.CreateAsync().GetAwaiter().GetResult();
    return File.Exists(playwright.Chromium.ExecutablePath);
  });

  public BrowserFactAttribute() =>
    Skip = SkipReason(ChromiumInstalled.Value, Environment.GetEnvironmentVariable(RequiredVariable));

  /// <summary>The reason to skip, or null to run: never skips when <paramref name="requirement"/> is "required".</summary>
  public static string? SkipReason(bool chromiumInstalled, string? requirement)
  {
    if (string.Equals(requirement, "required", StringComparison.OrdinalIgnoreCase) || chromiumInstalled) return null;
    return $"Chromium for Playwright is not installed. Install it with: {InstallCommand}";
  }
}
