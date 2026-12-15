using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Api.Configuration;
using Api.Data;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Xunit;

namespace Api.Tests.Integration;

/// <summary>Sign-in through a signed Cloudflare Access token, verified against a stubbed certs endpoint.</summary>
public class CloudflareAccessSignInTests : IClassFixture<StrimAppFactory>
{
  internal const string TeamDomain = "team.example.test";
  internal const string Audience = "test-aud";
  private const string CertsUrl = $"https://{TeamDomain}/cdn-cgi/access/certs";

  private static readonly RsaSecurityKey SigningKey = new(RSA.Create(2048)) { KeyId = "test-key" };
  private static readonly RsaSecurityKey OtherKey = new(RSA.Create(2048)) { KeyId = "test-key" };

  private readonly StrimAppFactory _factory;
  private readonly WebApplicationFactory<Program> _app;

  public CloudflareAccessSignInTests(StrimAppFactory factory)
  {
    _factory = factory;
    _app = factory.WithWebHostBuilder(builder =>
    {
      builder.UseSetting("CF_ACCESS_TEAM_DOMAIN", TeamDomain);
      builder.UseSetting("CF_ACCESS_AUD", Audience);
      builder.ConfigureTestServices(services => services.AddHttpClient(CloudflareAccess.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new CertsStub()));
    });
  }

  [Fact]
  public async Task NotConfigured_AValidLookingToken_SignsNobodyIn()
  {
    await LinkedUserAsync("not-configured", "sub-off");
    var client = Client(_factory, Token("sub-off"));
    Assert.Equal(HttpStatusCode.Unauthorized, (await client.Http.GetAsync("/api/auth/me")).StatusCode);
  }

  [Fact]
  public async Task ValidToken_OfALinkedSubject_SignsThatAccountIn()
  {
    await LinkedUserAsync("linked", "sub-linked");
    var client = Client(_app, Token("sub-linked"));

    var me = await client.Http.GetAsync("/api/auth/me");

    Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    Assert.Equal("linked", (await me.Content.ReadFromJsonAsync<UserResponse>())!.UserName);
    Assert.Contains(me.Headers.GetValues("Set-Cookie"), c => c.StartsWith("strim.auth="));
  }

