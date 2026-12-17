using System.Net;
using System.Xml.Linq;
using Api.Services;
using Xunit;

namespace Api.Tests.Integration;

/// <summary>The error route against the real pages in the repository root.</summary>
public sealed class ErrorRouteTests : IDisposable
{
  // The headings of 404.html and 50x.html as they ship.
  private const string NotFoundHeading = "This channel isn’t in your playlist.";
  private const string UnavailableHeading = "We’ll be right back.";

  private readonly StrimAppFactory _factory = new() { WebRoot = StrimAppFactory.RepositoryRoot() };

  public void Dispose() => _factory.Dispose();

  [Fact]
  public async Task Error404_ServesThe404Page()
  {
    var (response, body) = await GetAsync("/error/404");

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    AssertHtml(response);
    Assert.Contains(NotFoundHeading, body);
    Assert.Equal(File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), "404.html")), body);
  }

  [Fact]
  public async Task Error429_ServesTooManyRequestsPage()
  {
    var (response, body) = await GetAsync("/error/429");

    Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
    AssertHtml(response);
    Assert.Equal("50x.html", ErrorPages.For(429).File);
    AssertRenderedText(body, 429);
    ErrorLandmarkTests.AssertHeadingLabel(body, ErrorPages.For(429).Text!.Heading);
    Assert.DoesNotContain(NotFoundHeading, body);
    Assert.DoesNotContain(UnavailableHeading, body);
    Assert.DoesNotContain("restarting", body);
    Assert.Contains("<span class=\"tv-card-note\">Back soon</span>", body);
    // Header and footer of the page stay.
    Assert.Contains("class=\"site-top\"", body);
    Assert.Contains("class=\"site-footer\"", body);
  }

  [Fact]
  public async Task Error403_ServesNeutralPage()
  {
    var (response, body) = await GetAsync("/error/403");

    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    AssertHtml(response);
    // ErrorPages.For selects 404.html for neutral errors. Only the status-specific copy changes.
    Assert.Equal("404.html", ErrorPages.For(403).File);
    AssertRenderedText(body, 403);
    Assert.Contains("<main class=\"site-main\">", body);
    Assert.Contains($"<h1>{ErrorPages.For(403).Text!.Heading}</h1>", body);
    Assert.DoesNotContain(NotFoundHeading, body);
    Assert.DoesNotContain(UnavailableHeading, body);
    Assert.DoesNotContain("restarting", body);
    Assert.DoesNotContain("404", body);
    Assert.Contains("<span class=\"tv-channel\">CH 403</span>", body);
  }

  [Fact]
  public async Task Error503_StillServesThe50xPage()
  {
    var (response, body) = await GetAsync("/error/503");

    Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    AssertHtml(response);
    Assert.Contains(UnavailableHeading, body);
    ErrorLandmarkTests.AssertHeadingLabel(body, UnavailableHeading);
  }

  [Fact]
  public async Task RenderedErrorPage_HasNoInlineScriptOrStyle()
  {
    var (_, body) = await GetAsync("/error/429");

    Assert.DoesNotContain("<script", body, StringComparison.OrdinalIgnoreCase);
    Assert.DoesNotContain("style=", body, StringComparison.OrdinalIgnoreCase);
    Assert.Contains("Content-Security-Policy", body);
  }

  [Fact]
  public async Task UnknownPage_StillGetsThe404Page()
  {
    var (response, body) = await GetAsync("/no-such-page");

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    Assert.Contains(NotFoundHeading, body);
    Assert.Equal(File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), "404.html")), body);
  }

  private static void AssertRenderedText(string body, int status)
  {
    var text = ErrorPages.For(status).Text!;
    var document = XElement.Parse(body[body.IndexOf("<html", StringComparison.Ordinal)..]);
    var title = Assert.Single(document.Descendants("title"));
    const string suffix = " | Strim";
    var expectedTitle = text.Title.EndsWith(suffix, StringComparison.Ordinal) ? text.Title : text.Title + suffix;
    Assert.Equal(expectedTitle, title.Value);

    var main = Assert.Single(document.Descendants("main"));
    Assert.Equal("site-main", (string?)main.Attribute("class"));
    var copy = Assert.Single(main.Descendants("div"), e => (string?)e.Attribute("class") == "error-copy");
    var heading = Assert.Single(document.Descendants("h1"));
    Assert.Same(copy, heading.Parent);
    Assert.Equal(text.Heading, heading.Value);
    var eyebrow = Assert.Single(copy.Elements("p"), e => (string?)e.Attribute("class") == "eyebrow");
    var lead = Assert.Single(copy.Elements("p"), e => (string?)e.Attribute("class") == "lead");
    Assert.Equal($"Error {status}", eyebrow.Value);
    Assert.Equal($"Error {text.Code}", eyebrow.Value);
    Assert.Equal(text.Lead, lead.Value);
  }

  private async Task<(HttpResponseMessage Response, string Body)> GetAsync(string path)
  {
    var response = await _factory.CreateClient().GetAsync(path);
    return (response, await response.Content.ReadAsStringAsync());
  }

  private static void AssertHtml(HttpResponseMessage response) =>
    Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
}
