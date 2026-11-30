using Api.Tests.Integration;
using Xunit;

namespace Api.Tests;

/// <summary>Pins the welcome view of the Sign in sheet and its quiet text buttons (#631).</summary>
public class AccessWelcomeUiTests
{
  private static string Read(string file) =>
    File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file)).ReplaceLineEndings("\n");

  /// <summary>The source of one top-level function of main.js, from its declaration to its closing brace.</summary>
  private static string Function(string declaration)
  {
    var js = Read("main.js");
    var start = js.IndexOf(declaration, StringComparison.Ordinal);
    Assert.True(start >= 0, $"main.js has no '{declaration}'");
    return js[start..(js.IndexOf("\n}\n", start, StringComparison.Ordinal) + 2)];
  }

  /// <summary>The part of a function from one marker up to the next, to tie a statement to its branch.</summary>
  private static string Between(string source, string from, string to)
  {
    var start = source.IndexOf(from, StringComparison.Ordinal);
    Assert.True(start >= 0, $"missing '{from}'");
    var end = source.IndexOf(to, start, StringComparison.Ordinal);
    Assert.True(end > start, $"missing '{to}' after '{from}'");
    return source[start..end];
  }

  private static string OpenAccount() => Function("function openAccount(hint, view = 'welcome')");

  [Fact]
  public void WelcomeView_OpensOnlyInThePendingState_WithOneButton_AndSwitchesToTheConnectView()
  {
    var welcome = Between(OpenAccount(), "} else if (state.access.accessLinkPending && view === 'welcome') {", "} else {");

    Assert.Contains("accountTitle.textContent = 'Welcome to Strim';", welcome);
    Assert.Contains("h('p', { class: 'connect-card-title', text: 'You are signed in with Cloudflare' })", welcome);
    Assert.Contains("'as ', h('strong', { text: email }), '. Strim sets up your account from that. No password needed.'", welcome);
    Assert.Contains("disabled: accessRegistering, onclick: registerWithAccess },\n      h('span', { text: `Continue as ${email}` }))", welcome);
    Assert.Contains("h('button', { class: 'text-btn', type: 'button', onclick: () => openAccount(hint, 'connect') }, 'I already have a Strim account')", welcome);
    Assert.DoesNotContain("h('form'", welcome);
    Assert.DoesNotContain("type: 'password'", welcome);
    Assert.DoesNotContain("Create account", welcome);
    Assert.DoesNotContain("startExternalLogin", welcome);
  }

  [Fact]
  public void ConnectView_DropsCreateAccount_AndReturnsToTheWelcomeView_OtherVisitorsKeepTheForm()
  {
    var open = OpenAccount();
    var form = open[open.IndexOf("} else {\n    accountTitle.textContent = 'Sign in';", StringComparison.Ordinal)..];

    Assert.Contains("const register = h('button', { class: 'btn', type: 'button' }, 'Create account');", form);
    Assert.Contains("const connecting = state.access.accessLinkPending;", form);
    Assert.Contains("h('div', { class: 'row-actions' }, signIn, connecting ? null : register)", form);
    // The return button calls openAccount without a view, so the default 'welcome' applies.
    Assert.Contains("if (connecting) {\n      accountBody.append(h('button', { class: 'text-btn', type: 'button', onclick: () => openAccount(hint) }, 'Create a new account instead'));\n    }", form);
  }

  [Fact]
  public void Continue_CreatesTheAccountOnce_LoadsPlaylists_ClosesTheSheet_AndWelcomes()
  {
    var register = Function("async function registerWithAccess()");
    var success = Between(register, "try {", "} catch (err) {");

    // One run at a time, also when the welcome view is drawn again while it runs.
    Assert.StartsWith("async function registerWithAccess() {\n  if (accessRegistering) return;\n  accessRegistering = true;", register);
    Assert.Contains("accessRegistering = false;", Between(register, "} finally {", "\n}"));

    string[] steps =
    [
      "if (!state.access.registered) {",
      "await api('/auth/access/register', { method: 'POST' });",
      "state.user = await api('/auth/me');",
      "await loadPlaylists();",
      // A 401 while loading playlists clears the user; that must not end in the welcome toast.
      "if (!state.user) throw new Error(",
      "state.access = { ...state.access, accessLinkPending: false, accessEmail: '' };",
      "accountDialog.close();",
      "toast('Welcome to Strim');",
      "afterAuthChange();",
    ];
    var positions = steps.Select(step => success.IndexOf(step, StringComparison.Ordinal)).ToArray();
    Assert.All(positions.Zip(steps), p => Assert.True(p.First >= 0, $"missing '{p.Second}'"));
    Assert.Equal(positions.Order(), positions);

    var failure = Between(register, "} catch (err) {", "} finally {");
    Assert.Contains("toast(err.message, { error: true });", failure);
    Assert.Contains("if (err.status === 409) openAccount(undefined, 'connect');", failure);
  }

  [Fact]
  public void Toasts_MoveIntoTheSheet_OnlyForThePendingAccessFlow()
  {
    var toast = Function("function toast(");
    Assert.Contains("const host = state.access.accessLinkPending && accountDialog.open ? accountDialog : toastsHome;", toast);
    Assert.Contains("if (toasts.parentElement !== host) host.append(toasts);", toast);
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
}
