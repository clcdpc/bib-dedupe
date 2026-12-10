using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class InMemoryDecisionBatchTrackerTests
{
    private const string Reviewer = "reviewer@example.com";
    private const string OtherReviewer = "other@example.com";
    private static readonly DateTimeOffset Now = DateTimeOffset.Now;
    private static readonly PairDecision QueuedDecision = new()
    {
        Pair = new BibDupePair { LeftBibId = 10, RightBibId = 20 },
        QueueVersion = Guid.NewGuid().ToByteArray()
    };
    private static readonly IReadOnlySet<string> Snapshot =
        new HashSet<string> { DecisionQueueSnapshot.Entry(10, 20, QueuedDecision.QueueVersion!) };

    [TestMethod]
    public async Task Concurrent_Reservations_Protect_One_Reviewer_Without_Blocking_Another()
    {
        var bothReading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishRead = new TaskCompletionSource<IEnumerable<PairDecision>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var store = new Mock<IDecisionStore>();
        store.Setup(s => s.GetAllAsync(OtherReviewer)).ReturnsAsync([QueuedDecision]);
        store.Setup(s => s.GetAllAsync(Reviewer)).Returns(() =>
        {
            if (Interlocked.Increment(ref calls) == 2)
            {
                bothReading.SetResult();
            }

            return finishRead.Task;
        });
        var tracker = new InMemoryDecisionBatchTracker(store.Object);

        async Task<DecisionBatchStatus?> TryStart()
        {
            try
            {
                return await tracker.StartAsync(Reviewer, Now, Snapshot);
            }
            catch (ActiveDecisionBatchExistsException)
            {
                return null;
            }
        }

        var first = TryStart();
        var second = TryStart();
        try
        {
            await bothReading.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.IsNotNull(await tracker.StartAsync(OtherReviewer, Now, Snapshot).WaitAsync(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            finishRead.TrySetResult([QueuedDecision]);
        }

        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        var active = results.Single(batch => batch is not null);
        Assert.AreEqual(active, await tracker.GetCurrentAsync(Reviewer.ToUpperInvariant()));
    }

    [TestMethod]
    public async Task Unclaimed_Abandoned_Batch_Can_Be_Canceled_But_Claimed_Batch_Remains_Protected()
    {
        var tracker = CreateTracker();
        var abandoned = (await tracker.StartAsync(Reviewer, Now.AddMinutes(-20), Snapshot))!;
        Assert.IsFalse(await tracker.TryClaimAsync(abandoned.BatchId, Reviewer, Guid.NewGuid(), Now));
        Assert.IsTrue(await tracker.CancelUnclaimedAsync(abandoned.BatchId, "Abandoned before dispatch."));
        Assert.IsFalse(await tracker.TryBeginDispatchAsync(abandoned.BatchId, Now));

        var current = (await tracker.StartAsync(Reviewer, Now, Snapshot))!;
        Assert.IsFalse(await tracker.TryClaimAsync(abandoned.BatchId, Reviewer, Guid.NewGuid(), Now));
        Assert.IsTrue(await tracker.TryBeginDispatchAsync(current.BatchId, Now));
        Assert.IsFalse(await tracker.TryBeginDispatchAsync(current.BatchId, Now));
        Assert.IsFalse(await tracker.TryClaimAsync(current.BatchId, OtherReviewer, Guid.NewGuid(), Now));

        var claims = await RaceAsync(
            () => tracker.TryClaimAsync(current.BatchId, Reviewer, Guid.NewGuid(), Now),
            () => tracker.TryClaimAsync(current.BatchId, Reviewer, Guid.NewGuid(), Now));
        Assert.AreEqual(1, claims.Count(claim => claim));
        Assert.IsFalse(await tracker.CancelUnclaimedAsync(current.BatchId, "Claimed execution must stay owned."));
        Assert.AreEqual(current.BatchId, (await tracker.GetCurrentAsync(Reviewer))!.BatchId);
        Assert.AreEqual(string.Empty, (await tracker.GetByBatchIdAsync(current.BatchId))!.JobId);
    }

    [TestMethod]
    public async Task Terminal_Transitions_And_Attachment_Are_Atomic_Across_Batches()
    {
        var tracker = CreateTracker();
        var first = (await tracker.StartAsync(Reviewer, Now, Snapshot))!;
        await tracker.TryBeginDispatchAsync(first.BatchId, Now);
        await tracker.TryClaimAsync(first.BatchId, Reviewer, Guid.NewGuid(), Now);

        var outcomes = await RaceAsync(
            () => tracker.CompleteAsync(first.BatchId, Now.AddSeconds(1)),
            () => tracker.FailAsync(first.BatchId, Now.AddSeconds(1), "Worker failed."),
            async () => (await tracker.SetJobIdAsync(first.BatchId, "job-1")).JobId == "job-1");
        Assert.AreEqual(1, outcomes.Take(2).Count(result => result));
        Assert.IsTrue(outcomes[2]);
        var finished = (await tracker.GetByBatchIdAsync(first.BatchId))!;
        Assert.IsTrue(finished.IsTerminal);
        Assert.AreNotEqual(finished.IsCompleted, finished.IsFailed);
        Assert.AreEqual("job-1", finished.JobId);

        var second = (await tracker.StartAsync(Reviewer, Now.AddSeconds(2), Snapshot))!;
        Assert.IsFalse(await tracker.CompleteAsync(first.BatchId, Now));
        Assert.IsFalse(await tracker.FailAsync(first.BatchId, Now, "Stale failure."));
        Assert.IsFalse(await tracker.TryClaimAsync(first.BatchId, Reviewer, Guid.NewGuid(), Now));
        Assert.AreEqual(finished, await tracker.SetJobIdAsync(first.BatchId, "job-1"));
        await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => tracker.SetJobIdAsync(first.BatchId, "conflict"));
        Assert.AreEqual(second, await tracker.GetCurrentAsync(Reviewer));
    }

    [TestMethod]
    public async Task Attachment_After_Fast_Completion_And_A_Newer_Reservation_Updates_Only_History()
    {
        var tracker = CreateTracker();
        var first = (await tracker.StartAsync(Reviewer, Now, Snapshot))!;
        var claimAttemptId = Guid.NewGuid();
        await tracker.TryBeginDispatchAsync(first.BatchId, Now);
        await tracker.TryClaimAsync(first.BatchId, Reviewer, claimAttemptId, Now);
        Assert.IsTrue(await tracker.CompleteAsync(first.BatchId, Now));
        var second = (await tracker.StartAsync(Reviewer, Now, Snapshot))!;

        Assert.IsFalse(await tracker.TryRecordRecoveryDiagnosticAsync(first.BatchId, claimAttemptId, "Late recovery."));
        var attached = await tracker.SetJobIdAsync(first.BatchId, "late-job");

        Assert.AreEqual(first.BatchId, attached.BatchId);
        Assert.AreEqual("late-job", attached.JobId);
        Assert.AreEqual(Now, attached.CompletedAt);
        Assert.IsNull(attached.FailureMessage);
        Assert.AreEqual(second, await tracker.GetCurrentAsync(Reviewer));
    }

    [TestMethod]
    public async Task Recovery_Diagnostic_Only_Fills_A_Missing_Diagnostic_On_An_Active_Claimed_Batch()
    {
        var tracker = CreateTracker();
        var batch = (await tracker.StartAsync(Reviewer, Now, Snapshot))!;
        var claimAttemptId = Guid.NewGuid();
        await tracker.TryBeginDispatchAsync(batch.BatchId, Now);
        Assert.IsFalse(await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimAttemptId, "Unclaimed."));
        Assert.IsTrue(await tracker.TryClaimAsync(batch.BatchId, Reviewer, claimAttemptId, Now));
        var claimed = (await tracker.GetByBatchIdAsync(batch.BatchId))!;
        Assert.AreEqual(claimAttemptId, claimed.ExecutionClaimAttemptId);
        var diagnostic = "Processing requires reconciliation. " + new string('x', 1024);

        Assert.IsFalse(await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, Guid.NewGuid(), "Different claim."));
        Assert.IsTrue(await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimAttemptId, diagnostic));
        Assert.IsFalse(await tracker.TryRecordRecoveryDiagnosticAsync(batch.BatchId, claimAttemptId, "Overwriting diagnostic."));
        Assert.AreEqual(claimed with { FailureMessage = diagnostic[..1024] }, await tracker.GetCurrentAsync(Reviewer));
    }

    private static InMemoryDecisionBatchTracker CreateTracker()
    {
        var store = new Mock<IDecisionStore>();
        store.Setup(s => s.GetAllAsync(It.IsAny<string>())).ReturnsAsync([QueuedDecision]);
        return new InMemoryDecisionBatchTracker(store.Object);
    }

    private static async Task<bool[]> RaceAsync(params Func<Task<bool>>[] actions)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = actions.Select(action => Task.Run(async () =>
        {
            await start.Task;
            return await action();
        })).ToArray();
        start.SetResult();
        return await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(5));
    }
}
