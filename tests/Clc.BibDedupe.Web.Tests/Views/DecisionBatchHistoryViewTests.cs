using AngleSharp.Html.Parser;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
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
using Moq;

namespace Clc.BibDedupe.Web.Tests.Views;

[TestClass]
public class DecisionBatchHistoryViewTests
{
    [TestMethod]
    public async Task Renders_Recovery_Separately_From_Active_And_Terminal_Batches()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var diagnostic = new string('x', 175) + " Verify the survivor index.";
        var success = new DecisionBatchResult
        {
            LeftBibId = 10, RightBibId = 20, Action = BibDupePairAction.KeepLeft, Succeeded = true, ProcessedAt = now
        };
        var failure = success with { RightBibId = 30, Succeeded = false, ErrorMessage = "Pair is unavailable." };
        var active = new DecisionBatchHistory { BatchId = 1, StartedAt = now };
        var recovering = active with { BatchId = 2, FailureMessage = diagnostic, Results = [success] };
        var batches = new[]
        {
            active,
            recovering,
            active with { BatchId = 3, CompletedAt = now, Results = [success] },
            active with { BatchId = 4, CompletedAt = now, Results = [success, failure] },
            active with { BatchId = 5, FailedAt = now },
            recovering with { BatchId = 6, FailedAt = now }
        };

        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(DecisionBatchHistoryViewModel).Assembly);
        builder.Services.AddSingleton(Mock.Of<IBibliographicLinkBuilder>());
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var context = new ActionContext(
            new DefaultHttpContext { RequestServices = services }, new RouteData(), new ActionDescriptor());
        var view = services.GetRequiredService<IRazorViewEngine>()
            .GetView(null, "/Views/Decisions/Batches.cshtml", isMainPage: false);
        Assert.IsTrue(view.Success);
        var viewData = new ViewDataDictionary<DecisionBatchHistoryViewModel>(
            services.GetRequiredService<IModelMetadataProvider>(), new ModelStateDictionary())
        {
            Model = new DecisionBatchHistoryViewModel { Batches = batches }
        };
        var tempData = services.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(context.HttpContext);
        using var output = new StringWriter();
        await view.View.RenderAsync(new ViewContext(context, view.View, viewData, tempData, output, new HtmlHelperOptions()));

        var page = new HtmlParser().ParseDocument(output.ToString());
        var cards = page.QuerySelectorAll("section.card");
        CollectionAssert.AreEqual(new[] { "In progress", "Awaiting recovery", "Completed", "Completed", "Failed", "Failed" },
            cards.Select(card => card.QuerySelector(".card-header .badge")!.TextContent).ToArray());
        cards[1].QuerySelector(".card-header")!.TextContent.Should().NotContain("| Failed");
        cards[1].TextContent.Should().Contain("Recovery is required before you can submit another batch.");
        cards[1].QuerySelector(".batch-details")!.TextContent.Should().Contain(diagnostic);
        cards[3].QuerySelector(".batch-summary-text")!.TextContent.Should().Contain("1 success and 1 failure");
        cards[5].QuerySelector(".card-header")!.TextContent.Should().Contain("| Failed");
        cards[5].QuerySelector(".batch-details")!.TextContent.Should().Contain(diagnostic);
        cards[5].TextContent.Should().Contain("Succeeded 1");
    }
}
