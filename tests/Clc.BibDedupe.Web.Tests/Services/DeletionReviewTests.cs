using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.AspNetCore.DataProtection;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DeletionReviewTests
{
    private const string Email = "one@example.test";
    private readonly Mock<IRecordLoader> loader = new(MockBehavior.Strict);
    private readonly Mock<IBibDupePairRepository> pairs = new(MockBehavior.Strict);
    private readonly Mock<IDecisionStore> decisions = new(MockBehavior.Strict);
    private readonly Mock<IDeletionReviewFlagStore> flags = new(MockBehavior.Strict);
    private readonly BibDupePair pair = new() { LeftBibId = 10, RightBibId = 20, LeftTitle = "A", RightTitle = "B" };
    private readonly ReviewPageService service;

    public DeletionReviewTests()
    {
        service = new ReviewPageService(loader.Object, pairs.Object, decisions.Object, Mock.Of<INextPairResolver>(MockBehavior.Strict),
            Mock.Of<IBibliographicLinkBuilder>(), new EphemeralDataProtectionProvider(), flags.Object);
        decisions.Setup(d => d.GetAsync(Email, 10, 20)).ReturnsAsync((PairDecision?)null);
        pairs.Setup(p => p.GetByBibIdsAsync(10, 20, Email, true)).ReturnsAsync(pair);
        pairs.Setup(p => p.GetValidActionsAsync(10, 20, Email)).ReturnsAsync(Array.Empty<BibDupePairAction>());
        flags.Setup(f => f.GetFlaggedIdsAsync(Email, 10, 20)).ReturnsAsync(new HashSet<int>());
    }

    private async Task<IndexViewModel> Render(HoldingsOutcome left = HoldingsOutcome.Empty, HoldingsOutcome right = HoldingsOutcome.Empty)
    {
        static RecordData Record(HoldingsOutcome outcome) => new()
        {
            BibXml = """<record xmlns="http://www.loc.gov/MARC21/slim"><leader>Leader</leader></record>""",
            Holdings = outcome
        };
        loader.Setup(l => l.LoadAsync(10, 20)).ReturnsAsync((Record(left), Record(right)));
        return (await service.BuildAsync(Email, 10, 20))!.Model;
    }

    [DataTestMethod]
    [DataRow(HoldingsOutcome.Empty, HoldingsOutcome.HasItems, true, false)]
    [DataRow(HoldingsOutcome.Unknown, HoldingsOutcome.Empty, false, true)]
    [DataRow(HoldingsOutcome.HasItems, HoldingsOutcome.Unknown, false, false)]
    [DataRow(HoldingsOutcome.Empty, HoldingsOutcome.Empty, true, true)]
    public async Task Eligibility_is_per_record(HoldingsOutcome left, HoldingsOutcome right, bool allowLeft, bool allowRight)
    {
        var model = await Render(left, right);
        Assert.AreEqual(allowLeft, model.LeftFlag.Token != null);
        Assert.AreEqual(allowRight, model.RightFlag.Token != null);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Both_targets_save_independently_without_changing_the_pair(bool queued)
    {
        if (queued) decisions.Setup(d => d.GetAsync(Email, 10, 20)).ReturnsAsync(new PairDecision { Pair = pair });
        var model = await Render();
        foreach (var (id, token, title) in new[] { (10, model.LeftFlag.Token, "A"), (20, model.RightFlag.Token, "B") })
        {
            loader.Setup(l => l.CheckHoldings(id)).Returns(HoldingsOutcome.Empty);
            flags.Setup(f => f.SaveAsync(Email, id, title)).Returns(Task.CompletedTask);
            Assert.AreEqual(FlagResult.Saved, await service.FlagAsync(Email, 10, 20, id, token!));
            flags.Verify(f => f.SaveAsync(Email, id, title), Times.Once);
        }

        flags.Setup(f => f.GetFlaggedIdsAsync(Email, 10, 20)).ReturnsAsync(new HashSet<int> { 20 });
        var refreshed = await Render(HoldingsOutcome.Empty, HoldingsOutcome.HasItems);
        Assert.IsTrue(refreshed.RightFlag.Flagged);
        Assert.IsNull(refreshed.RightFlag.Token);
        Assert.IsNotNull(refreshed.LeftFlag.Token);
        Assert.AreEqual(queued, refreshed.IsReReview);
    }

    [TestMethod]
    public async Task Tampered_context_or_lost_pair_access_cannot_trigger_lookup_or_save()
    {
        var token = (await Render()).LeftFlag.Token!;
        Assert.AreEqual(FlagResult.Invalid, await service.FlagAsync(Email, 10, 20, 20, token));
        Assert.AreEqual(FlagResult.Invalid, await service.FlagAsync(Email, 10, 20, 999, token));
        Assert.AreEqual(FlagResult.Invalid, await service.FlagAsync(Email, 10, 30, 10, token));
        Assert.AreEqual(FlagResult.Invalid, await service.FlagAsync("other", 10, 20, 10, token));
        Assert.AreEqual(FlagResult.Invalid, await service.FlagAsync(Email, 10, 20, 10, "invalid"));
        pairs.Setup(p => p.GetByBibIdsAsync(10, 20, Email, true)).ReturnsAsync((BibDupePair?)null);
        Assert.AreEqual(FlagResult.Unavailable, await service.FlagAsync(Email, 10, 20, 10, token));
    }

    [DataTestMethod]
    [DataRow(HoldingsOutcome.HasItems, FlagResult.HasItems)]
    [DataRow(HoldingsOutcome.Unknown, FlagResult.Unverified)]
    public async Task Submission_rechecks_holdings(HoldingsOutcome current, FlagResult expected)
    {
        var token = (await Render()).LeftFlag.Token!;
        loader.Setup(l => l.CheckHoldings(10)).Returns(current);
        Assert.AreEqual(expected, await service.FlagAsync(Email, 10, 20, 10, token));
    }

    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(false, true)]
    public async Task Retained_flag_is_visible_independently_of_decision_summary(bool queued, bool active)
    {
        var batch = active ? new DecisionBatchStatus { JobId = "job", StartedAt = DateTimeOffset.Now } : null;
        var model = DecisionIndexViewModel.Create(queued ? [new PairDecision { Pair = pair }] : [], batch,
            [new DeletionReviewFlag { BibId = 777, Version = new byte[8] }]);
        using var page = await DecisionViewRenderer.RenderAsync("Index", model);
        var section = page.QuerySelector("#deletion-review-flags")!;
        StringAssert.Contains(section.TextContent, "Flagged for deletion review");
        StringAssert.Contains(section.TextContent, "777");
        Assert.IsNull(section.QuerySelector("a"));
        Assert.AreEqual("777", section.QuerySelector("input[name=bibId]")!.GetAttribute("value"));
        Assert.AreEqual(queued ? 1 : 0, model.Summary.Total);
        Assert.AreEqual(queued, page.QuerySelector("#submit-decisions:not([disabled])") != null);
    }
}
