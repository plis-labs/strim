using System.Text.RegularExpressions;
using Api.Tests.Integration;
using Xunit;

namespace Api.Tests;

/// <summary>Checks the hub <c>guides.html</c>, every guide it lists, and the hub's link in every public page's
/// footer (#634), so a new guide only adds its page and its card.</summary>
public class GuidesTests
{
  private static string Read(string file) => File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file));

  /// <summary>The body of every <c>&lt;article&gt;</c> of <c>guides.html</c>, whatever its attributes, so that no
  /// spelling of a card's opening tag drops its guide from the checks.</summary>
  private static List<string> HubCards() =>
    Regex.Matches(Read("guides.html"), "<article\\b[^>]*>(.*?)</article>", RegexOptions.Singleline)
      .Select(m => m.Groups[1].Value)
      .ToList();

  /// <summary>The page that a card's <c>&lt;h3&gt;</c> links, or null when its heading links nothing.</summary>
  private static string? HeadingLink(string card)
  {
    var match = Regex.Match(card, "<h3[^>]*>\\s*<a\\s(?:[^>]*\\s)?href\\s*=\\s*[\"']?([^\"'\\s>]+)", RegexOptions.Singleline);
    return match.Success ? match.Groups[1].Value : null;
  }

  private static List<string> LinkedGuides() => HubCards().Select(HeadingLink).OfType<string>().ToList();

  public static TheoryData<string> Guides()
  {
    var rows = new TheoryData<string>();
    foreach (var guide in LinkedGuides()) rows.Add(guide);
    return rows;
  }

  private static string Footer(string page) =>
    Regex.Match(Read(page), "<footer class=\"site-footer\">(.*?)</footer>", RegexOptions.Singleline).Groups[1].Value;

  [Fact]
  public void Hub_EveryCardHeadingLinksAGuide_AndListsHowToUseAndComparison()
  {
    var cards = HubCards();
    Assert.NotEmpty(cards);
    // Every article keeps the card shape the story names; another spelling fails here instead of passing unseen.
    Assert.Equal(cards.Count, Regex.Matches(Read("guides.html"), "<article\\s+class=\"card\">").Count);
    // A card whose heading links nothing would drop its guide from the theory below without a failure.
    Assert.All(cards, card => Assert.True(HeadingLink(card) is not null, $"hub card without a heading link: {card.Trim()}"));
    var guides = LinkedGuides();
    Assert.Contains("how-to-use.html", guides);
    Assert.Contains("comparison.html", guides);
  }

  [Fact]
  public void Hub_HasItsTitle_PageHead_Grid_AndCtaBand()
  {
    var html = Read("guides.html");
    Assert.Contains("<title>IPTV playlist guides | Strim</title>", html);
    var pageHead = Regex.Match(html, "<header class=\"page-head\">(.*?)</header>", RegexOptions.Singleline);
    Assert.True(pageHead.Success, "guides.html has no .page-head.");
    Assert.Contains("<span class=\"eyebrow\">Guides</span>", pageHead.Groups[1].Value);
    Assert.Matches("<h1[\\s>]", pageHead.Groups[1].Value);
    Assert.Matches("<p class=\"lead\">[^<\\s]", pageHead.Groups[1].Value);
    Assert.Contains("<div class=\"grid\">", html);
    Assert.Matches("<section class=\"cta-band\"[^>]*>.*href=\"/app\".*</section>", Regex.Replace(html, "\\s+", " "));
  }

  [Theory]
  [MemberData(nameof(Guides))]
  public void Guide_IsARootPageWithOneH1_LinksTheAppAndTheHub_AndHasNoScriptOrInlineStyle(string guide)
  {
    Assert.True(SitemapRobotsTests.PublicPages().Contains(guide), $"{guide} is not a public page in the repository root.");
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
    foreach (var page in SitemapRobotsTests.PublicPages())
    {
      var footer = Footer(page);
      var howToUse = footer.IndexOf("href=\"how-to-use.html\"", StringComparison.Ordinal);
      var guides = footer.IndexOf("href=\"guides.html\"", StringComparison.Ordinal);
      Assert.True(howToUse >= 0, $"{page}: the footer does not link how-to-use.html.");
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
