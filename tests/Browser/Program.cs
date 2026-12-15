using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Options;
using Clc.BibDedupe.Web.Services;

// Exercise the app's controllers and compiled Razor views with the bundled test data only.
Directory.SetCurrentDirectory(Path.Combine(AppContext.BaseDirectory, "../../../../../src/Clc.BibDedupe.Web"));
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseStaticWebAssets();
builder.Services.AddControllersWithViews().AddApplicationPart(typeof(PairsController).Assembly);
builder.Services.AddAuthorization(options =>
    options.AddPolicy("AuthorizedUser", policy => policy.RequireAuthenticatedUser()));
builder.Services.AddHttpContextAccessor();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession();
builder.Services.Configure<BibliographicRecordLinkOptions>(options => options.UrlTemplate = "/bib/{0}");
builder.Services.AddSingleton<IBibliographicLinkBuilder, BibliographicLinkBuilder>();
builder.Services.AddSingleton<IBibDupePairRepository, TestFileBibDupePairRepository>();
builder.Services.AddSingleton<IRecordLoader, TestFileRecordLoader>();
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
app.MapDefaultControllerRoute();
app.Run("http://127.0.0.1:5180");
