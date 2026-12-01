using System.Text.RegularExpressions;
using Api.Tests.Integration;
using Xunit;

namespace Api.Tests;

/// <summary>Checks the hub <c>guides.html</c>, every guide it lists, and the hub's link in every public page's
/// footer (#634), so a new guide only adds its page and its card.</summary>
public class GuidesTests
{
  private static string Read(string file) => File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file));

  /// <summary>The page without its HTML comments, so commented-out markup counts as absent.</summary>
  private static string Markup(string file) => Regex.Replace(Read(file), "<!--.*?-->", "", RegexOptions.Singleline);

  /// <summary>The value of every real <c>href</c> attribute of the <c>&lt;a&gt;</c> tags in <paramref name="html"/>,
  /// in document order. The whitespace before <c>href</c> keeps attributes such as <c>data-href</c> out.</summary>
  private static List<string> AnchorHrefs(string html) =>
    Regex.Matches(html, "<a\\s(?:[^>]*\\s)?href\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'>]+))", RegexOptions.Singleline)
      .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value)
      .ToList();

  /// <summary>Whether the attributes of an opening tag carry <paramref name="name"/> among their classes.</summary>
  private static bool HasClass(string attributes, string name)
  {
    var match = Regex.Match(attributes, "(?:^|\\s)class\\s*=\\s*(?:\"([^\"]*)\"|'([^']*)'|([^\\s\"'>]+))");
    var classes = match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Success ? match.Groups[2].Value : match.Groups[3].Value;
    return classes.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains(name);
  }

  /// <summary>The content of the hub's <c>.grid</c>, up to its matching <c>&lt;/div&gt;</c>.</summary>
  private static string HubGrid()
  {
    var html = Markup("guides.html");
    var open = Regex.Matches(html, "<div(\\s[^>]*)?>").FirstOrDefault(m => HasClass(m.Groups[1].Value, "grid"));
    Assert.True(open is not null, "guides.html has no .grid.");
    var start = open.Index + open.Length;
    var depth = 1;
    foreach (Match tag in Regex.Matches(html[start..], "<(/?)div[\\s>]"))
    {
      depth += tag.Groups[1].Value == "/" ? -1 : 1;
      if (depth == 0) return html.Substring(start, tag.Index);
    }
    throw new InvalidOperationException("The .grid of guides.html is not closed.");
  }

  /// <summary>Every <c>&lt;article&gt;</c> of the hub's grid: its opening tag's attributes and its body.</summary>
  private static List<(string Attributes, string Body)> HubCards() =>
    Regex.Matches(HubGrid(), "<article(\\s[^>]*)?>(.*?)</article>", RegexOptions.Singleline)
      .Select(m => (m.Groups[1].Value, m.Groups[2].Value))
      .ToList();

  /// <summary>The page that a card's <c>&lt;h3&gt;</c> links, or null when its heading links nothing.</summary>
  private static string? HeadingLink(string card)
  {
    var heading = Regex.Match(card, "<h3\\b[^>]*>(.*?)</h3>", RegexOptions.Singleline);
    return heading.Success ? AnchorHrefs(heading.Groups[1].Value).FirstOrDefault() : null;
  }

  private static List<string> LinkedGuides() => HubCards().Select(card => HeadingLink(card.Body)).OfType<string>().ToList();

  public static TheoryData<string> Guides()
  {
    var rows = new TheoryData<string>();
    foreach (var guide in LinkedGuides()) rows.Add(guide);
    return rows;
  }

  private static string Footer(string page) =>
    Regex.Match(Markup(page), "<footer class=\"site-footer\">(.*?)</footer>", RegexOptions.Singleline).Groups[1].Value;

  /// <summary>The links of the navigation inside a page's site footer, in document order.</summary>
  private static List<string> FooterNavHrefs(string page) =>
    AnchorHrefs(Regex.Match(Footer(page), "<nav\\b[^>]*>(.*?)</nav>", RegexOptions.Singleline).Groups[1].Value);

  [Fact]
  public void Hub_EveryCardHeadingLinksAGuide_AndListsHowToUseAndComparison()
  {
    var cards = HubCards();
    Assert.NotEmpty(cards);
    // Every article keeps the card shape the story names; another shape fails here instead of passing unseen.
    Assert.All(cards, card => Assert.True(HasClass(card.Attributes, "card"), $"hub article without the card class: {card.Attributes}"));
    // A card whose heading links nothing would drop its guide from the theory below without a failure.
    Assert.All(cards, card => Assert.True(HeadingLink(card.Body) is not null, $"hub card without a heading link: {card.Body.Trim()}"));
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
    Assert.Single(Regex.Matches(Markup(guide), "<h1[\\s>]"));
    Assert.Contains("/app", AnchorHrefs(Markup(guide)));
    Assert.Contains("guides.html", FooterNavHrefs(guide));
    Assert.DoesNotContain("<script", html);
    Assert.DoesNotContain("style=\"", html);
  }

  [Fact]
  public void EveryPublicPage_LinksTheHubInItsFooter_AfterHowToUse()
  {
    foreach (var page in SitemapRobotsTests.PublicPages())
    {
      var links = FooterNavHrefs(page);
      var howToUse = links.IndexOf("how-to-use.html");
      var guides = links.IndexOf("guides.html");
      Assert.True(howToUse >= 0, $"{page}: the footer navigation does not link how-to-use.html.");
      Assert.True(guides >= 0, $"{page}: the footer navigation does not link guides.html.");
      Assert.True(guides > howToUse, $"{page}: the footer links guides.html before How to use.");
    }
  }

  [Fact]
  public void RemoveGroupsGuide_NamesSwitchOffAndDownload_AndLinksTheComparison()
  {
    const string guide = "remove-groups-from-m3u-playlist.html";
    Assert.Contains(guide, LinkedGuides());
    var html = Markup(guide);
    Assert.True(html.Contains("Switch off") || html.Contains("switch off"), "the guide does not name switching off.");
    Assert.Contains("Download", html);
    // Only the limits section counts: the header and footer link comparison.html as well.
    var limits = Regex.Match(html, "<section\\s[^>]*aria-labelledby=\"limits-title\"[^>]*>(.*?)</section>", RegexOptions.Singleline);
    Assert.True(limits.Success, "the guide has no section \"What Strim does not do\".");
    Assert.Contains("comparison.html", AnchorHrefs(limits.Groups[1].Value));
  }

  [Fact]
  public void TooBigGuide_NamesTheLargestSort_AndNoParagraphPutsANumberNextToANamedPlayer()
  {
    const string guide = "m3u-playlist-too-big.html";
    Assert.Contains(guide, LinkedGuides());
    var html = Markup(guide);
    Assert.Contains("largest", html, StringComparison.OrdinalIgnoreCase);
    // The guide may name players, but never with a number: no limit or behaviour of a named player.
    string[] players = ["TiviMate", "IPTV Smarters", "OTT Navigator", "GSE Smart IPTV"];
    var paragraphs = Regex.Matches(html, "<p\\b[^>]*>(.*?)</p>", RegexOptions.Singleline).Select(m => m.Groups[1].Value).ToList();
    Assert.Contains(paragraphs, p => players.Any(p.Contains));
    Assert.All(paragraphs.Where(p => players.Any(p.Contains)),
      p => Assert.False(Regex.IsMatch(p, "\\d"), $"a paragraph names a player next to a number: {p.Trim()}"));
  }

  [Fact]
  public void OnePlayerLinkGuide_NamesTheLastGoodListAndTheRandomCode_AndSaysItDoesNotHostOrPlayStreams()
  {
    const string guide = "one-playlist-link-for-all-players.html";
    Assert.Contains(guide, LinkedGuides());
    var html = Markup(guide);
    Assert.True(html.Contains("last list that worked") || html.Contains("last good list"), "the guide does not name the last good list.");
    Assert.Contains("random code", html);
    var sentences = Regex.Split(Regex.Replace(html, "<[^>]+>", " "), "(?<=[.!?:;])\\s+");
    Assert.Contains(sentences, s => s.Contains("does not") && Regex.IsMatch(s, "\\b(host|play)\\b") && s.Contains("stream"));
  }

  [Fact]
  public void XtreamCodesGuide_ShowsAGetPhpExampleLink_OnlyWithTheMadeUpHost()
  {
    const string guide = "xtream-codes-link-to-m3u.html";
    Assert.Contains(guide, LinkedGuides());
    var html = Markup(guide);
    // The example may carry <wbr> line breaks for phone widths; without its tags it is the plain link.
    var examples = Regex.Matches(html, "<code>(.*?)</code>", RegexOptions.Singleline)
      .Select(m => Regex.Replace(m.Groups[1].Value, "<[^>]+>", ""))
      .Where(e => e.Contains("get.php"))
      .ToList();
    Assert.Contains(examples, e => e.Contains("provider.example"));
    // Every host in an example link is the made-up one, so no real provider address slips into the guide.
    var hosts = examples.SelectMany(e => Regex.Matches(e, "https?://([^/:?\\s]+)").Select(m => m.Groups[1].Value));
    Assert.All(hosts, host => Assert.Equal("provider.example", host));
  }

  [Fact]
  public void DuplicatesGuide_NamesTheReport_AndSaysItRemovesNothing()
  {
    const string guide = "find-duplicate-channels-in-m3u.html";
    Assert.Contains(guide, LinkedGuides());
    var html = Markup(guide);
    Assert.Contains("Duplicates &amp; variants", html);
    Assert.True(html.Contains("does not remove") || html.Contains("removes nothing"), "the guide does not say that Strim removes nothing.");
  }

  [Fact]
  public void AdultGroupsGuide_NamesTheSwitch_AndSaysRecognitionMayMissAGroup()
  {
    const string guide = "hide-adult-groups-in-iptv-playlist.html";
    Assert.Contains(guide, LinkedGuides());
    var html = Markup(guide);
    Assert.Contains("Hide adult groups", html);
    Assert.Contains("Strim recognises adult groups by their names only, so it may miss a group.", html);
  }

  [Fact]
  public void Hub_MarksItsOwnFooterLinkAsTheCurrentPage()
  {
    Assert.Contains("<a href=\"guides.html\" aria-current=\"page\">Guides</a>", Footer("guides.html"));
  }
}
