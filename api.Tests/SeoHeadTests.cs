using System.Buffers.Binary;
using System.Text;
using System.Text.RegularExpressions;
using Api.Tests.Integration;
using Xunit;

namespace Api.Tests;

/// <summary>Pins the head of the public pages for search engines and link previews, and the favicon file on every
/// page Strim serves (#623), and the share image of the public pages (#628).</summary>
public class SeoHeadTests
{
  private const string Origin = "https://strim.plis.dev/";

  private const string ShareImage = Origin + "og-image.png";

  private static readonly string[] NonPublic = ["app.html", "404.html", "500.html", "50x.html"];

  /// <summary>Every <c>.html</c> file in the repository root except the editor and the error pages.</summary>
  internal static readonly string[] Public =
    Directory.GetFiles(StrimAppFactory.RepositoryRoot(), "*.html")
      .Select(path => Path.GetFileName(path))
      .Where(file => !NonPublic.Contains(file))
      .Order(StringComparer.Ordinal)
      .ToArray();

  public static TheoryData<string> PublicPages => Rows(Public);

  public static TheoryData<string> AllPages => Rows([.. Public, .. NonPublic]);

  [Fact]
  public void Public_FindsThePagesInTheRepositoryRoot()
  {
    Assert.Superset(new HashSet<string> { "index.html", "features.html", "how-to-use.html", "comparison.html", "guides.html" }, Public.ToHashSet());
    Assert.DoesNotContain("app.html", Public);
  }

  private static TheoryData<string> Rows(string[] pages)
  {
    var rows = new TheoryData<string>();
    foreach (var page in pages) rows.Add(page);
    return rows;
  }

