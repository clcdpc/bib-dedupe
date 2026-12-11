using AngleSharp.Html.Dom;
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

namespace Clc.BibDedupe.Web.Tests.TestUtilities;

internal static class DecisionViewRenderer
{
    public static async Task<IHtmlDocument> RenderAsync(string viewName, object model)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(DecisionBatchHistoryViewModel).Assembly);
        builder.Services.AddSingleton(Mock.Of<IBibliographicLinkBuilder>());
        await using var app = builder.Build();
        using var scope = app.Services.CreateScope();
        var services = scope.ServiceProvider;
        var routeData = new RouteData();
        routeData.Routers.Add(new RouteCollection());
        var context = new ActionContext(
            new DefaultHttpContext { RequestServices = services }, routeData, new ActionDescriptor());
        var view = services.GetRequiredService<IRazorViewEngine>()
            .GetView(null, $"/Views/Decisions/{viewName}.cshtml", isMainPage: false);
        Assert.IsTrue(view.Success);
        var viewData = new ViewDataDictionary(
            services.GetRequiredService<IModelMetadataProvider>(), new ModelStateDictionary()) { Model = model };
        var tempData = services.GetRequiredService<ITempDataDictionaryFactory>().GetTempData(context.HttpContext);
        using var output = new StringWriter();
        await view.View.RenderAsync(new ViewContext(context, view.View, viewData, tempData, output, new HtmlHelperOptions()));
        return new HtmlParser().ParseDocument(output.ToString());
    }
}
