using Api.Tests.Integration;
using Xunit;

namespace Api.Tests;

/// <summary>Pins the welcome view of the Sign in sheet and its quiet text buttons (#631).</summary>
public class AccessWelcomeUiTests
{
  private static string Read(string file) =>
    File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file)).ReplaceLineEndings("\n");

  [Fact]
  public void WelcomeView_CreatesTheAccountWithOneButton_AndSwitchesToTheConnectView()
  {
    var js = Read("main.js");
    Assert.Contains("'Welcome to Strim'", js);
    Assert.Contains("'You are signed in with Cloudflare'", js);
    Assert.Contains("`Continue as ${email}`", js);
    Assert.Contains("'/auth/access/register', { method: 'POST' }", js);
    Assert.Contains("'I already have a Strim account'", js);
    Assert.Contains("'Create a new account instead'", js);
    Assert.Contains("if (err.status === 409) openAccount(undefined, 'connect');", js);
  }

  [Fact]
  public void QuietTextButton_UsesAccentInk_AndStaysALinkInForcedColours()
  {
    var css = Read("app.css");
    Assert.Contains(".text-btn { position: relative; align-self: flex-start; padding: 0; border: 0; background: none; color: var(--accent-ink);", css);
    Assert.Contains(".text-btn::after { content: \"\"; position: absolute; inset: -13px 0; }", css);
    Assert.Contains(".text-btn { color: LinkText; }", css);
    Assert.Contains(".btn-access span { min-width: 0; overflow: hidden; text-overflow: ellipsis; }", css);
    // The button cuts a long address; the card keeps all of it by wrapping instead of widening the sheet.
    Assert.Contains(".connect-card-body strong { color: var(--ink); font-weight: 650; overflow-wrap: anywhere; }", css);
  }

  [Fact]
  public void Toasts_ShowInsideAnOpenModalSheet()
  {
    var js = Read("main.js");
    Assert.Contains("const host = document.querySelector('dialog:modal') || toastsHome;", js);
    Assert.Contains("if (toasts.parentElement !== host) host.append(toasts);", js);
  }
}