  private static string Read(string file) => File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file));

  private static string Head(string file)
  {
    var html = Read(file);
    return html[..html.IndexOf("</head>", StringComparison.Ordinal)];
  }

  private static string Title(string file) => Regex.Match(Head(file), "<title>([^<]*)</title>").Groups[1].Value;

  private static string Meta(string file, string attribute, string key)
  {
    var match = Regex.Match(Head(file), $"<meta {attribute}=\"{Regex.Escape(key)}\" content=\"([^\"]*)\"");
    Assert.True(match.Success, $"{file} has no <meta {attribute}=\"{key}\">.");
    return match.Groups[1].Value;
  }

  [Theory]
  [MemberData(nameof(PublicPages))]
  public void Title_IsPresentAndAtMost60Characters(string page)
  {
    var title = Title(page);
    Assert.False(string.IsNullOrWhiteSpace(title), $"{page} has no title.");
    Assert.True(title.Length <= 60, $"{page} title has {title.Length} characters.");
  }

  [Theory]
  [MemberData(nameof(PublicPages))]
  public void Description_Has70To160CharactersAndNamesIptvOrM3u(string page)
  {
    var description = Meta(page, "name", "description");
    Assert.InRange(description.Length, 70, 160);
    Assert.True(description.Contains("IPTV") || description.Contains("M3U"), $"{page} description names neither IPTV nor M3U.");
  }

  [Fact]
  public void TitlesAndDescriptions_AreUniqueAcrossThePublicPages()
  {
    Assert.Equal(Public.Length, Public.Select(Title).Distinct().Count());
    Assert.Equal(Public.Length, Public.Select(p => Meta(p, "name", "description")).Distinct().Count());
  }

  [Theory]
  [MemberData(nameof(PublicPages))]
  public void Canonical_IsThePagesOwnUrl_AndOgUrlEqualsIt(string page)
  {
    var expected = page == "index.html" ? Origin : Origin + page;
    Assert.Contains($"<link rel=\"canonical\" href=\"{expected}\" />", Head(page));
    Assert.Equal(expected, Meta(page, "property", "og:url"));
  }

  [Theory]
  [MemberData(nameof(PublicPages))]
  public void OpenGraphAndTwitterTags_ArePresentAndNotEmpty(string page)
  {
    Assert.Equal("website", Meta(page, "property", "og:type"));
    Assert.Equal("Strim", Meta(page, "property", "og:site_name"));
    Assert.NotEmpty(Meta(page, "property", "og:title"));
    Assert.NotEmpty(Meta(page, "property", "og:description"));
    Assert.Equal("summary_large_image", Meta(page, "name", "twitter:card"));
    Assert.NotEmpty(Meta(page, "name", "twitter:title"));
    Assert.NotEmpty(Meta(page, "name", "twitter:description"));
    Assert.DoesNotContain("property=\"twitter:", Read(page));
  }

  [Theory]
  [MemberData(nameof(PublicPages))]
  public void ShareImage_IsTheAbsoluteOgImageWithItsSizeTypeAndAlt(string page)
  {
    Assert.Equal(ShareImage, Meta(page, "property", "og:image"));
    Assert.Equal("1200", Meta(page, "property", "og:image:width"));
    Assert.Equal("630", Meta(page, "property", "og:image:height"));
    Assert.Equal("image/png", Meta(page, "property", "og:image:type"));
    Assert.False(string.IsNullOrWhiteSpace(Meta(page, "property", "og:image:alt")), $"{page} has an empty og:image:alt.");
    Assert.Equal(ShareImage, Meta(page, "name", "twitter:image"));
  }

  [Fact]
  public void ShareImage_IsA1200x630PngUnder300KB_AndTheImageShipsIt()
  {
    var bytes = File.ReadAllBytes(Path.Combine(StrimAppFactory.RepositoryRoot(), "og-image.png"));
    Assert.True(bytes.Length < 300 * 1024, $"og-image.png has {bytes.Length} bytes.");
    // A PNG opens with an 8-byte signature and then the IHDR chunk: length (4), "IHDR" (4), width (4), height (4).
    Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, bytes[..8]);
    Assert.Equal("IHDR", Encoding.ASCII.GetString(bytes, 12, 4));
    Assert.Equal(1200, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(16, 4)));
    Assert.Equal(630, BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(20, 4)));
    Assert.Contains("og-image.png", SitemapRobotsTests.WwwrootCopySources(Read("Dockerfile")));
  }

  [Theory]
  [MemberData(nameof(PublicPages))]
  public void Page_HasOneH1_AndEnglishLanguage(string page)
  {
    var html = Read(page);
    Assert.Single(Regex.Matches(html, "<h1[\\s>]"));
    Assert.Contains("<html lang=\"en\"", html);
  }

  [Theory]
  [MemberData(nameof(AllPages))]
  public void Icon_IsTheLogoFile_NotADataUri(string page)
  {
    var head = Head(page);
    Assert.DoesNotContain(IconHrefs(head), href => href.StartsWith("data:", StringComparison.Ordinal));
    Assert.Contains("<link rel=\"icon\" href=\"/logo-icon.svg\" type=\"image/svg+xml\" />", head);
  }

  [Fact]
  public void IconHrefs_FindsAnInlineSvgBeforeRel()
  {
    // Strim's former inline icon, with href written before rel.
    const string inline = "data:image/svg+xml,<svg xmlns=%22http://www.w3.org/2000/svg%22 viewBox=%220 0 64 64%22>"
      + "<rect width=%2264%22 height=%2264%22 rx=%2218%22 fill=%22%231d1a16%22/><text x=%2229%22 y=%2249%22 "
      + "text-anchor=%22middle%22 font-size=%2246%22 font-weight=%22800%22 font-family=%22system-ui,sans-serif%22 "
      + "fill=%22%23f5eee4%22>s</text><circle cx=%2247%22 cy=%2219%22 r=%227.5%22 fill=%22%23ff5b1f%22/></svg>";
    var head = $"<link href=\"{inline}\" rel=\"icon\" /><link rel=\"icon\" href=\"/logo-icon.svg\" type=\"image/svg+xml\" />";
    Assert.Equal([inline, "/logo-icon.svg"], IconHrefs(head));
  }

  // Quoted attribute values may hold ">" (an inline SVG does), so a tag ends only at a ">" outside quotes, and
  // the attributes may come in any order.
  private static List<string> IconHrefs(string head) =>
    Regex.Matches(head, "<link\\b(?:[^>\"']|\"[^\"]*\"|'[^']*')*>")
      .Select(tag => Regex.Matches(tag.Value, "\\s([a-z]+)=\"([^\"]*)\"")
        .ToDictionary(a => a.Groups[1].Value, a => a.Groups[2].Value))
      .Where(attributes => attributes.GetValueOrDefault("rel") == "icon")
      .Select(attributes => attributes.GetValueOrDefault("href", ""))
      .ToList();

  [Fact]
  public void Image_ShipsTheLogoFile()
  {
    Assert.True(File.Exists(Path.Combine(StrimAppFactory.RepositoryRoot(), "logo-icon.svg")));
    Assert.Matches(new Regex(@"cp [^\n]*logo-icon\.svg[^\n]* api/wwwroot/"), Read("Dockerfile"));
  }
}
