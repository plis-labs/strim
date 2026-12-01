using Xunit;

namespace Api.Tests.Integration.Browser;

/// <summary>[BrowserFact] skips without Chromium, with the install command, unless browser tests are required (#660).</summary>
public sealed class BrowserFactTests
{
  [Fact]
  public void SkipsWithInstallCommandWhenChromiumMissing()
  {
    var reason = BrowserFactAttribute.SkipReason(chromiumInstalled: false, requirement: null);

    Assert.NotNull(reason);
    Assert.Contains("pwsh api.Tests/bin/Debug/net10.0/playwright.ps1 install chromium", reason);
  }

  [Fact]
  public void DoesNotSkipWhenRequired() =>
    Assert.Null(BrowserFactAttribute.SkipReason(chromiumInstalled: false, requirement: "required"));

  [Fact]
  public void DoesNotSkipWhenChromiumPresent() =>
    Assert.Null(BrowserFactAttribute.SkipReason(chromiumInstalled: true, requirement: null));
}
