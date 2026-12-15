using System.Xml;
using System.Xml.Linq;
using System.Xml.Xsl;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using FluentAssertions;
using Moq;

namespace Clc.BibDedupe.Web.Tests;

[TestClass]
public class MarcLinkTests
{
    private const string Stylesheet = "marc-to-html.xslt";

    private static string Record(string fields) =>
        $"""<record xmlns="http://www.loc.gov/MARC21/slim"><leader>Leader</leader>{fields}</record>""";

    private static string Subfield(string value, string code = "u") =>
        new XElement("subfield", new XAttribute("code", code), value).ToString();

    private static void AssertLink(IElement link, string text, string href)
    {
        Assert.AreEqual(text, link.TextContent);
        Assert.AreEqual(href, link.GetAttribute("href"));
        Assert.AreEqual("_blank", link.GetAttribute("target"));
        Assert.AreEqual("noopener noreferrer", link.GetAttribute("rel"));
        Assert.AreEqual(3, link.Attributes.Length);
        Assert.AreEqual(0, link.ChildElementCount);
    }

    [TestMethod]
    public void RepeatedResources_PreserveDestinationsAndMarcStructure()
    {
        string[] urls = ["https://example.org/a%20title?id=123&token=a%2Bb%3D#chapter-2",
            "http://example.org/resource", "HTTPS://example.org/resource?format=ebook"];
        var xml = Record($"""
            <datafield tag="245">{Subfield(urls[0])}</datafield>
            <datafield tag="856" ind1="4" ind2="0">
              {Subfield(urls[0])}{Subfield("Check availability", "y")}{Subfield("/relative")}{Subfield(urls[1])}
            </datafield>
            <datafield tag="856">{Subfield(urls[2])}{Subfield(urls[1], "y")}</datafield>
            """);

        var html = MarcXmlRenderer.TransformFile(xml, Stylesheet);
        StringAssert.Contains(html, "id=123&amp;token=");
        using var doc = new HtmlParser().ParseDocument(html);
        Assert.AreEqual(3, doc.QuerySelectorAll("a").Length);
        var links = doc.QuerySelectorAll(".sf[data-marc-tag='856'][data-marc-code='u'] > .val > a");
        Assert.AreEqual(3, links.Length);
        for (var i = 0; i < urls.Length; i++)
            AssertLink(links[i], urls[i], urls[i]);

        var fields = doc.QuerySelectorAll(".sf[data-marc-tag='856']");
        CollectionAssert.AreEqual(new[] { "$u", "$y", "$u", "$u", "$u", "$y" },
            fields.Select(f => f.QuerySelector(".code")!.TextContent).ToArray());
        Assert.AreEqual("$yCheck availability", fields[1].TextContent);
        Assert.AreEqual("$u/relative", fields[2].TextContent);
        Assert.AreEqual("4", doc.QuerySelector(".i[data-marc-tag='856'][data-ind-pos='1']")!.TextContent);
    }

    [DataTestMethod]
    [DataRow("https://catalog.example.org/search?q=Les%20Mis%C3%A9rables")]
    [DataRow("https://catalog.example.org/Les%20Mis%C3%A9rables")]
    [DataRow("https://catalog.example.org/resource?q=Caf%C3%A9%20Music")]
    [DataRow("https://catalog.example.org/resource?q=%E6%97%A5%E6%9C%AC%20History")]
    [DataRow("https://catalog.example.org/resource#Les%20Mis%C3%A9rables")]
    [DataRow("https://catalog.example.org/resource?token=a%2Bb%3D")]
    [DataRow("https://catalog.example.org/resource?name=a%20b&name=c%20d")]
    [DataRow("https://catalog.example.org/a%2Fb%3Fc")]
    [DataRow("https://catalog.example.org/resource?q=%25")]
    [DataRow("HTTPS://catalog.example.org/resource")]
    [DataRow("https://catalog.example.org/Caf%c3%A9?q=a%2fb%3F&b=1&q=%25#end")]
    [DataRow("http://bücher.example:8080/Caf%C3%A9")]
    [DataRow("https://[::ffff:127.0.0.1]:443/Les%20Mis%c3%a9rables")]
    [DataRow("https://[::ffff:192.0.2.10]/catalog")]
    [DataRow("https://[::ffff:192.0.2.0]/catalog")]
    [DataRow("https://[::ffff:192.0.2.255]/catalog")]
    [DataRow("https://[::ffff:127.0.0.1]:8443/catalog")]
    [DataRow("https://[0:0:0:0:0:ffff:192.0.2.10]/catalog")]
    [DataRow("https://[::1]/catalog")]
    [DataRow("https://[2001:db8::1]/catalog")]
    [DataRow("https://books.example.org/catalog")]
    [DataRow("https://books123.example.org/catalog")]
    [DataRow("https://books.0xAB.example.org/catalog")]
    [DataRow("https://books.example123.org/catalog")]
    [DataRow("https://books.0xG./catalog")]
    public void Resource_PreservesOriginalUrl(string url)
    {
        var xml = Record($"""<datafield tag="856">{Subfield(url)}</datafield>""");
        using var doc = new HtmlParser().ParseDocument(MarcXmlRenderer.TransformFile(xml, Stylesheet));
        AssertLink(doc.QuerySelectorAll(".val > a").Single(), url, url);
    }

