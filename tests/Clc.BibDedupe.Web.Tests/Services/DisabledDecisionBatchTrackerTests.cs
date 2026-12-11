using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Hangfire;
using Hangfire.Common;
using Hangfire.MemoryStorage;
using Hangfire.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DisabledDecisionBatchTrackerTests
{
    private const string Reviewer = "reviewer@example.com";

    [TestMethod]
    public async Task Disabled_Tracker_Leaves_No_Batch_Or_History()
    {
        var tracker = new DisabledDecisionBatchTracker();
        var timestamp = DateTimeOffset.UnixEpoch;
        var claim = Guid.NewGuid();
        var queue = new HashSet<string> { DecisionQueueSnapshot.Entry(10, 20, new byte[8]) };

        Assert.IsNull(await tracker.StartAsync(Reviewer, timestamp, queue));
        Assert.IsFalse(await tracker.TryBeginDispatchAsync(1, timestamp));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => tracker.SetJobIdAsync(1, "job-1"));
        Assert.IsFalse(await tracker.CancelUnclaimedAsync(1, "Canceled"));
        Assert.IsFalse(await tracker.TryClaimAsync(1, Reviewer, claim, timestamp));
        Assert.IsFalse(await tracker.CompleteAsync(1, timestamp));
        Assert.IsFalse(await tracker.FailAsync(1, timestamp, "Failed"));
        Assert.IsFalse(await tracker.TryRecordRecoveryDiagnosticAsync(1, claim, "Recovery"));
        Assert.IsNull(await tracker.GetCurrentAsync(Reviewer));
        Assert.IsNull(await tracker.GetByBatchIdAsync(1));
        Assert.IsNull(await tracker.GetSuccessfulProcessingAsync(1, Reviewer, claim));
        Assert.AreEqual(0, (await new DisabledDecisionBatchHistoryService().GetHistoryAsync(Reviewer)).Count);
    }

    [TestMethod]
    public async Task Unavailable_Submission_Leaves_The_Session_Queue_Editable()
    {
        var tracker = new DisabledDecisionBatchTracker();
        var jobs = new Mock<IBackgroundJobClient>(MockBehavior.Strict);
        var submission = new DecisionSubmissionService(tracker, new NoOpDecisionProcessingExecutor(), jobs.Object,
            NullLogger<DecisionSubmissionService>.Instance);
        var store = new SessionDecisionStore(TestHttpContextAccessor.WithSession(new TestSession()));
        var decision = new PairDecision
        {
            Pair = new BibDupePair { LeftBibId = 10, RightBibId = 20 },
            Action = BibDupePairAction.Skip
        };

        Assert.IsTrue(await store.TryAddAsync(Reviewer, decision));
        var version = (await store.GetAsync(Reviewer, 10, 20))!.QueueVersion!;
        var snapshot = new HashSet<string> { DecisionQueueSnapshot.Entry(10, 20, version) };

        var result = await submission.SubmitAsync(Reviewer, snapshot);

        Assert.IsFalse(result.Success);
        Assert.AreEqual(DecisionSubmissionResult.ProcessingUnavailable().ErrorMessage, result.ErrorMessage);
        Assert.IsNull(await submission.GetCurrentBatchAsync(Reviewer));
        jobs.VerifyNoOtherCalls();

        decision.Action = BibDupePairAction.NotDuplicate;
        Assert.IsTrue(await store.UpdateAsync(Reviewer, decision, version));
        var updated = (await store.GetAsync(Reviewer, 10, 20))!;
        Assert.AreEqual(BibDupePairAction.NotDuplicate, updated.Action);
        Assert.IsTrue(await store.RemoveAsync(Reviewer, 10, 20, updated.QueueVersion!));
        Assert.IsNull(await store.GetAsync(Reviewer, 10, 20));
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Worker_Cannot_Claim_Or_Process_In_Disabled_Mode(bool fromHangfire)
    {
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor.Object, new DisabledDecisionBatchTracker(), notifications.Object,
            NullLogger<DecisionProcessingJob>.Instance);

        var storage = fromHangfire ? new MemoryStorage() : null;
        using var connection = storage?.GetConnection();
        var context = storage is null ? null : new PerformContext(storage, connection!,
            new BackgroundJob("disabled-job",
                Job.FromExpression<DecisionProcessingJob>(job => job.ExecuteAsync(1, Reviewer, null)), DateTime.UtcNow),
            Mock.Of<IJobCancellationToken>());

        await worker.ExecuteAsync(1, Reviewer, context);

        executor.VerifyNoOtherCalls();
        notifications.VerifyNoOtherCalls();
    }
}
