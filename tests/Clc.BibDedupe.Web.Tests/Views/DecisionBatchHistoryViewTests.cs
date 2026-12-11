using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Tests.TestUtilities;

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
        var finished = active with { BatchId = 7, ProcessingFinishedAt = now };
        var recovering = finished with { BatchId = 2, FailureMessage = diagnostic, Results = [success] };
        var batches = new[]
        {
            active,
            recovering,
            active with { BatchId = 3, CompletedAt = now, Results = [success] },
            active with { BatchId = 4, CompletedAt = now, Results = [success, failure] },
            active with { BatchId = 5, FailedAt = now },
            recovering with { BatchId = 6, FailedAt = now },
            finished
        };

        var page = await DecisionViewRenderer.RenderAsync("Batches", new DecisionBatchHistoryViewModel { Batches = batches });
        var cards = page.QuerySelectorAll("section.card");
        CollectionAssert.AreEqual(new[] { "In progress", "Awaiting recovery", "Completed", "Completed", "Failed", "Failed", "Awaiting final status" },
            cards.Select(card => card.QuerySelector(".card-header .badge")!.TextContent).ToArray());
        cards[1].QuerySelector(".card-header")!.TextContent.Should().NotContain("| Failed");
        cards[1].TextContent.Should().Contain("Recovery is required before you can submit another batch.")
            .And.Contain("share the batch number and diagnostic with your administrator");
        cards[1].QuerySelector(".batch-details")!.TextContent.Should().Contain(diagnostic);
        cards[1].QuerySelector(".alert-warning[role=alert]").Should().NotBeNull();
        cards[3].QuerySelector(".batch-summary-text")!.TextContent.Should().Contain("1 success and 1 failure");
        cards[3].TextContent.Should().NotContain("Recovery note");
        cards[5].QuerySelector(".card-header")!.TextContent.Should().Contain("| Failed");
        cards[5].QuerySelector(".batch-details")!.TextContent.Should().Contain(diagnostic);
        cards[5].QuerySelector(".alert-danger[role=alert]").Should().NotBeNull();
        cards[5].TextContent.Should().Contain("Succeeded 1");
        cards[6].TextContent.Should().Contain("0 recorded results").And.Contain("No results were recorded.")
            .And.NotContain("Results will appear here once processing begins.");
    }

    [TestMethod]
    public async Task Completed_Batch_Renders_Its_Saved_Diagnostic_As_A_Recovery_Note()
    {
        var now = new DateTimeOffset(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
        var diagnostic = "Completion could not be confirmed. " + new string('x', 175);
        var success = new DecisionBatchResult
        {
            LeftBibId = 10, RightBibId = 20, Action = BibDupePairAction.KeepLeft, Succeeded = true, ProcessedAt = now
        };
        var batch = new DecisionBatchHistory
        {
            BatchId = 1,
            StartedAt = now,
            ProcessingFinishedAt = now,
            CompletedAt = now,
            FailureMessage = diagnostic,
            Results = [success, success with { RightBibId = 30, Succeeded = false }]
        };

        var page = await DecisionViewRenderer.RenderAsync("Batches", new DecisionBatchHistoryViewModel { Batches = [batch] });
        page.QuerySelector(".card-header .badge")!.TextContent.Should().Be("Completed");
        page.QuerySelector(".batch-summary")!.TextContent.Should().Contain("1 success and 1 failure")
            .And.NotContain("Completion could not be confirmed");
        var details = page.QuerySelector(".collapse.batch-details")!;
        details.TextContent.Should().Contain("Recovery note").And.Contain(diagnostic);
        details.QuerySelector("[role=alert], .alert-warning, .alert-danger").Should().BeNull();
        page.Body!.TextContent.Should().NotContain("Awaiting recovery").And.NotContain("Recovery is required")
            .And.NotContain("share the batch number and diagnostic with your administrator");
    }
}
