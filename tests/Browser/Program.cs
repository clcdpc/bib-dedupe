using System.Security.Claims;
using System.Xml.Linq;
using Clc.BibDedupe.Web.Authorization;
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
builder.Services.AddAuthentication("Cookies").AddCookie("Cookies", options =>
{
    // Exercise AccountController's actual sign-out POST without an external identity provider.
    options.Events.OnSigningOut = context =>
    {
        context.HttpContext.Session.SetString("SignedOut", "true");
        return Task.CompletedTask;
    };
    options.Events.OnRedirectToLogin = context => { context.Response.StatusCode = 401; return Task.CompletedTask; };
    options.Events.OnRedirectToAccessDenied = context => { context.Response.StatusCode = 403; return Task.CompletedTask; };
});
builder.Services.AddAuthorization(options =>
    options.AddPolicy("AuthorizedUser", policy => policy.RequireAuthenticatedUser().RequireRole("Reviewer")));
builder.Services.AddHttpContextAccessor();
builder.Services.AddDistributedMemoryCache();
builder.Services.AddSession();
builder.Services.AddScoped<IBibliographicLinkBuilder, BibliographicLinkBuilder>();
builder.Services.AddScoped<Microsoft.Extensions.Options.IOptions<BibliographicRecordLinkOptions>>(services =>
{
    var headers = services.GetRequiredService<IHttpContextAccessor>().HttpContext!.Request.Headers;
    var options = new BibliographicRecordLinkOptions
    {
        UrlTemplate = headers.ContainsKey("X-Test-No-Leap") ? null : headers["X-Test-Leap"].FirstOrDefault() ?? "/bib/{0}"
    };
    return Microsoft.Extensions.Options.Options.Create(options);
});
builder.Services.AddSingleton<IBibDupePairRepository, TestFileBibDupePairRepository>();
builder.Services.AddSingleton<TestFileRecordLoader>();
builder.Services.AddSingleton<IRecordLoader, BrowserRecordLoader>();
builder.Services.AddSingleton<IDecisionStore, BrowserDecisionStore>();
builder.Services.AddSingleton<IDeletionReviewFlagStore, BrowserFlags>();
builder.Services.AddSingleton<IDecisionSubmissionService, BrowserBatches>();
builder.Services.AddSingleton<IDecisionBatchHistoryService, BrowserBatches>();
builder.Services.AddSingleton<IPairAssignmentStore, InMemoryPairAssignmentStore>();
builder.Services.AddSingleton<ICurrentPairStore, SessionCurrentPairStore>();
builder.Services.AddSingleton<IPairFilterStore, SessionPairFilterStore>();
builder.Services.AddScoped<INextPairResolver, NextPairResolver>();
builder.Services.AddScoped<IReviewPageService, ReviewPageService>();
builder.Services.AddScoped<IPostDecisionNavigationService, PostDecisionNavigationService>();

var app = builder.Build();
app.UsePathBase("/library");
app.UseStaticFiles();
app.UseRouting();
app.UseSession();
app.Use(async (context, next) =>
{
    var email = context.Request.Headers["X-Test-Reviewer"].FirstOrDefault() ?? "reviewer@example.test";
    if (context.Request.Headers.ContainsKey("X-Test-Login"))
        context.Session.Remove("SignedOut");
    if (email != "anonymous" && context.Session.GetString("SignedOut") is null)
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim(ClaimTypes.Email, email), new Claim(ClaimTypes.Role, email == "denied" ? "Guest" : "Reviewer")],
            "BrowserTest"));
    await next();
});
app.Use(PendingCountChallenge.HandleAsync);
app.UseAuthorization();
app.MapGet("/bib/{id:int}", (int id) => $"Bib {id}");
app.MapGet("/resource/{id:int}", (int id) => $"Resource {id}");
app.MapDefaultControllerRoute();
app.Run("http://127.0.0.1:5180");

sealed class BrowserDecisionStore(IHttpContextAccessor accessor) : SessionDecisionStore(accessor), IDecisionStore
{
    private readonly IHttpContextAccessor _accessor = accessor;

    // Simulate catalog details disappearing after a decision was queued.
    async Task<PairDecision?> IDecisionStore.GetAsync(string userId, int leftBibId, int rightBibId)
    {
        var decision = await GetAsync(userId, leftBibId, rightBibId);
        if (decision is null || !_accessor.HttpContext!.Request.Headers.ContainsKey("X-Test-Missing-Catalog"))
            return decision;

        return new PairDecision
        {
            Pair = decision.Pair,
            Action = decision.Action,
            QueueVersion = decision.QueueVersion,
            CatalogDetailsAvailable = false
        };
    }

