using System.Net;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using Api.Configuration;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using Xunit;
using static Microsoft.Playwright.Assertions;

namespace Api.Tests.Integration.Browser;

/// <summary>
/// The Sign in sheet of the real app for a person who arrives through Cloudflare Access (#631): the welcome view, the
/// connect view, the 409 answer and a visitor without Access. Chromium sends the signed token with every request, as
/// Cloudflare does in front of the app.
/// </summary>
[Trait("Category", "Browser")]
public sealed class AccessSignUpBrowserTests
{
  private const string Password = "Correct-Horse-1";

  [BrowserFact]
  public Task Welcome_ContinueCreatesTheAccountAndWelcomes() => RunAsync("anna@example.test", async (page, _) =>
  {
    await SignInButton(page).ClickAsync();
    await Expect(Title(page)).ToHaveTextAsync("Welcome to Strim");
    await Expect(Sheet(page)).ToContainTextAsync("You are signed in with Cloudflare");
    await Expect(Sheet(page).Locator("input[type=password]")).ToHaveCountAsync(0);
    await Expect(Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Create account", Exact = true })).ToHaveCountAsync(0);
    await LiveBrowser.ScreenshotAsync(page, $"{nameof(AccessSignUpBrowserTests)}.WelcomeView");

    await Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Continue as anna@example.test" }).ClickAsync();

    await Expect(page.Locator(".toast")).ToHaveTextAsync("Welcome to Strim");
    await Expect(Sheet(page)).Not.ToBeVisibleAsync();
    // The display name is the part of the email before the @.
    await Expect(page.Locator("#account-button")).ToHaveAttributeAsync("aria-label", "Account: anna");
  });

  [BrowserFact]
  public Task Connect_SwitchesViews_AndSignInLinksTheExistingAccount() => RunAsync("ben@example.test", async (page, host) =>
  {
    using (var setup = Http(host)) await new ApiClient(setup).RegisterAsync("ben", Password);
    await SignInButton(page).ClickAsync();

    await Sheet(page).GetByRole(AriaRole.Button, new() { Name = "I already have a Strim account" }).ClickAsync();
    await Expect(Title(page)).ToHaveTextAsync("Sign in");
    await Expect(Sheet(page)).ToContainTextAsync("One last sign-in");
    await Expect(Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Create account", Exact = true })).ToHaveCountAsync(0);
    await LiveBrowser.ScreenshotAsync(page, $"{nameof(AccessSignUpBrowserTests)}.ConnectView");

    await Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Create a new account instead" }).ClickAsync();
    await Expect(Title(page)).ToHaveTextAsync("Welcome to Strim");
    await Sheet(page).GetByRole(AriaRole.Button, new() { Name = "I already have a Strim account" }).ClickAsync();

    // The sheet moves the focus to the user name shortly after it is drawn; typing earlier would land in the wrong field.
    var userName = Sheet(page).GetByLabel("Username or email");
    await Expect(userName).ToBeFocusedAsync();
    await userName.FillAsync("ben");
    await Sheet(page).GetByLabel("Password").FillAsync(Password);
    await Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Sign in and connect" }).ClickAsync();

    await Expect(page.Locator(".toast")).ToHaveTextAsync("Connected. Next time Strim opens straight away");
    await Expect(Sheet(page)).Not.ToBeVisibleAsync();
    // The token alone, without the session cookie, now signs in the connected account.
    using var http = Http(host);
    http.DefaultRequestHeaders.Add(CloudflareAccess.TokenHeader, Token("ben@example.test"));
    var me = await http.GetFromJsonAsync<Me>("/api/auth/me");
    Assert.Equal("ben", me!.UserName);
  });

  [BrowserFact]
  public Task Conflict_ShowsTheServerMessage_AndOpensTheConnectView() => RunAsync("cara@example.test", async (page, host) =>
  {
    // Another account already uses the email as its user name, so the server answers 409.
    using (var setup = Http(host)) await new ApiClient(setup).RegisterAsync("cara@example.test", Password);
    await SignInButton(page).ClickAsync();

    await Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Continue as cara@example.test" }).ClickAsync();

    await Expect(page.Locator(".toast.error")).ToContainTextAsync("An account with this name already exists.");
    await Expect(Title(page)).ToHaveTextAsync("Sign in");
    await Expect(Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Sign in and connect" })).ToBeVisibleAsync();
    // Nothing was linked: the token alone still signs nobody in.
    using var http = Http(host);
    http.DefaultRequestHeaders.Add(CloudflareAccess.TokenHeader, Token("cara@example.test"));
    Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/auth/me")).StatusCode);
  });

  [BrowserFact]
  public Task NoAccess_KeepsThePasswordSheet() => RunAsync(null, async (page, _) =>
  {
    await SignInButton(page).ClickAsync();

    await Expect(Title(page)).ToHaveTextAsync("Sign in");
    await Expect(Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true })).ToBeVisibleAsync();
    await Expect(Sheet(page).GetByRole(AriaRole.Button, new() { Name = "Create account", Exact = true })).ToBeVisibleAsync();
    await Expect(Sheet(page)).Not.ToContainTextAsync("Cloudflare");
    await Expect(Sheet(page)).Not.ToContainTextAsync("Continue as");
  });

  private static ILocator SignInButton(IPage page) => page.Locator("#account-button");

  private static ILocator Sheet(IPage page) => page.Locator("#account-dialog");

  private static ILocator Title(IPage page) => page.Locator("#account-title");

  private static HttpClient Http(LiveStrimHost host) => new() { BaseAddress = host.BaseAddress };

  // One subject per email, so each test has its own unlinked Access identity.
  private static string Token(string email) => CloudflareAccessSignInTests.Token($"sub-{email}", email: email);

  /// <summary>Cloudflare Access configured, with the test signing key behind the stubbed certs endpoint.</summary>
  private static void WithAccess(IWebHostBuilder builder)
  {
    builder.UseSetting("CF_ACCESS_TEAM_DOMAIN", CloudflareAccessSignInTests.TeamDomain);
    builder.UseSetting("CF_ACCESS_AUD", CloudflareAccessSignInTests.Audience);
    builder.ConfigureTestServices(services => services.AddHttpClient(CloudflareAccess.HttpClientName)
      .ConfigurePrimaryHttpMessageHandler(() => new CloudflareAccessSignInTests.CertsStub()));
  }

  /// <summary>Opens the editor's start page with the Access token of <paramref name="email"/>, or none when null.</summary>
  private static async Task RunAsync(string? email, Func<IPage, LiveStrimHost, Task> test, [CallerMemberName] string name = "")
  {
    using var host = new LiveStrimHost(WithAccess);
    var headers = email is null ? null : new Dictionary<string, string> { [CloudflareAccess.TokenHeader] = Token(email) };
    await LiveBrowser.RunAsync(
      host, new Uri(host.BaseAddress, "app.html"), page => test(page, host), $"{nameof(AccessSignUpBrowserTests)}.{name}", headers: headers);
  }

  private sealed record Me(string UserName);
}