    [DataTestMethod]
    [DataRow("books.0xAB")]
    [DataRow("books.0xab")]
    [DataRow("books.0XAB")]
    [DataRow("books.0xAB.")]
    [DataRow("books.0x")]
    [DataRow("books.0X.")]
    [DataRow("books.123")]
    [DataRow("books.123.")]
    [DataRow("books.077")]
    [DataRow("books.09")]
    [DataRow("books.%30xAB")]
    [DataRow("%65xample.org")]
    [DataRow("0177.0.0.1")]
    [DataRow("0x7f000001")]
    [DataRow("127.1")]
    [DataRow("127.0.0.256")]
    [DataRow("[::ffff:192.0.2.09]")]
    [DataRow("[::ffff:192.0.2.010]")]
    [DataRow("[::ffff:192.0.2.00]")]
    [DataRow("[::ffff:192.00.2.10]")]
    [DataRow("[::ffff:0192.0.2.10]")]
    [DataRow("[::ffff:192.0.02.10]")]
    [DataRow("[::ffff:192.0.2.256]")]
    [DataRow("[::ffff:192.0.2.010]:8443")]
    [DataRow("[::ffff:192.0.10]")]
    [DataRow("[::ffff:192.0.2.10.1]")]
    [DataRow("[::ffff:192..2.10]")]
    [DataRow("[::ffff:192.0.2.0xA]")]
    [DataRow("[::ffff:192.0.2.\u0661]")]
    [DataRow("[2001:db8::010.0.2.10]")]
    [DataRow("[::1/64]")]
    [DataRow("[::1]extra")]
    [DataRow("[::1]]")]
    [DataRow("[::1][::1]:443")]
    [DataRow("[fe80::1%25eth0]")]
    public void AmbiguousOrInvalidHost_RemainsText(string host)
    {
        var url = $"https://{host}/catalog";
        var xml = Record($"""<datafield tag="856">{Subfield(url)}</datafield>""");
        using var doc = new HtmlParser().ParseDocument(MarcXmlRenderer.TransformFile(xml, Stylesheet));
        var value = doc.QuerySelectorAll(".sf > .val").Single();
        Assert.AreEqual(url, value.TextContent);
        Assert.AreEqual(0, value.ChildElementCount);
        Assert.AreEqual(1, value.Attributes.Length);
        Assert.IsNull(doc.QuerySelector("a"));
    }

    [TestMethod]
    public void ResourceHosts_RequireUnambiguousHostAndPort()
    {
        string[] valid = ["https://[::1]:8080/book", "http://127.0.0.1/path", "https://books.example.org:443/",
            "https://example.org/a%22b%3Cc%3E"];
        string[] invalid = ["https://example.org:/", "http://127.1/", "https://books-.example.org/",
            "https://books.123/", "https://user@example.org/", "https://256.256.256.256/"];
        var fields = string.Concat(valid.Concat(invalid).Select(url => Subfield(url)));
        var xml = Record($"""<datafield tag="856">{fields}</datafield>""");
        using var doc = new HtmlParser().ParseDocument(MarcXmlRenderer.TransformFile(xml, Stylesheet));
        doc.QuerySelectorAll("a").Select(a => a.GetAttribute("href")).Should().Equal(valid);
    }

    [TestMethod]
    public void InvalidResources_RemainEncodedText()
    {
        string[] invalid = ["", "  ", "javascript:alert(1)", "data:text/html,<script>alert(1)</script>",
            "vbscript:example", "file:///C:/example.txt", "ftp://example.org/resource", "mailto:someone@example.org",
            "//example.org/resource", "example.org/resource", "/resource", "https://", "https:///resource",
            "not a URL", "https://example.org/a b", "https://example.org/\tpath", "https://example.org/\npath",
            " https://example.org/", "https://example.org/\u007f", "https://example.org/%xz",
            "https://example.org:99999/", @"https://example.org\path", "https://bad..host/",
            "http:example.org", "https:/example.org", "http:////example.org", @"https:\\example.org",
            "https://?book", "http://#book", "https://:80/", "https://example.org:-1/", "https://example.org:abc/",
            "https://example.org/%", "https://example.org/?a=%a", "https://example.org/#%1z",
            "https://example.org/%C3%A9%20%zz", "https://example.org/<book>", "https://example.org/a\"b",
            "https://example.org/{book}", "https://example.org/a|b", "https://example.org/#one#two",
            "https://example.org/\" onclick=\"example", "https://example.org/<b>text</b>"];
        var xml = Record($"""<datafield tag="856">{string.Concat(invalid.Select(v => Subfield(v)))}</datafield>""");
        using var doc = new HtmlParser().ParseDocument(MarcXmlRenderer.TransformFile(xml, Stylesheet));
        var values = doc.QuerySelectorAll(".sf > .val");
        Assert.AreEqual(invalid.Length, values.Length);
        for (var i = 0; i < values.Length; i++)
        {
            Assert.AreEqual(0, values[i].ChildElementCount, invalid[i]);
            Assert.AreEqual(invalid[i].Replace('\t', ' ').Replace('\n', ' ').Trim(), values[i].TextContent);
        }
        Assert.IsNull(doc.QuerySelector("a, script, [onclick]"));
    }