    // Fail only the supplementary warning query. Badge reads and queue writes stay real.
    Task<int> IDecisionStore.CountPendingAsync(string userId) =>
        _accessor.HttpContext!.Request.Headers.ContainsKey("X-Test-Count-Timeout")
            ? Task.FromException<int>(new TimeoutException("Isolated warning count timeout"))
            : CountAsync(userId);
}

sealed class BrowserFlags(IHttpContextAccessor accessor) : IDeletionReviewFlagStore
{
    private readonly Dictionary<(string Email, int Bib), DeletionReviewFlag> flags = new();

    public Task<IReadOnlyList<DeletionReviewFlag>> GetAllAsync(string email)
    {
        lock (flags)
            return Task.FromResult<IReadOnlyList<DeletionReviewFlag>>(flags.Where(f => f.Key.Email == email)
                .Select(f => f.Value).ToList());
    }

    public async Task<IReadOnlySet<int>> GetFlaggedIdsAsync(string email, int left, int right) =>
        (await GetAllAsync(email)).Select(f => f.BibId).ToHashSet();

    public Task SaveAsync(string email, int bibId, string? title)
    {
        lock (flags)
            flags.TryAdd((email, bibId), new DeletionReviewFlag
            {
                BibId = bibId,
                Title = accessor.HttpContext!.Request.Headers.ContainsKey("X-Test-No-Title") ? null : title,
                Version = Guid.NewGuid().ToByteArray(),
                CreatedAt = DateTimeOffset.UtcNow
            });
        return Task.CompletedTask;
    }

    public Task<bool> RemoveAsync(string email, int bibId, byte[] version)
    {
        lock (flags)
            return Task.FromResult(flags.TryGetValue((email, bibId), out var flag) &&
                flag.Version.SequenceEqual(version) && flags.Remove((email, bibId)));
    }
}

sealed class BrowserBatches(IDecisionStore store, IHttpContextAccessor accessor) : IDecisionSubmissionService, IDecisionBatchHistoryService
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DecisionBatchStatus> batches = new();

    public Task<DecisionBatchStatus?> GetCurrentBatchAsync(string userEmail) =>
        Task.FromResult(batches.GetValueOrDefault(userEmail));
    public async Task<DecisionSubmissionResult> SubmitAsync(string userEmail, IReadOnlySet<string> expectedQueue)
    {
        var queued = (await store.GetAllAsync(userEmail)).ToList();
        if (queued.Count == 0) return DecisionSubmissionResult.NoDecisions();
        if (!expectedQueue.SetEquals(queued.Select(d =>
                DecisionQueueSnapshot.Entry(d.Pair.LeftBibId, d.Pair.RightBibId, d.QueueVersion!))))
            return DecisionSubmissionResult.QueueChanged();

        foreach (var d in queued)
            await store.RemoveAsync(userEmail, d.Pair.LeftBibId, d.Pair.RightBibId, d.QueueVersion!);
        var batch = new DecisionBatchStatus { BatchId = 1, StartedAt = DateTimeOffset.UtcNow, JobId = "test" };
        if (accessor.HttpContext!.Request.Headers.ContainsKey("X-Test-Show-Batch"))
            batches[userEmail] = batch;
        return DecisionSubmissionResult.Started(batch);
    }

    public Task<IReadOnlyList<DecisionBatchHistory>> GetHistoryAsync(string userEmail)
    {
        var time = DateTimeOffset.UnixEpoch;
        var result = new DecisionBatchResult
        {
            LeftBibId = 1,
            RightBibId = 2,
            Action = BibDupePairAction.NotDuplicate,
            Succeeded = true,
            ProcessedAt = time
        };
        return Task.FromResult<IReadOnlyList<DecisionBatchHistory>>(
            [new DecisionBatchHistory { BatchId = 1, StartedAt = time, CompletedAt = time, Results = [result] }]);
    }
}

sealed class BrowserRecordLoader(TestFileRecordLoader samples, IHttpContextAccessor accessor) : IRecordLoader
{
    public HoldingsOutcome CheckHoldings(int bibId) =>
        accessor.HttpContext!.Request.Headers[$"X-Test-Holdings-{bibId}"].ToString() switch
        {
            "empty" => HoldingsOutcome.Empty,
            "items" => HoldingsOutcome.HasItems,
            _ => HoldingsOutcome.Unknown
        };

