using System.Net;
using System.Xml.Linq;
using Xunit;

namespace Api.Tests.Integration;

public sealed class ErrorLandmarkTests
{
  [Theory]
  [InlineData("500.html", "Technical difficulties. Please stand by.")]
  [InlineData("50x.html", "We’ll be right back.")]
  public void Template_MainIsLabelledByItsOnlyHeading(string file, string expected)
  {
    var html = File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file));
    AssertHeadingLabel(html, expected);
  }

  [Fact]
  public async Task Error500_ServesTheNamed500Page()
  {
    using var factory = new StrimAppFactory { WebRoot = StrimAppFactory.RepositoryRoot() };
    using var client = factory.CreateClient();
    using var response = await client.GetAsync("/error/500");

    Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    var body = await response.Content.ReadAsStringAsync();
    Assert.Contains("<p class=\"eyebrow\">Error 500</p>", body);
    AssertHeadingLabel(body, "Technical difficulties. Please stand by.");
  }

  internal static void AssertHeadingLabel(string html, string expected)
  {
    // Both templates have balanced elements and self-closing void tags. Skip the HTML doctype.
    var document = XElement.Parse(html[html.IndexOf("<html", StringComparison.Ordinal)..]);
    var main = Assert.Single(document.Descendants("main"));
    Assert.Equal("site-main", (string?)main.Attribute("class"));
    Assert.Null(main.Attribute("aria-label"));
    var reference = (string?)main.Attribute("aria-labelledby");
    Assert.NotNull(reference);
    Assert.Matches(@"^\S+$", reference);

    var copy = Assert.Single(main.Descendants("div"), e => (string?)e.Attribute("class") == "error-copy");
    var heading = Assert.Single(document.Descendants("h1"));
    Assert.Same(copy, heading.Parent);
    Assert.Equal(expected, heading.Value);
    var target = Assert.Single(document.DescendantsAndSelf(), e => (string?)e.Attribute("id") == reference);
    Assert.Same(heading, target);
    Assert.Null(heading.Attribute("aria-label"));
    Assert.Null(heading.Attribute("aria-labelledby"));
    foreach (var element in heading.AncestorsAndSelf())
    {
      Assert.Null(element.Attribute("hidden"));
      Assert.NotEqual("true", (string?)element.Attribute("aria-hidden"));
    }
  }
}
