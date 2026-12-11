using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Clc.BibDedupe.Web.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Clc.BibDedupe.Web.Tests.Views;

[TestClass]
public class MatchPointsViewTests
{
    [TestMethod]
    public async Task Render_ShowsMatchValuesAsLiteralTooltipText()
    {
        const string firstValue = "\"Reader's copy\" & <Volume>I</Volume> &amp;";
        const string secondValue = "\"Editor's notes\" & <Appendix>II</Appendix> &lt;draft&gt;";
        var parser = new HtmlParser();
        var document = parser.ParseDocument(await RenderMatchPointsAsync(
            new PairMatch { MatchType = "Title", MatchValue = firstValue },
            new PairMatch { MatchType = "Title", MatchValue = secondValue }));

        CollectionAssert.AreEqual(
            new[] { "div", "div", "span", "span" },
            document.Body!.QuerySelectorAll("*").Select(element => element.LocalName).ToArray());
        var badge = document.QuerySelectorAll(".match-point-badge").Single();
        CollectionAssert.AreEquivalent(
            new[] { "class", "data-bs-toggle", "data-bs-container", "data-bs-html", "data-match-values",
                "data-match-label", "role", "tabindex", "title" },
            badge.Attributes.Select(attribute => attribute.LocalName).ToArray());
        Assert.AreEqual("tooltip", badge.GetAttribute("data-bs-toggle"));
        Assert.AreEqual("true", badge.GetAttribute("data-bs-html"));
        Assert.AreEqual($"{firstValue}\n{secondValue}", badge.GetAttribute("data-match-values"));
        Assert.AreEqual($": {firstValue}, {secondValue}", document.QuerySelector(".visually-hidden")!.TextContent);

        // Bootstrap parses the title again as HTML after the browser decodes the attribute.
        var tooltip = parser.ParseDocument(badge.GetAttribute("title")!).Body!;
        var nodes = tooltip.ChildNodes;
        Assert.AreEqual(3, nodes.Length, "Expected two text nodes and one line break in the tooltip.");
        Assert.AreEqual(NodeType.Text, nodes[0].NodeType);
        Assert.AreEqual(firstValue, nodes[0].TextContent);
        Assert.AreEqual("<br>", tooltip.Children.Single().OuterHtml);
        Assert.AreEqual(NodeType.Text, nodes[2].NodeType);
        Assert.AreEqual(secondValue, nodes[2].TextContent);
    }

    [TestMethod]
    public async Task Render_ShowsFallbackWhenMatchValueIsEmpty()
    {
        var markup = await RenderMatchPointsAsync(new PairMatch { MatchType = "ISBN", MatchValue = "" });
        var document = new HtmlParser().ParseDocument(markup);
        var badge = document.QuerySelectorAll(".match-point-badge").Single();

        Assert.AreEqual("No match value", badge.GetAttribute("title"));
        Assert.AreEqual(string.Empty, badge.GetAttribute("data-match-values"));
        Assert.IsNull(document.QuerySelector(".visually-hidden"));
    }

    private static async Task<string> RenderMatchPointsAsync(params PairMatch[] matches)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PairMatch).Assembly);
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;

        var context = new ActionContext(
            new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor());
        var view = services.GetRequiredService<IRazorViewEngine>()
            .GetView(null, "/Views/Shared/_MatchPoints.cshtml", isMainPage: false);
        Assert.IsTrue(view.Success, "The compiled _MatchPoints partial should resolve.");

        var viewData = new ViewDataDictionary<IEnumerable<PairMatch>>(
            services.GetRequiredService<IModelMetadataProvider>(), new ModelStateDictionary())
        {
            Model = matches
        };
        var tempData = services.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(context.HttpContext);
        using var output = new StringWriter();
        await view.View.RenderAsync(new ViewContext(context, view.View, viewData, tempData, output, new HtmlHelperOptions()));
        return output.ToString();
    }
}