    public async Task<(RecordData Left, RecordData Right)> LoadAsync(int leftBibId, int rightBibId)
    {
        var (left, right) = await samples.LoadAsync(leftBibId, rightBibId);
        AddLinks(left, leftBibId, true);
        AddLinks(right, rightBibId, false);
        foreach (var (record, id) in new[] { (left, leftBibId), (right, rightBibId) })
        {
            if (!accessor.HttpContext!.Request.Headers.ContainsKey($"X-Test-Holdings-{id}")) continue;
            record.Holdings = CheckHoldings(id);
            if (record.Holdings != HoldingsOutcome.HasItems) record.Items.Clear();
        }
        return (left, right);
    }

    private void AddLinks(RecordData data, int id, bool extraField)
    {
        XNamespace marc = "http://www.loc.gov/MARC21/slim";
        var xml = XDocument.Parse(data.BibXml);
        var record = xml.Descendants(marc + "record").Single();
        record.Elements(marc + "controlfield").Single(f => (string?)f.Attribute("tag") == "001").Value = id.ToString();
        var url = $"http://127.0.0.1:5180/resource/{id}";
        XElement Subfield(string code, string value) => new(marc + "subfield", new XAttribute("code", code), value);
        if (accessor.HttpContext!.Request.Headers.TryGetValue("X-Test-Comparison", out var orientation))
        {
            var first = extraField != (orientation == "reverse");
            var counts = accessor.HttpContext.Request.Headers["X-Test-Item-Counts"].ToString().Split(',');
            if (counts.Length == 2 && int.TryParse(counts[first ? 0 : 1], out var count) && count is >= 0 and <= 1000)
                data.Items = Enumerable.Repeat(data.Items[0], count).ToList();

            record.Elements(marc + "datafield").Remove();
            void Field(string tag, params XElement[] parts) =>
                record.Add(new XElement(marc + "datafield", new XAttribute("tag", tag), parts));
            void Source(string key, params string[] notes) => Field("037",
                [Subfield("a", key), Subfield("b", "Supplier"), .. notes.Select(n => Subfield("n", n))]);

            Field("020", Subfield("a", first ? "9780316154079" : "0316154075"));
            Field("020", Subfield("a", first ? "0316154075" : "9780316154079"));
            if (first) Source("EXTRA");
            Source("SHARED");
            if (first)
                Source("ORDER", "Inserted", "Unchanged", "Description A");
            else
                Source("ORDER", "Unchanged", "Description B " + new string('x', 125));
            Source("TIE", first ? "A" : "B");
            if (!first) Source("TIE", "C");
            for (var i = 0; i < 100; i++)
                Field("500", Subfield("a", $"Note {i} " + new string('x', first ? i * 2 : 13)));
            if (first)
                for (var i = 0; i < 40; i++) Field("650", Subfield("a", $"Subject {i}"));

            // The renderer normalizes the invalid whitespace-padded value to the same visible text.
            const string shared = "http://127.0.0.1:5180/resource/42";
            Field("856", Subfield("u", first ? shared : $" {shared} "));
            Field("856", Subfield("u", shared + "?long=" + new string('y', 220)));
            data.BibXml = xml.ToString();
            return;
        }
        record.Add(new XElement(marc + "datafield", new XAttribute("tag", "856"),
            Subfield("u", url + "?format=audio&title=a%20book#part-2"), Subfield("y", "Check availability"),
            Subfield("u", "/relative"), Subfield("u", url + "?format=ebook")));
        if (extraField)
            record.Add(new XElement(marc + "datafield", new XAttribute("tag", "856"),
                Subfield("u", url + "?long=" + new string('x', 200))));
        if (accessor.HttpContext!.Request.Headers.ContainsKey("X-Test-Resources"))
            record.Add(new XElement(marc + "datafield", new XAttribute("tag", "856"),
                Subfield("u", "https://catalog.example.org/search?q=Les%20Mis%C3%A9rables"),
                Subfield("u", "https://books.0xAB/catalog"),
                Subfield("u", "https://catalog.example.org/Les%20Mis%c3%a9rables?name=a%2Fb&name=c%3Fd#Caf%C3%A9%20Music"),
                Subfield("u", "https://books.0Xab./catalog"),
                Subfield("u", "https://books.0x/catalog"),
                Subfield("u", "https://books.09/catalog"),
                Subfield("u", "https://[::ffff:192.0.2.09]/catalog"),
                Subfield("u", "https://[::ffff:192.0.2.010]/catalog"),
                Subfield("u", "https://[::ffff:192.0.2.10]/catalog"),
                Subfield("u", "https://[::ffff:127.0.0.1]:8443/catalog"),
                Subfield("u", "https://[::ffff:127.0.0.1]:443/Les%20Mis%c3%a9rables"),
                Subfield("u", "https://books.0xAB.example.org/catalog")));
        data.BibXml = xml.ToString();
    }
}