  [Fact]
  public async Task ValidToken_OfALinkedSubject_NamesAccessAsTheSignInMethod_AlsoAfterTheSecurityStampRefresh()
  {
    await LinkedUserAsync("linked-method", "sub-method");
    // A zero interval makes Identity rebuild the session's principal on every request, as it does after 30 minutes.
    var app = _app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
      services.Configure<SecurityStampValidatorOptions>(o => o.ValidationInterval = TimeSpan.Zero)));
    var client = Client(app, Token("sub-method"));

    var first = await client.Http.GetFromJsonAsync<JsonElement>("/api/auth/me");
    var next = await client.Http.GetFromJsonAsync<JsonElement>("/api/auth/me");

    Assert.Equal("access", first.GetProperty("signIn").GetProperty("method").GetString());
    Assert.Equal("access", next.GetProperty("signIn").GetProperty("method").GetString());
  }

  public static TheoryData<string> InvalidTokens => new() { "signature", "audience", "issuer", "expired", "no-email" };

  [Theory]
  [MemberData(nameof(InvalidTokens))]
  public async Task InvalidToken_SignsNobodyIn(string fault)
  {
    await LinkedUserAsync($"invalid-{fault}", $"sub-{fault}");
    var token = fault switch
    {
      "signature" => Token($"sub-{fault}", key: OtherKey),
      "audience" => Token($"sub-{fault}", audience: "other-aud"),
      "issuer" => Token($"sub-{fault}", issuer: "https://other.example.test"),
      "expired" => Token($"sub-{fault}", expires: DateTime.UtcNow.AddMinutes(-5)),
      _ => Token($"sub-{fault}", email: null),
    };
    var client = Client(_app, token);

    var me = await client.Http.GetAsync("/api/auth/me");

    Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    Assert.False(me.Headers.Contains("Set-Cookie"));
  }

  [Fact]
  public async Task PlainEmailHeader_WithoutToken_SignsNobodyIn()
  {
    using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
    request.Headers.Add("Cf-Access-Authenticated-User-Email", "person@example.test");

    Assert.Equal(HttpStatusCode.Unauthorized, (await Client(_app, null).Http.SendAsync(request)).StatusCode);
  }

  [Fact]
  public async Task UnlinkedSubject_IsLinkedByAPasswordLogin()
  {
    await Client(_app, null).RegisterAsync("to-link");
    var client = Client(_app, Token("sub-new"));
    Assert.Equal(HttpStatusCode.Unauthorized, (await client.Http.GetAsync("/api/auth/me")).StatusCode);

    (await client.PostAsync("/api/auth/login", new { userName = "to-link", password = "Correct-Horse-1" })).EnsureSuccessStatusCode();

    var me = await Client(_app, Token("sub-new")).Http.GetFromJsonAsync<UserResponse>("/api/auth/me");
    Assert.Equal("to-link", me!.UserName);
  }

  [Fact]
  public async Task UnlinkedSubject_IsLinkedByRegistration()
  {
    await Client(_app, Token("sub-register")).RegisterAsync("registered-linked");

    var me = await Client(_app, Token("sub-register")).Http.GetFromJsonAsync<UserResponse>("/api/auth/me");
    Assert.Equal("registered-linked", me!.UserName);
  }

  [Fact]
  public async Task UnlinkedSubject_IsLinkedByAnExternalSignIn()
  {
    var app = _app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
      services.AddSingleton<IStartupFilter, ExternalSignInTests.ExternalSignInStartupFilter>()));
    var client = Client(app, Token("sub-external"));
    (await client.Http.GetAsync($"{ExternalSignInTests.SignInPath}?key=key-access&email=external@example.test")).EnsureSuccessStatusCode();
    Assert.Equal(HttpStatusCode.Redirect, (await client.Http.GetAsync("/api/auth/external-callback?returnUrl=/app")).StatusCode);

    var me = await Client(app, Token("sub-external")).Http.GetFromJsonAsync<UserResponse>("/api/auth/me");
    Assert.Equal("external@example.test", me!.Email);
  }

  public static TheoryData<string> CertsFailures => new() { "timeout", "unreachable" };

  [Theory]
  [MemberData(nameof(CertsFailures))]
  public async Task CertsFailure_SignsNobodyIn_WithoutAnError(string failure)
  {
    Exception error = failure == "timeout" ? new TaskCanceledException() : new HttpRequestException("unreachable");
    var app = _factory.WithWebHostBuilder(builder =>
    {
      builder.UseSetting("CF_ACCESS_TEAM_DOMAIN", TeamDomain);
      builder.UseSetting("CF_ACCESS_AUD", Audience);
      builder.ConfigureTestServices(services => services.AddHttpClient(CloudflareAccess.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => new FailingCerts(error)));
    });

    Assert.Equal(HttpStatusCode.Unauthorized, (await Client(app, Token("sub-certs")).Http.GetAsync("/api/auth/me")).StatusCode);
  }

  // A page's first load sends several requests at once; those that arrive while the first fetches the certs must
  // wait for its keys instead of failing (the welcome view of #631 did not show on the first load after a start).
  [Fact]
  public async Task RequestsDuringTheFirstCertsFetch_WaitForItsKeys()
  {
    var certs = new HeldCerts();
    var app = _factory.WithWebHostBuilder(builder =>
    {
      builder.UseSetting("CF_ACCESS_TEAM_DOMAIN", TeamDomain);
      builder.UseSetting("CF_ACCESS_AUD", Audience);
      builder.ConfigureTestServices(services => services.AddHttpClient(CloudflareAccess.HttpClientName)
        .ConfigurePrimaryHttpMessageHandler(() => certs));
    });
    var token = Token("sub-concurrent", email: "concurrent@example.test");

    var first = AccessAsync(Client(app, token));
    await certs.Requested.Task.WaitAsync(TimeSpan.FromSeconds(30));
    var others = Enumerable.Range(0, 3).Select(_ => AccessAsync(Client(app, token))).ToList();
    // The others are under way before the certs answer.
    await Task.Delay(200);
    certs.Answer.SetResult();
    var answers = await Task.WhenAll(others.Prepend(first));

    Assert.All(answers, a => Assert.True(a.AccessLinkPending));
  }

  [Fact]
  public async Task SessionOfAnotherAccount_IsReplacedByTheLinkedAccount()
  {
    await LinkedUserAsync("user-b", "sub-b");
    var client = Client(_app, null);
    await client.RegisterAsync("user-a");
    client.Http.DefaultRequestHeaders.Add(CloudflareAccess.TokenHeader, Token("sub-b"));

    var me = await client.Http.GetFromJsonAsync<UserResponse>("/api/auth/me");

    Assert.Equal("user-b", me!.UserName);
  }

  [Fact]
  public async Task ShareRoute_WorksWithoutAnyToken()
  {
    var owner = Client(_app, null);
    await owner.RegisterAsync("access-sharer");
    var created = await owner.PostAsync("/api/playlists", new { name = "Shared", sourceUrl = StrimAppFactory.UpstreamUrl, disabledGroups = Array.Empty<string>() });
    var playlist = (await created.Content.ReadFromJsonAsync<PlaylistDto>())!;

    var text = await _app.CreateClient().GetStringAsync($"/api/playlists/{playlist.Id}/share/{playlist.ShareCode}");

    Assert.Contains("ARD", text);
  }

  [Fact]
  public async Task ConnectHint_OnlyForAValidUnlinkedUserToken()
  {
    await LinkedUserAsync("hint-linked", "sub-hint-linked");

    var pending = await AccessAsync(Client(_app, Token("sub-hint", email: "anna@example.test")));
    Assert.True(pending.Active);
    Assert.True(pending.AccessLinkPending);
    Assert.Equal("anna@example.test", pending.AccessEmail);

    foreach (var client in new[]
    {
      Client(_factory, Token("sub-hint")),
      Client(_app, Token("sub-hint", audience: "other-aud")),
      Client(_app, Token("sub-hint-linked")),
    })
    {
      var state = await AccessAsync(client);
      Assert.False(state.AccessLinkPending);
      Assert.Null(state.AccessEmail);
    }
    Assert.False((await AccessAsync(Client(_factory, null))).Active);
  }

  private const string AccessRegister = "/api/auth/access/register";

  [Fact]
  public async Task AccessRegister_CreatesAPasswordlessLinkedAccount_AndSignsItIn()
  {
    var email = "new.person@example.test";
    var client = Client(_app, Token("sub-signup", email: email));

    var response = await client.PostAsync(AccessRegister);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith("strim.auth="));
    using (var scope = _app.Services.CreateScope())
    {
      var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
      var user = await users.FindByNameAsync(email);
      Assert.NotNull(user);
      Assert.Equal(email, user.Email);
      Assert.Null(user.PasswordHash);
      Assert.True(user.LockoutEnabled);
      var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
      Assert.Equal("new.person", db.Entry(user).Property<string?>(AppDbContext.DisplayNameProperty).CurrentValue);
      var login = Assert.Single(await users.GetLoginsAsync(user));
      Assert.Equal((CloudflareAccess.LoginProvider, "sub-signup"), (login.LoginProvider, login.ProviderKey));
    }

    // The session cookie alone signs the new account in: without the token the Access middleware cannot.
    client.Http.DefaultRequestHeaders.Remove(CloudflareAccess.TokenHeader);
    var me = await client.Http.GetFromJsonAsync<JsonElement>("/api/auth/me");
    Assert.Equal(email, me.GetProperty("userName").GetString());
    Assert.Equal("access", me.GetProperty("signIn").GetProperty("method").GetString());

    var again = await Client(_app, Token("sub-signup", email: email)).PostAsync(AccessRegister);
    Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    Assert.Equal(1, await UserCountAsync(email));
  }

  [Fact]
  public async Task AccessRegister_TakenUserName_Conflicts_AndLeavesTheOtherAccountUntouched()
  {
    var email = "taken@example.test";
    using (var scope = _app.Services.CreateScope())
    {
      var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
      Assert.True((await users.CreateAsync(new IdentityUser { UserName = email, Email = email }, "Correct-Horse-1")).Succeeded);
    }

    var response = await Client(_app, Token("sub-taken", email: email)).PostAsync(AccessRegister);

    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Contains("I already have a Strim account", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
    Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith("strim.auth=")));
    Assert.Equal(1, await UserCountAsync(email));
    using (var scope = _app.Services.CreateScope())
    {
      var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
      Assert.Empty(await users.GetLoginsAsync((await users.FindByNameAsync(email))!));
      Assert.Null(await users.FindByLoginAsync(CloudflareAccess.LoginProvider, "sub-taken"));
    }
  }

  [Fact]
  public async Task AccessRegister_EmailOfAnotherAccount_CreatesANewAccount_AndLeavesTheOtherOneUntouched()
  {
    var email = "shared.address@example.test";
    string otherId;
    using (var scope = _app.Services.CreateScope())
    {
      var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
      var other = new IdentityUser { UserName = "other-name", Email = email };
      Assert.True((await users.CreateAsync(other, "Correct-Horse-1")).Succeeded);
      Assert.True((await users.AddLoginAsync(other, new UserLoginInfo("github", "gh-other", "GitHub"))).Succeeded);
      otherId = other.Id;
    }
    var client = Client(_app, Token("sub-shared", email: email));

    var response = await client.PostAsync(AccessRegister);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    using (var scope = _app.Services.CreateScope())
    {
      var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
      var created = (await users.FindByLoginAsync(CloudflareAccess.LoginProvider, "sub-shared"))!;
      Assert.NotEqual(otherId, created.Id);
      Assert.Equal(email, created.UserName);
      var otherLogin = Assert.Single(await users.GetLoginsAsync((await users.FindByIdAsync(otherId))!));
      Assert.Equal(("github", "gh-other"), (otherLogin.LoginProvider, otherLogin.ProviderKey));
    }
    client.Http.DefaultRequestHeaders.Remove(CloudflareAccess.TokenHeader);
    var me = await client.Http.GetFromJsonAsync<JsonElement>("/api/auth/me");
    // The other account is "other-name", so this session belongs to the new account.
    Assert.Equal(email, me.GetProperty("userName").GetString());
  }

  [Fact]
  public async Task AccessRegister_LinkFails_Answers500_WithNoUserLoginOrSession()
  {
    var email = "link-fails@example.test";
    using (var scope = _app.Services.CreateScope())
    {
      // The database refuses this one login, after the user row of the same request has been written.
      await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync(
        "CREATE TRIGGER IF NOT EXISTS fail_link BEFORE INSERT ON AspNetUserLogins WHEN NEW.ProviderKey = 'sub-link-fails' " +
        "BEGIN SELECT RAISE(ABORT, 'link failed'); END;");
    }

    var response = await Client(_app, Token("sub-link-fails", email: email)).PostAsync(AccessRegister);

    Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    Assert.False(response.Headers.Contains("Set-Cookie") && response.Headers.GetValues("Set-Cookie").Any(c => c.StartsWith("strim.auth=")));
    Assert.Equal(0, await UserCountAsync(email));
    using var check = _app.Services.CreateScope();
    Assert.Null(await check.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByLoginAsync(CloudflareAccess.LoginProvider, "sub-link-fails"));
  }

  [Fact]
  public async Task AccessRegister_ConcurrentRequests_CreateOneUser_AndTheOtherConflicts()
  {
    var email = "race@example.test";
    var requests = Enumerable.Range(0, 4)
      .Select(i => Client(_app, Token($"sub-race-{i}", email: email)).PostAsync(AccessRegister));

    var statuses = (await Task.WhenAll(requests)).Select(r => r.StatusCode).ToArray();

    Assert.Single(statuses, HttpStatusCode.OK);
    Assert.All(statuses.Where(s => s != HttpStatusCode.OK), s => Assert.Equal(HttpStatusCode.Conflict, s));
    Assert.Equal(1, await UserCountAsync(email));
  }

  [Fact]
  public async Task AccessRegister_AcceptsAnApostropheInTheVerifiedEmail_PasswordRegistrationStillRefusesIt()
  {
    var email = "o'neil@example.test";

    var response = await Client(_app, Token("sub-apostrophe", email: email)).PostAsync(AccessRegister);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal(1, await UserCountAsync(email));
    var password = await Client(_app, null).PostAsync("/api/auth/register", new { userName = "o'brien", password = "Correct-Horse-1" });
    Assert.Equal(HttpStatusCode.BadRequest, password.StatusCode);
  }

  [Fact]
  public async Task AccessOnlyAccount_IsNotLinkedToAnotherProvider()
  {
    var app = _app.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
      services.AddSingleton<IStartupFilter, ExternalSignInTests.ExternalSignInStartupFilter>()));
    var client = Client(app, Token("sub-access-only", email: "access-only@example.test"));
    (await client.PostAsync(AccessRegister)).EnsureSuccessStatusCode();

    (await client.Http.GetAsync($"{ExternalSignInTests.SignInPath}?key=key-access-only&email=other@example.test")).EnsureSuccessStatusCode();
    var callback = await client.Http.GetAsync("/api/auth/external-callback?returnUrl=/app");

    Assert.EndsWith("?auth=failed", callback.Headers.Location!.OriginalString);
    using var scope = app.Services.CreateScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
    var login = Assert.Single(await users.GetLoginsAsync((await users.FindByNameAsync("access-only@example.test"))!));
    Assert.Equal(CloudflareAccess.LoginProvider, login.LoginProvider);
  }

  public static TheoryData<string, HttpStatusCode> AccessRegisterRefusals => new()
  {
    { "not-configured", HttpStatusCode.NotFound },
    { "no-token", HttpStatusCode.Unauthorized },
    { "signature", HttpStatusCode.Unauthorized },
    { "audience", HttpStatusCode.Unauthorized },
    { "no-email", HttpStatusCode.Unauthorized },
    { "no-csrf", HttpStatusCode.BadRequest },
  };

  [Theory]
  [MemberData(nameof(AccessRegisterRefusals))]
  public async Task AccessRegister_Refused_CreatesNoAccount(string fault, HttpStatusCode expected)
  {
    var subject = $"sub-refused-{fault}";
    var email = $"refused-{fault}@example.test";
    var client = fault switch
    {
      "not-configured" => Client(_factory, Token(subject, email: email)),
      "no-token" => Client(_app, null),
      "signature" => Client(_app, Token(subject, email: email, key: OtherKey)),
      "audience" => Client(_app, Token(subject, email: email, audience: "other-aud")),
      "no-email" => Client(_app, Token(subject, email: null)),
      _ => Client(_app, Token(subject, email: email)),
    };

    var response = await client.PostAsync(AccessRegister, withCsrf: fault != "no-csrf");

    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(0, await UserCountAsync(email));
    using var scope = _app.Services.CreateScope();
    Assert.Null(await scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>().FindByLoginAsync(CloudflareAccess.LoginProvider, subject));
  }

  [Theory]
  [InlineData("anna@example.test", "anna")]
  [InlineData("an\u0001na@example.test", "anna")]
  [InlineData("a-very-long-local-part-that-goes-beyond-forty-characters@example.test", "a-very-long-local-part-that-goes-beyond-")]
  // A character outside the BMP across the 40th place is dropped whole, never split into half a surrogate pair.
  [InlineData("a-local-part-of-thirty-nine-characters-\U0001F600x@example.test", "a-local-part-of-thirty-nine-characters-")]
  public void AccessDisplayName_IsTheCleanLocalPart_CutToForty(string email, string expected) =>
    Assert.Equal(expected, Api.Endpoints.AuthEndpoints.AccessDisplayName(email));

  private async Task<int> UserCountAsync(string userName)
  {
    using var scope = _app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    return await db.Users.CountAsync(u => u.UserName == userName);
  }

  private static ApiClient Client(WebApplicationFactory<Program> app, string? token)
  {
    var client = new ApiClient(app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false }));
    if (token is not null) client.Http.DefaultRequestHeaders.Add(CloudflareAccess.TokenHeader, token);
    return client;
  }

  private static async Task<AccessResponse> AccessAsync(ApiClient client) =>
    (await client.Http.GetFromJsonAsync<AccessResponse>("/api/auth/access"))!;

  private async Task LinkedUserAsync(string userName, string subject)
  {
    using var scope = _app.Services.CreateScope();
    var users = scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
    var user = new IdentityUser { UserName = userName };
    Assert.True((await users.CreateAsync(user)).Succeeded);
    Assert.True((await users.AddLoginAsync(user, new UserLoginInfo(CloudflareAccess.LoginProvider, subject, "Cloudflare Access"))).Succeeded);
  }

  internal static string Token(
    string subject,
    string? email = "person@example.test",
    string audience = Audience,
    string issuer = $"https://{TeamDomain}",
    DateTime? expires = null,
    SecurityKey? key = null)
  {
    var claims = new Dictionary<string, object> { ["sub"] = subject };
    if (email is not null) claims["email"] = email;
    var end = expires ?? DateTime.UtcNow.AddMinutes(10);
    return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
      Issuer = issuer,
      Audience = audience,
      Claims = claims,
      IssuedAt = end.AddMinutes(-20),
      NotBefore = end.AddMinutes(-20),
      Expires = end,
      SigningCredentials = new SigningCredentials(key ?? SigningKey, SecurityAlgorithms.RsaSha256),
    });
  }

  private static string CertsJson()
  {
    var parameters = SigningKey.Rsa.ExportParameters(includePrivateParameters: false);
    return JsonSerializer.Serialize(new
    {
      keys = new[]
      {
        new
        {
          kid = SigningKey.KeyId,
          kty = "RSA",
          alg = "RS256",
          use = "sig",
          n = Base64UrlEncoder.Encode(parameters.Modulus),
          e = Base64UrlEncoder.Encode(parameters.Exponent),
        },
      },
    });
  }

  /// <summary>Answers the certs request with the test key; any other address is not found.</summary>
  internal sealed class CertsStub : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromResult(request.RequestUri!.ToString() == CertsUrl
        ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CertsJson()) }
        : new HttpResponseMessage(HttpStatusCode.NotFound));
  }

  /// <summary>Answers like <see cref="CertsStub"/>, but only once the test lets it.</summary>
  private sealed class HeldCerts : HttpMessageHandler
  {
    public TaskCompletionSource Requested { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      Requested.TrySetResult();
      await Answer.Task.WaitAsync(cancellationToken);
      return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(CertsJson()) };
    }
  }

  /// <summary>Fails every certs request with the given error, as a timeout or an unreachable host would.</summary>
  private sealed class FailingCerts(Exception error) : HttpMessageHandler
  {
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
      Task.FromException<HttpResponseMessage>(error);
  }

  private sealed record UserResponse(string UserName, string? Email);

  private sealed record AccessResponse(bool Active, bool AccessLinkPending, string? AccessEmail);
}
