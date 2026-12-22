using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionSubmissionServiceTests
{
    private const string UserEmail = "reviewer@example.com";
    private const string JobId = "job-42";
    private static readonly IReadOnlySet<string> Snapshot = new HashSet<string>();
    private static readonly DecisionBatchStatus Reserved = new()
    {
        BatchId = 42,
        JobId = string.Empty,
        StartedAt = DateTimeOffset.Now
    };

    private readonly Mock<IDecisionBatchTracker> _tracker = new(MockBehavior.Strict);
    private readonly Mock<IDecisionProcessingExecutor> _executor = new(MockBehavior.Strict);
    private readonly Mock<IBackgroundJobClient> _jobs = new(MockBehavior.Strict);
    private readonly Mock<ILogger<DecisionSubmissionService>> _logger = new();

    private DecisionSubmissionService Service => new(_tracker.Object, _executor.Object, _jobs.Object, _logger.Object);

    [TestMethod]
    public async Task Getting_The_Current_Batch_Returns_Tracker_Result()
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync(Reserved);

        Assert.AreSame(Reserved, await Service.GetCurrentBatchAsync(UserEmail));
        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Submitting_When_A_Batch_Is_Already_In_Progress_Returns_That_Status()
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync(Reserved);

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        Assert.IsFalse(result.Success);
        Assert.AreSame(Reserved, result.BatchStatus);
        Assert.AreEqual(DecisionSubmissionResult.AlreadyInProgress(Reserved).ErrorMessage, result.ErrorMessage);
        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Submitting_When_Processing_Is_Unavailable_Returns_An_Error_And_Logs_A_Warning()
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        _executor.Setup(e => e.CanProcessAsync()).ReturnsAsync(false);

        AssertUnavailable(await Service.SubmitAsync(UserEmail, Snapshot));

        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        _executor.Verify(e => e.CanProcessAsync(), Times.Once);
        VerifyNoOtherCalls();
        VerifyLog(LogLevel.Warning, "Decision processing is not available");
    }

    [TestMethod]
    public async Task Submitting_When_No_Decisions_Exist_Returns_An_Error()
    {
        SetupReservation(null);

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        Assert.IsFalse(result.Success);
        Assert.IsNull(result.BatchStatus);
        Assert.AreEqual(DecisionSubmissionResult.NoDecisions().ErrorMessage, result.ErrorMessage);
        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        _executor.Verify(e => e.CanProcessAsync(), Times.Once);
        _tracker.Verify(t => t.StartAsync(UserEmail, It.IsAny<DateTimeOffset>(), Snapshot), Times.Once);
        VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Submitting_When_Ready_Dispatches_Reserved_Batch_And_Reports_Persisted_Status()
    {
        var order = new MockSequence();
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        _executor.Setup(e => e.CanProcessAsync()).ReturnsAsync(true);
        _tracker.InSequence(order).Setup(t => t.StartAsync(UserEmail, It.IsAny<DateTimeOffset>(), Snapshot))
            .ReturnsAsync(Reserved);
        _tracker.InSequence(order).Setup(t => t.TryBeginDispatchAsync(Reserved.BatchId, It.IsAny<DateTimeOffset>()))
            .ReturnsAsync(true);
        _jobs.InSequence(order).Setup(b => b.Create(It.Is<Job>(job => MatchesReservedJob(job)), It.IsAny<EnqueuedState>()))
            .Returns(JobId);
        var attached = Reserved with { JobId = JobId };
        _tracker.InSequence(order).Setup(t => t.SetJobIdAsync(Reserved.BatchId, JobId)).ReturnsAsync(attached);

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        Assert.IsTrue(result.Success);
        Assert.AreSame(attached, result.BatchStatus);
        VerifyLog(LogLevel.Information, "Queued decision batch");
    }

    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Concurrent_Reservation_Conflict_Reconciles_Without_Dispatching(bool activeRowFound)
    {
        _tracker.SetupSequence(t => t.GetCurrentAsync(UserEmail))
            .ReturnsAsync((DecisionBatchStatus?)null).ReturnsAsync(activeRowFound ? Reserved : null);
        _executor.Setup(e => e.CanProcessAsync()).ReturnsAsync(true);
        _tracker.Setup(t => t.StartAsync(UserEmail, It.IsAny<DateTimeOffset>(), Snapshot))
            .ThrowsAsync(new ActiveDecisionBatchExistsException(UserEmail));

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        if (activeRowFound)
        {
            Assert.AreSame(Reserved, result.BatchStatus);
            Assert.AreEqual(DecisionSubmissionResult.AlreadyInProgress(Reserved).ErrorMessage, result.ErrorMessage);
        }
        else
        {
            AssertUnavailable(result);
        }

        _jobs.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Hangfire_Filter_Cancellation_Cancels_Only_The_Unclaimed_Batch()
    {
        SetupDispatch();
        _jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns((string)null!);
        _tracker.Setup(t => t.CancelUnclaimedAsync(Reserved.BatchId, It.IsAny<string>())).ReturnsAsync(true);

        AssertUnavailable(await Service.SubmitAsync(UserEmail, Snapshot));

        _tracker.Verify(t => t.CancelUnclaimedAsync(Reserved.BatchId, It.IsAny<string>()), Times.Once);
        _tracker.Verify(t => t.SetJobIdAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Enqueue_Exception_Leaves_Reservation_Owned_Even_For_Cancellation_Exception(bool canceled)
    {
        SetupDispatch();
        Exception error = canceled ? new OperationCanceledException() : new InvalidOperationException();
        _jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Throws(error);
        _tracker.Setup(t => t.GetByBatchIdAsync(Reserved.BatchId)).ReturnsAsync(Reserved);

        AssertUnavailable(await Service.SubmitAsync(UserEmail, Snapshot));

        _tracker.Verify(t => t.CancelUnclaimedAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
        VerifyLog(LogLevel.Error, "Could not confirm dispatch");
    }

    [TestMethod]
    public async Task Lost_Enqueue_Acknowledgement_Can_Reconcile_With_Fast_Worker_Attachment()
    {
        SetupDispatch();
        var finished = Reserved with { JobId = JobId, ExecutionStartedAt = DateTimeOffset.Now, CompletedAt = DateTimeOffset.Now };
        _jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>()))
            .Throws(new InvalidOperationException("Acknowledgement lost"));
        _tracker.Setup(t => t.GetByBatchIdAsync(Reserved.BatchId)).ReturnsAsync(finished);

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        Assert.IsTrue(result.Success);
        Assert.AreSame(finished, result.BatchStatus);
    }

    [TestMethod]
    public async Task Retries_Transient_Attachment_And_Preserves_Fast_Completion()
    {
        SetupAcceptedJob();
        var finished = Reserved with { JobId = JobId, ExecutionStartedAt = DateTimeOffset.Now, CompletedAt = DateTimeOffset.Now };
        _tracker.SetupSequence(t => t.SetJobIdAsync(Reserved.BatchId, JobId))
            .ThrowsAsync(new InvalidOperationException()).ReturnsAsync(finished);

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        Assert.IsTrue(result.Success);
        Assert.AreSame(finished, result.BatchStatus);
        _tracker.Verify(t => t.SetJobIdAsync(Reserved.BatchId, JobId), Times.Exactly(2));
        _tracker.Verify(t => t.GetByBatchIdAsync(It.IsAny<int>()), Times.Never);
    }

    [TestMethod]
    [DataRow(JobId, true)]
    [DataRow("", false)]
    [DataRow("other", false)]
    [DataRow(null, false)]
    public async Task Repeated_Attachment_Failure_Reports_Only_Matching_Durable_JobId(string? persistedId, bool success)
    {
        SetupAcceptedJob();
        _tracker.Setup(t => t.SetJobIdAsync(Reserved.BatchId, JobId)).ThrowsAsync(new InvalidOperationException());
        var read = _tracker.Setup(t => t.GetByBatchIdAsync(Reserved.BatchId));
        if (persistedId is null)
        {
            read.ThrowsAsync(new InvalidOperationException());
        }
        else
        {
            read.ReturnsAsync(Reserved with { JobId = persistedId });
        }

        var result = await Service.SubmitAsync(UserEmail, Snapshot);

        Assert.AreEqual(success, result.Success);
        if (success)
        {
            Assert.AreEqual(persistedId, result.BatchStatus?.JobId);
        }
        else
        {
            AssertUnavailable(result);
        }

        _tracker.Verify(t => t.SetJobIdAsync(Reserved.BatchId, JobId), Times.Exactly(2));
        _tracker.Verify(t => t.GetByBatchIdAsync(Reserved.BatchId), Times.Once);
        _tracker.Verify(t => t.CancelUnclaimedAsync(It.IsAny<int>(), It.IsAny<string>()), Times.Never);
    }

    [TestMethod]
    public async Task Lost_Dispatch_Marker_Acknowledgement_Cancels_Without_Enqueueing()
    {
        SetupReservation(Reserved);
        _tracker.Setup(t => t.TryBeginDispatchAsync(Reserved.BatchId, It.IsAny<DateTimeOffset>()))
            .ThrowsAsync(new InvalidOperationException("Dispatch marker acknowledgement lost."));
        _tracker.Setup(t => t.CancelUnclaimedAsync(Reserved.BatchId, It.IsAny<string>())).ReturnsAsync(true);

        AssertUnavailable(await Service.SubmitAsync(UserEmail, Snapshot));

        _jobs.VerifyNoOtherCalls();
        _tracker.Verify(t => t.CancelUnclaimedAsync(Reserved.BatchId,
            It.Is<string>(message => message.Contains("Dispatch marker acknowledgement lost."))), Times.Once);
        _tracker.Verify(t => t.GetByBatchIdAsync(It.IsAny<int>()), Times.Never);
    }

    private void SetupReservation(DecisionBatchStatus? status)
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        _executor.Setup(e => e.CanProcessAsync()).ReturnsAsync(true);
        _tracker.Setup(t => t.StartAsync(UserEmail, It.IsAny<DateTimeOffset>(), Snapshot)).ReturnsAsync(status);
    }

    private void SetupDispatch()
    {
        SetupReservation(Reserved);
        _tracker.Setup(t => t.TryBeginDispatchAsync(Reserved.BatchId, It.IsAny<DateTimeOffset>())).ReturnsAsync(true);
    }

    private void SetupAcceptedJob()
    {
        SetupDispatch();
        _jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>())).Returns(JobId);
    }

    private static bool MatchesReservedJob(Job job) =>
        job.Type == typeof(DecisionProcessingJob) && job.Method.Name == nameof(DecisionProcessingJob.ExecuteAsync) &&
        job.Args.Count == 3 && Equals(job.Args[0], Reserved.BatchId) && Equals(job.Args[1], UserEmail) && job.Args[2] is null;

    private static void AssertUnavailable(DecisionSubmissionResult result)
    {
        Assert.IsFalse(result.Success);
        Assert.IsNull(result.BatchStatus);
        Assert.AreEqual(DecisionSubmissionResult.ProcessingUnavailable().ErrorMessage, result.ErrorMessage);
    }

    private void VerifyLog(LogLevel level, string start) =>
        _logger.Verify(log => log.Log(level, It.IsAny<EventId>(),
            It.Is<It.IsAnyType>((state, _) => state != null && state.ToString()!.StartsWith(start, StringComparison.Ordinal)),
            It.IsAny<Exception>(), It.IsAny<Func<It.IsAnyType, Exception?, string>>()), Times.Once);

    private void VerifyNoOtherCalls()
    {
        _tracker.VerifyNoOtherCalls();
        _executor.VerifyNoOtherCalls();
        _jobs.VerifyNoOtherCalls();
    }
}
