using System.Security.Claims;
using System.Xml.Linq;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Options;
using Clc.BibDedupe.Web.Services;

// Exercise the app's controllers and compiled Razor views with the bundled test data only.
Directory.SetCurrentDirectory(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Clc.BibDedupe.Web"));
// Load the web project's static assets manifest, including the Pair List's scoped CSS.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ApplicationName = typeof(PairsController).Assembly.GetName().Name
});
builder.WebHost.UseStaticWebAssets();
builder.Services.AddControllersWithViews();
builder.Services.AddAuthorization(options =>
    options.AddPolicy("AuthorizedUser", policy => policy.RequireAuthenticatedUser()));
builder.Services.AddHttpContextAccessor();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession();
builder.Services.AddScoped<IBibliographicLinkBuilder>(services =>
{
    var headers = services.GetRequiredService<IHttpContextAccessor>().HttpContext!.Request.Headers;
    var options = new BibliographicRecordLinkOptions
    {
        UrlTemplate = headers.ContainsKey("X-Test-No-Leap") ? null : "/bib/{0}"
    };
    return new BibliographicLinkBuilder(Microsoft.Extensions.Options.Options.Create(options));
});
builder.Services.AddSingleton<IBibDupePairRepository, TestFileBibDupePairRepository>();
builder.Services.AddSingleton<TestFileRecordLoader>();
builder.Services.AddSingleton<IRecordLoader, BrowserRecordLoader>();
builder.Services.AddSingleton<IDecisionStore, SessionDecisionStore>();
builder.Services.AddSingleton<IPairAssignmentStore, InMemoryPairAssignmentStore>();
builder.Services.AddSingleton<ICurrentPairStore, SessionCurrentPairStore>();
builder.Services.AddSingleton<IPairFilterStore, SessionPairFilterStore>();
builder.Services.AddScoped<INextPairResolver, NextPairResolver>();
builder.Services.AddScoped<IReviewPageService, ReviewPageService>();
builder.Services.AddScoped<IPostDecisionNavigationService, PostDecisionNavigationService>();

var app = builder.Build();
app.UseStaticFiles();
app.UseSession();
app.Use(async (context, next) =>
{
    context.User = new ClaimsPrincipal(new ClaimsIdentity(
        [new Claim(ClaimTypes.Email, "reviewer@example.test")], "BrowserTest"));
    await next();
});
app.UseAuthorization();
app.MapGet("/bib/{id:int}", (int id) => $"Bib {id}");
app.MapGet("/resource/{id:int}", (int id) => $"Resource {id}");
app.MapDefaultControllerRoute();
app.Run("http://127.0.0.1:5180");

sealed class BrowserRecordLoader(TestFileRecordLoader samples) : IRecordLoader
{
    public async Task<(RecordData Left, RecordData Right)> LoadAsync(int leftBibId, int rightBibId)
    {
        var (left, right) = await samples.LoadAsync(leftBibId, rightBibId);
        AddLinks(left, leftBibId, true);
        AddLinks(right, rightBibId, false);
        return (left, right);
    }

    private static void AddLinks(RecordData data, int id, bool extraField)
    {
        XNamespace marc = "http://www.loc.gov/MARC21/slim";
        var xml = XDocument.Parse(data.BibXml);
        var record = xml.Descendants(marc + "record").Single();
        record.Elements(marc + "controlfield").Single(f => (string?)f.Attribute("tag") == "001").Value = id.ToString();
        var url = $"http://127.0.0.1:5180/resource/{id}";
        XElement Subfield(string code, string value) => new(marc + "subfield", new XAttribute("code", code), value);
        record.Add(new XElement(marc + "datafield", new XAttribute("tag", "856"),
            Subfield("u", url + "?format=audio&title=a%20book#part-2"), Subfield("y", "Check availability"),
            Subfield("u", "/relative"), Subfield("u", url + "?format=ebook")));
        if (extraField)
            record.Add(new XElement(marc + "datafield", new XAttribute("tag", "856"),
                Subfield("u", url + "?long=" + new string('x', 200))));
        data.BibXml = xml.ToString();
    }
}
