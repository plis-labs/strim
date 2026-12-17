using System.Xml.Linq;
using Xunit;
using Xunit.Sdk;

namespace Api.Tests.Integration;

public sealed class ErrorLandmarkMutationTests
{
  public static TheoryData<string, string, string> Faults
  {
    get
    {
      var cases = new TheoryData<string, string, string>();
      foreach (var fault in new[] { "missing", "empty", "blank", "unresolved", "duplicate", "wrong-element", "literal", "additional-label", "multiple-references" })
      {
        cases.Add("500.html", "Technical difficulties. Please stand by.", fault);
        cases.Add("50x.html", "We’ll be right back.", fault);
      }
      return cases;
    }
  }

  [Theory]
  [MemberData(nameof(Faults))]
  public void HeadingAssertion_RejectsEachBrokenAssociation(string file, string expected, string fault)
  {
    var html = File.ReadAllText(Path.Combine(StrimAppFactory.RepositoryRoot(), file));
    ErrorLandmarkTests.AssertHeadingLabel(html, expected);

    // Each case changes a fresh in-memory copy, leaving the repository template untouched.
    var original = XElement.Parse(html[html.IndexOf("<html", StringComparison.Ordinal)..], LoadOptions.PreserveWhitespace);
    var copy = new XElement(original);
    var main = copy.Descendants("main").Single();
    var heading = main.Descendants("h1").Single();
    var reference = main.Attribute("aria-labelledby")!;
    var eyebrow = main.Descendants("p").Single(p => (string?)p.Attribute("class") == "eyebrow");

    switch (fault)
    {
      case "missing":
        reference.Remove();
        break;
      case "empty":
        reference.Value = string.Empty;
        break;
      case "blank":
        reference.Value = "   ";
        break;
      case "unresolved":
        reference.Value = "missing-heading";
        break;
      case "duplicate":
        eyebrow.SetAttributeValue("id", reference.Value);
        break;
      case "wrong-element":
        eyebrow.SetAttributeValue("id", "status-code");
        reference.Value = "status-code";
        break;
      case "literal":
        reference.Remove();
        main.SetAttributeValue("aria-label", expected);
        break;
      case "additional-label":
        main.SetAttributeValue("aria-label", expected);
        break;
      case "multiple-references":
        eyebrow.SetAttributeValue("id", "status-code");
        reference.Value += " status-code";
        break;
      default:
        throw new ArgumentOutOfRangeException(nameof(fault), fault, null);
    }

    Assert.Equal(expected, heading.Value);
    Assert.Equal(original.Value, copy.Value);
    var broken = copy.ToString(SaveOptions.DisableFormatting);
    Assert.ThrowsAny<XunitException>(() => ErrorLandmarkTests.AssertHeadingLabel(broken, expected));
    ErrorLandmarkTests.AssertHeadingLabel(original.ToString(SaveOptions.DisableFormatting), expected);
  }

  [Theory]
  [InlineData("500.html", "Technical difficulties. Please stand by.")]
  [InlineData("50x.html", "We’ll be right back.")]
  public void Dockerfile_CopiesTheNamedTemplateIntoThePublishedWebRoot(string file, string expected)
  {
    var root = StrimAppFactory.RepositoryRoot();
    var dockerfile = File.ReadAllText(Path.Combine(root, "Dockerfile"));
    Assert.Contains(file, SitemapRobotsTests.WwwrootCopySources(dockerfile));
    ErrorLandmarkTests.AssertHeadingLabel(File.ReadAllText(Path.Combine(root, file)), expected);
  }
}
