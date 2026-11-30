using System.Text.RegularExpressions;
using Api.Tests.Integration;
using Xunit;

namespace Api.Tests;

/// <summary>Checks every guide that the hub <c>guides.html</c> lists, and the hub's link in every public page's
/// footer (#634), so a new guide only adds its page and its card.</summary>
public class GuidesTests
{
  private static string Read(string file) => File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file));

  /// <summary>The pages that a card heading of <c>guides.html</c> links: <c>&lt;article class="card"&gt;&lt;h3&gt;&lt;a href="…"&gt;</c>.</summary>
  private static List<string> LinkedGuides() =>
    Regex.Matches(Read("guides.html"), "<article class=\"card\">\\s*<h3><a href=\"([^\"]+)\"")
      .Select(m => m.Groups[1].Value)
      .ToList();

  public static TheoryData<string> Guides()
  {
    var rows = new TheoryData<string>();
    foreach (var guide in LinkedGuides()) rows.Add(guide);
    return rows;
  }

  private static string Footer(string page) =>
    Regex.Match(Read(page), "<footer class=\"site-footer\">(.*?)</footer>", RegexOptions.Singleline).Groups[1].Value;

  [Fact]
  public void Hub_ListsHowToUseAndComparison()
  {
    var guides = LinkedGuides();
    Assert.Contains("how-to-use.html", guides);
    Assert.Contains("comparison.html", guides);
  }

  [Theory]
  [MemberData(nameof(Guides))]
  public void Guide_IsARootPageWithOneH1_LinksTheAppAndTheHub_AndHasNoScriptOrInlineStyle(string guide)
  {
    Assert.True(File.Exists(Path.Combine(StrimAppFactory.RepositoryRoot(), guide)), $"{guide} is not in the repository root.");
    var html = Read(guide);
    Assert.Single(Regex.Matches(html, "<h1[\\s>]"));
    Assert.Contains("href=\"/app\"", html);
    Assert.Contains("href=\"guides.html\"", html);
    Assert.DoesNotContain("<script", html);
    Assert.DoesNotContain("style=\"", html);
  }

  [Fact]
  public void EveryPublicPage_LinksTheHubInItsFooter_AfterHowToUse()
  {
    foreach (var page in SeoHeadTests.Public)
    {
      var footer = Footer(page);
      var howToUse = footer.IndexOf("href=\"how-to-use.html\"", StringComparison.Ordinal);
      var guides = footer.IndexOf("href=\"guides.html\"", StringComparison.Ordinal);
      Assert.True(guides >= 0, $"{page}: the footer does not link guides.html.");
      Assert.True(guides > howToUse, $"{page}: the footer links guides.html before How to use.");
    }
  }

  [Fact]
  public void Hub_MarksItsOwnFooterLinkAsTheCurrentPage()
  {
    Assert.Contains("<a href=\"guides.html\" aria-current=\"page\">Guides</a>", Footer("guides.html"));
  }
}