    [TestMethod]
    public void ConcurrentRenders_KeepRecordDestinationsSeparate()
    {
        Parallel.For(1, 65, id =>
        {
            var resource = $"https://example.org/book/{id}";
            var xml = Record($"""
                <controlfield tag="001">{id}</controlfield>
                <controlfield tag="005">{id}</controlfield>
                <datafield tag="856">{Subfield(resource)}</datafield>
                """);
            var html = MarcXmlRenderer.TransformFile(xml, Stylesheet, id, $"/bib/{id}");
            using var doc = new HtmlParser().ParseDocument(html);
            var links = doc.QuerySelectorAll(".val > a");
            Assert.AreEqual(2, links.Length);
            AssertLink(links[0], id.ToString(), $"/bib/{id}");
            AssertLink(links[1], resource, resource);
        });
    }

    [DataTestMethod]
    [DataRow(null, "/bib/12")]
    [DataRow("", "/bib/12")]
    [DataRow("13", "/bib/12")]
    [DataRow("12x", "/bib/12")]
    [DataRow(" 12", "/bib/12")]
    [DataRow("012", "/bib/12")]
    [DataRow("12", null)]
    [DataRow("12", " ")]
    public void UnverifiedOrUnconfiguredId_PreservesControlfields(string? value, string? destination)
    {
        var field = value == null ? "" : $"""<controlfield tag="001">{value}</controlfield>""";
        var xml = Record(field + """<controlfield tag="005">12</controlfield>""");
        using var doc = new HtmlParser().ParseDocument(MarcXmlRenderer.TransformFile(xml, Stylesheet, 12, destination));
        Assert.IsNull(doc.QuerySelector("a"));
        Assert.AreEqual(value, doc.QuerySelector(".t[data-marc-tag='001']")?.Closest("tr")!.QuerySelector(".val")!.TextContent);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Review_UsesBuilderForEachAuthoritativeId(bool reReview)
    {
        var pair = new BibDupePair { LeftBibId = 12, RightBibId = 34 };
        var loader = new Mock<IRecordLoader>();
        var repo = new Mock<IBibDupePairRepository>();
        var decisions = new Mock<IDecisionStore>();
        var links = new Mock<IBibliographicLinkBuilder>(MockBehavior.Strict);
        RecordData Data(int id) => new() { BibXml = Record($"""<controlfield tag="001">{id}</controlfield>""") };
        loader.Setup(l => l.LoadAsync(12, 34)).ReturnsAsync((Data(12), Data(34)));
        repo.Setup(r => r.GetByBibIdsAsync(12, 34, "user", true)).ReturnsAsync(pair);
        repo.Setup(r => r.GetValidActionsAsync(12, 34, "user")).ReturnsAsync(Array.Empty<BibDupePairAction>());
        if (reReview)
            decisions.Setup(s => s.GetAsync("user", 12, 34)).ReturnsAsync(new PairDecision { Pair = pair });
        links.Setup(l => l.BuildLink(12)).Returns("/configured?left=12&view=full");
        links.Setup(l => l.BuildLink(34)).Returns("/configured/right/34");
        var service = new ReviewPageService(loader.Object, repo.Object, decisions.Object, Mock.Of<INextPairResolver>(),
            links.Object, new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider());

        var model = (await service.BuildAsync("user", 12, 34))!.Model;
        Assert.AreEqual(reReview, model.IsReReview);
        using var left = new HtmlParser().ParseDocument(model.LeftBibXml);
        using var right = new HtmlParser().ParseDocument(model.RightBibXml);
        AssertLink(left.QuerySelectorAll("a").Single(), "12", "/configured?left=12&view=full");
        AssertLink(right.QuerySelectorAll("a").Single(), "34", "/configured/right/34");
    }

    [TestMethod]
    public void Transform_ProhibitsDocumentTypes()
    {
        Assert.ThrowsException<XmlException>(() => MarcXmlRenderer.TransformFile(
            "<!DOCTYPE record SYSTEM 'urn:unavailable'>" + Record(""), Stylesheet));
    }

    [DataTestMethod]
    [DataRow("""<xsl:value-of select="document('urn:unavailable')"/>""")]
    [DataRow("""<xsl:value-of select="test:Value()"/>""")]
    public void Transform_DoesNotAllowDocumentsOrScripts(string expression)
    {
        var style = $"""
            <xsl:stylesheet version="1.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                xmlns:msxsl="urn:schemas-microsoft-com:xslt" xmlns:test="urn:test">
                <msxsl:script language="C#" implements-prefix="test">public string Value() => "value";</msxsl:script>
                <xsl:template match="/">{expression}</xsl:template>
            </xsl:stylesheet>
            """;
        Action transform = () => MarcXmlRenderer.Transform(Record(""), style);
        transform.Should().Throw<XsltException>().WithMessage("*prohibited*");
    }
}
