using System.Globalization;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.Storage;
using Microsoft.Extensions.Logging;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionProcessingJobTests
{
    private const int BatchId = 37;
    private const string UserEmail = "user@example.com";
    private const string HangfireJobId = "job-37";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private static readonly DecisionProcessingSummary MixedSummary = new()
    {
        TotalDecisions = 10,
        SucceededCount = 8,
        FailedCount = 2
    };

    [TestMethod]
    public async Task ExecuteAsync_Successfully_Processes_And_Notifies()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var writeStarted = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifiedAfterWrite = false;

        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ReturnsAsync(MixedSummary);
        trackerMock.Setup(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>()))
            .Callback((int _, DateTimeOffset timestamp) => writeStarted.TrySetResult(timestamp))
            .Returns(writeCompleted.Task);
        notificationMock.Setup(n => n.NotifyCompletedAsync(UserEmail, It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()))
            .Callback(() => notifiedAfterWrite = writeCompleted.Task.IsCompletedSuccessfully)
            .Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var execution = job.ExecuteAsync(BatchId, UserEmail);

        DateTimeOffset completedAt;
        try
        {
            completedAt = await writeStarted.Task.WaitAsync(TestTimeout);
            notificationMock.VerifyNoOtherCalls();
        }
        finally
        {
            writeCompleted.TrySetResult(true);
            await execution.WaitAsync(TestTimeout);
        }

        notifiedAfterWrite.Should().BeTrue();
        completedAt.Offset.Should().Be(TimeZoneInfo.Local.GetUtcOffset(completedAt));
        executorMock.Verify(e => e.ExecuteAsync(BatchId, UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>()), Times.Once);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.Verify(n => n.NotifyCompletedAsync(UserEmail,
            It.Is<DecisionProcessingSummary>(s => s.TotalDecisions == 10 && s.SucceededCount == 8 && s.FailedCount == 2),
            It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(completedAt))), Times.Once);
        notificationMock.VerifyNoOtherCalls();
        logger.Entries.Should().BeEmpty();
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteAsync_Awaits_Completion_Notification_And_Logs_Delivery_Errors(bool deliveryFails)
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };
        var sequence = new MockSequence();
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedAt = default(DateTimeOffset);

        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ReturnsAsync(summary);
        trackerMock.InSequence(sequence).Setup(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>()))
            .Callback((int _, DateTimeOffset timestamp) => completedAt = timestamp)
            .ReturnsAsync(true);
        notificationMock.InSequence(sequence)
            .Setup(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>()))
            .Returns(notification.Task);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        // The executor and tracker tasks complete inline, so the notification is the first pending task.
        var execution = job.ExecuteAsync(BatchId, UserEmail);

        try
        {
            notificationMock.Verify(n => n.NotifyCompletedAsync(UserEmail, summary,
                It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(completedAt))), Times.Once);
            execution.IsCompleted.Should().BeFalse();
        }
        finally
        {
            if (deliveryFails)
            {
                notification.TrySetException(new Exception("Notification failed"));
            }
            else
            {
                notification.TrySetResult();
            }

            await execution.WaitAsync(TestTimeout);
        }

        executorMock.Verify(e => e.ExecuteAsync(BatchId, UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>()), Times.Once);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();

        if (deliveryFails)
        {
            logger.Entries.Should().ContainSingle(e =>
                e.Level == LogLevel.Error &&
                e.Message.Contains($"Failed to send completion notification for {UserEmail}", StringComparison.Ordinal));
        }
        else
        {
            logger.Entries.Should().BeEmpty();
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Executor_Throws_Fails_Tracker_And_Notifies()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var exception = new InvalidOperationException("Executor failed");
        var writeStarted = new TaskCompletionSource<(DateTimeOffset Timestamp, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCompleted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifiedAfterWrite = false;

        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((int _, DateTimeOffset timestamp, string message) => writeStarted.TrySetResult((timestamp, message)))
            .Returns(writeCompleted.Task);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback(() => notifiedAfterWrite = writeCompleted.Task.IsCompletedSuccessfully)
            .Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var execution = job.ExecuteAsync(BatchId, UserEmail);

        (DateTimeOffset Timestamp, string Message) failure;
        try
        {
            failure = await writeStarted.Task.WaitAsync(TestTimeout);
            notificationMock.VerifyNoOtherCalls();
        }
        finally
        {
            writeCompleted.TrySetResult(true);
            var thrown = await FluentActions.Awaiting(() => execution.WaitAsync(TestTimeout))
                .Should().ThrowAsync<InvalidOperationException>();
            thrown.Which.Should().BeSameAs(exception);
        }

        notifiedAfterWrite.Should().BeTrue();
        failure.Timestamp.Offset.Should().Be(TimeZoneInfo.Local.GetUtcOffset(failure.Timestamp));
        failure.Message.Should().Contain(exception.Message);
        executorMock.Verify(e => e.ExecuteAsync(BatchId, UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), failure.Message), Times.Once);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.Verify(t => t.GetSuccessfulProcessingAsync(BatchId, UserEmail, It.IsAny<Guid>()), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null,
            It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(failure.Timestamp)), failure.Message), Times.Once);
        notificationMock.VerifyNoOtherCalls();

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain($"Failed to process decision batch for {UserEmail}");
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Exception_Message_Is_Too_Long_Truncates_Message()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var longMessage = new string('a', 2000);
        var exception = new InvalidOperationException(longMessage);
        var failedAt = default(DateTimeOffset);

        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((int _, DateTimeOffset timestamp, string _) => failedAt = timestamp)
            .ReturnsAsync(true);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(BatchId, UserEmail);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(exception);

        var expectedFailureMessage = exception.ToString()[..1024];
        executorMock.Verify(e => e.ExecuteAsync(BatchId, UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), expectedFailureMessage), Times.Once);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.Verify(t => t.GetSuccessfulProcessingAsync(BatchId, UserEmail, It.IsAny<Guid>()), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null,
            It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(failedAt)), expectedFailureMessage), Times.Once);
        notificationMock.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteAsync_When_Completion_Is_Unconfirmed_Keeps_The_Outcome_Unresolved(bool persistenceThrows)
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var exception = new InvalidOperationException("Tracker completion failed");
        var sequence = new MockSequence();
        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ReturnsAsync(MixedSummary);
        var persistence = trackerMock.InSequence(sequence).Setup(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>()));
        if (persistenceThrows)
        {
            persistence.ThrowsAsync(exception);
        }
        else
        {
            persistence.ReturnsAsync(false);
        }

        trackerMock.InSequence(sequence).Setup(t => t.GetByBatchIdAsync(BatchId)).ReturnsAsync((DecisionBatchStatus?)null);
        trackerMock.InSequence(sequence).Setup(t => t.TryRecordRecoveryDiagnosticAsync(BatchId, It.IsAny<Guid>(), It.IsAny<string>()))
            .ReturnsAsync(true);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var thrown = await FluentActions.Awaiting(() => job.ExecuteAsync(BatchId, UserEmail))
            .Should().ThrowAsync<InvalidOperationException>();

        if (persistenceThrows)
        {
            thrown.Which.Should().BeSameAs(exception);
        }
        else
        {
            thrown.Which.Message.Should().Contain("Completion status could not be confirmed");
        }

        executorMock.Verify(e => e.ExecuteAsync(BatchId, UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>()), Times.Once);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.Verify(t => t.GetByBatchIdAsync(BatchId), Times.Once);
        trackerMock.Verify(t => t.TryRecordRecoveryDiagnosticAsync(BatchId, It.IsAny<Guid>(),
            It.Is<string>(message => message.Contains("requires reconciliation") && message.Contains("Processing finished") &&
                message.Contains(thrown.Which.Message))), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error)
            .Which.Message.Should().Contain($"Failed to record completion for decision batch {BatchId}");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteAsync_Awaits_Failure_Notification_And_Rethrows_Original_Exception(bool deliveryFails)
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var originalException = new InvalidOperationException("Executor failed");
        var sequence = new MockSequence();
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedAt = default(DateTimeOffset);
        var failureMessage = string.Empty;

        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ThrowsAsync(originalException);
        trackerMock.InSequence(sequence).Setup(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((int _, DateTimeOffset timestamp, string message) => (failedAt, failureMessage) = (timestamp, message))
            .ReturnsAsync(true);
        notificationMock.InSequence(sequence)
            .Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Returns(notification.Task);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var execution = job.ExecuteAsync(BatchId, UserEmail);

        try
        {
            notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null,
                It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(failedAt)), failureMessage), Times.Once);
            execution.IsCompleted.Should().BeFalse();
        }
        finally
        {
            if (deliveryFails)
            {
                notification.TrySetException(new Exception("Failure notification failed"));
            }
            else
            {
                notification.TrySetResult();
            }

            var thrown = await FluentActions.Awaiting(() => execution.WaitAsync(TestTimeout))
                .Should().ThrowAsync<InvalidOperationException>();
            thrown.Which.Should().BeSameAs(originalException);
        }

        failureMessage.Should().Contain(originalException.Message);
        executorMock.Verify(e => e.ExecuteAsync(BatchId, UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), failureMessage), Times.Once);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.Verify(t => t.GetSuccessfulProcessingAsync(BatchId, UserEmail, It.IsAny<Guid>()), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();

        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains($"Failed to process decision batch for {UserEmail}", StringComparison.Ordinal));

        logger.Entries.Where(e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains($"Failed to send failure notification for {UserEmail}", StringComparison.Ordinal))
            .Should().HaveCount(deliveryFails ? 1 : 0);
    }

    [DataTestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task ExecuteAsync_When_Failure_Is_Unconfirmed_Attempts_Recovery_And_Rethrows(
        bool persistenceThrows, bool diagnosticThrows)
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = CreateTrackerMock();
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var original = new InvalidOperationException("Processing failed");
        var diagnosticError = new InvalidOperationException("Recovery diagnostic write failed");
        var sequence = new MockSequence();
        executorMock.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ThrowsAsync(original);
        var persistence = trackerMock.InSequence(sequence)
            .Setup(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), It.IsAny<string>()));
        if (persistenceThrows)
        {
            persistence.ThrowsAsync(new InvalidOperationException("Tracking failed"));
        }
        else
        {
            persistence.ReturnsAsync(false);
        }
        trackerMock.InSequence(sequence).Setup(t => t.GetByBatchIdAsync(BatchId)).ReturnsAsync((DecisionBatchStatus?)null);
        var recovery = trackerMock.InSequence(sequence).Setup(t => t.TryRecordRecoveryDiagnosticAsync(BatchId, It.IsAny<Guid>(), It.IsAny<string>()));
        if (diagnosticThrows)
        {
            recovery.ThrowsAsync(diagnosticError);
        }
        else
        {
            recovery.ReturnsAsync(true);
        }

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var thrown = await FluentActions.Awaiting(() => job.ExecuteAsync(BatchId, UserEmail))
            .Should().ThrowAsync<InvalidOperationException>();

        thrown.Which.Should().BeSameAs(original);
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null), Times.Once);
        trackerMock.Verify(t => t.GetSuccessfulProcessingAsync(BatchId, UserEmail, It.IsAny<Guid>()), Times.Once);
        trackerMock.Verify(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(),
            It.Is<string>(message => message.Contains(original.Message))), Times.Once);
        trackerMock.Verify(t => t.GetByBatchIdAsync(BatchId), Times.Once);
        trackerMock.Verify(t => t.TryRecordRecoveryDiagnosticAsync(BatchId, It.IsAny<Guid>(),
            It.Is<string>(message => message.Contains("requires reconciliation") && message.Contains(original.Message))), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();
        logger.Entries.Should().Contain(e => e.Level == LogLevel.Error &&
            e.Message.Contains("Failed to process decision batch"));
        logger.Entries.Should().Contain(e =>
            e.Level == (persistenceThrows ? LogLevel.Error : LogLevel.Warning) &&
            e.Message.Contains(persistenceThrows ? "Failed to record processing failure" : "Failure status could not be confirmed"));
        logger.Entries.Count(e => e.Level == LogLevel.Error &&
            e.Message.Contains($"Failed to record a recovery diagnostic for decision batch {BatchId}"))
            .Should().Be(diagnosticThrows ? 1 : 0);
    }

    [DataTestMethod]
    [DataRow(false, "2026-11-01T01:30:00-04:00", "2026-11-01T01:30:00-05:00", true)]
    [DataRow(false, "2026-11-01T01:30:00-05:00", "2026-11-01T01:30:00-05:00", true)]
    [DataRow(false, "2026-06-15T14:00:00-04:00", "2026-06-15T14:00:00-04:00", true)]
    [DataRow(false, "2026-11-01T01:30:00-04:00", "2026-11-01T01:45:00-05:00", false)]
    [DataRow(true, "2026-11-01T01:30:00-04:00", "2026-11-01T01:30:00-05:00", true)]
    [DataRow(true, "2026-11-01T01:30:00-05:00", "2026-11-01T01:30:00-05:00", true)]
    [DataRow(true, "2026-06-15T14:00:00-04:00", "2026-06-15T14:00:00-04:00", true)]
    [DataRow(true, "2026-11-01T01:30:00-04:00", "2026-11-01T01:45:00-05:00", false)]
    public async Task Recovered_Notifications_Use_The_Confirmed_Wall_Time_And_Preserve_The_Original_Offset(
        bool processingFailed, string attemptedTime, string persistedTime, bool keepAttemptedOffset)
    {
        var attempted = DateTimeOffset.Parse(attemptedTime, CultureInfo.InvariantCulture);
        var persisted = DateTimeOffset.Parse(persistedTime, CultureInfo.InvariantCulture);
        var expected = keepAttemptedOffset ? attempted : persisted;
        var clock = new Mock<TimeProvider>();
        clock.Setup(c => c.GetUtcNow()).Returns(attempted.ToUniversalTime());
        clock.SetupGet(c => c.LocalTimeZone).Returns(TimeZoneInfo.FindSystemTimeZoneById("Eastern Standard Time"));

        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var tracker = CreateTrackerMock();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor.Object, tracker.Object, notifications.Object,
            new TestLogger<DecisionProcessingJob>(), clock.Object);

        var claimId = Guid.Empty;
        tracker.Setup(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null))
            .Callback((int _, string _, Guid claim, DateTimeOffset _, string? _) => claimId = claim)
            .ReturnsAsync(true);
        const string savedDiagnostic = "Saved processing failure.";
        tracker.Setup(t => t.GetByBatchIdAsync(BatchId)).ReturnsAsync(() => new DecisionBatchStatus
        {
            BatchId = BatchId,
            JobId = HangfireJobId,
            StartedAt = attempted.AddMinutes(-1),
            ExecutionClaimAttemptId = claimId,
            CompletedAt = processingFailed ? null : persisted,
            FailedAt = processingFailed ? persisted : null,
            FailureMessage = processingFailed ? savedDiagnostic : null
        });
        var lostAcknowledgement = new InvalidOperationException("Terminal write acknowledgement was lost.");
        if (processingFailed)
        {
            var processingError = new InvalidOperationException("Processing failed.");
            executor.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ThrowsAsync(processingError);
            tracker.Setup(t => t.FailAsync(BatchId, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
                .ThrowsAsync(lostAcknowledgement);
            notifications.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), savedDiagnostic))
                .Returns(Task.CompletedTask);

            (await Assert.ThrowsExceptionAsync<InvalidOperationException>(() => worker.ExecuteAsync(BatchId, UserEmail)))
                .Should().BeSameAs(processingError);
            tracker.Verify(t => t.FailAsync(BatchId, It.Is<DateTimeOffset>(at => at.EqualsExact(attempted)),
                It.IsAny<string>()), Times.Once);
            notifications.Verify(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), savedDiagnostic), Times.Once);
        }
        else
        {
            executor.Setup(e => e.ExecuteAsync(BatchId, UserEmail, default)).ReturnsAsync(MixedSummary);
            tracker.Setup(t => t.CompleteAsync(BatchId, It.IsAny<DateTimeOffset>())).ThrowsAsync(lostAcknowledgement);
            notifications.Setup(n => n.NotifyCompletedAsync(UserEmail, MixedSummary, It.IsAny<DateTimeOffset>()))
                .Returns(Task.CompletedTask);

            await worker.ExecuteAsync(BatchId, UserEmail);
            tracker.Verify(t => t.CompleteAsync(BatchId, It.Is<DateTimeOffset>(at => at.EqualsExact(attempted))), Times.Once);
            notifications.Verify(n => n.NotifyCompletedAsync(UserEmail, MixedSummary, It.IsAny<DateTimeOffset>()), Times.Once);
        }

        var notifiedAt = (DateTimeOffset)notifications.Invocations.Single().Arguments[2];
        notifiedAt.Offset.Should().Be(expected.Offset);
        notifiedAt.UtcDateTime.Should().Be(expected.UtcDateTime);
    }

    [DataTestMethod]
    [DataRow("direct call")]
    [DataRow("completed")]
    [DataRow("reconciled")]
    [DataRow("cancelled")]
    [DataRow("different job")]
    [DataRow("missing job ID")]
    [DataRow("different batch")]
    [DataRow("missing batch")]
    public async Task ExecuteAsync_When_Claim_Is_Rejected_Leaves_Processing_And_Notifications_Untouched(string scenario)
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();
        var jobId = scenario == "direct call" ? null : HangfireJobId;
        trackerMock.Setup(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), jobId)).ReturnsAsync(false);
        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var now = DateTimeOffset.UnixEpoch;
        var active = new DecisionBatchStatus
        {
            BatchId = BatchId,
            JobId = HangfireJobId,
            StartedAt = now,
            ExecutionStartedAt = now,
            ProcessingStartedAt = now
        };
        var recovery = active with { FailureMessage = "Catalog recovery required." };
        var context = jobId is null ? null : CreateHangfireContext();
        if (context is not null)
        {
            DecisionBatchStatus? persisted = scenario switch
            {
                "completed" => active with { CompletedAt = now },
                "reconciled" => recovery with { CompletedAt = now },
                "cancelled" => recovery with { ExecutionStartedAt = null, ProcessingStartedAt = null, FailedAt = now },
                "different job" => recovery with { JobId = "a-different-job" },
                "missing job ID" => recovery with { JobId = string.Empty },
                "different batch" => recovery with { BatchId = BatchId + 1 },
                "missing batch" => null,
                _ => throw new ArgumentOutOfRangeException(nameof(scenario))
            };
            trackerMock.Setup(t => t.GetByBatchIdAsync(BatchId)).ReturnsAsync(persisted);
        }

        await job.ExecuteAsync(BatchId, UserEmail, context);

        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), jobId), Times.Once);
        trackerMock.Verify(t => t.GetByBatchIdAsync(BatchId), context is null ? Times.Never() : Times.Once());
        trackerMock.VerifyNoOtherCalls();
        executorMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();
        logger.Entries.Should().BeEmpty();
    }

    [TestMethod]
    public async Task A_Rejected_Claim_With_An_Unreadable_Batch_Logs_And_Propagates_The_Error()
    {
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var tracker = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();
        var worker = new DecisionProcessingJob(executor.Object, tracker.Object, notifications.Object, logger);
        var readError = new InvalidOperationException("Job outcome is unavailable.");
        tracker.Setup(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), HangfireJobId)).ReturnsAsync(false);
        tracker.Setup(t => t.GetByBatchIdAsync(BatchId)).ThrowsAsync(readError);
        var batchLock = new Mock<IDisposable>();
        var connection = new Mock<IStorageConnection>(MockBehavior.Strict);
        connection.Setup(c => c.AcquireDistributedLock($"bib-dedupe:batch:{BatchId}", It.IsAny<TimeSpan>())).Returns(batchLock.Object);

        var error = await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => worker.ExecuteAsync(BatchId, UserEmail, CreateHangfireContext(connection.Object)));
        error.Should().BeSameAs(readError);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error && e.Exception == error &&
            e.Message.Contains(HangfireJobId) && e.Message.Contains(BatchId.ToString(CultureInfo.InvariantCulture)));
        tracker.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), HangfireJobId), Times.Once);
        tracker.Verify(t => t.GetByBatchIdAsync(BatchId), Times.Once);
        batchLock.Verify(l => l.Dispose(), Times.Once);
        tracker.VerifyNoOtherCalls();
        executor.VerifyNoOtherCalls();
        notifications.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Storage_Failure_Acquiring_The_Batch_Lock_Fails_Before_Claiming()
    {
        var executor = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var tracker = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(executor.Object, tracker.Object, notifications.Object, new TestLogger<DecisionProcessingJob>());
        var connection = new Mock<IStorageConnection>(MockBehavior.Strict);
        var storageError = new InvalidOperationException("Hangfire storage is unavailable.");
        connection.Setup(c => c.AcquireDistributedLock($"bib-dedupe:batch:{BatchId}", It.IsAny<TimeSpan>())).Throws(storageError);

        (await Assert.ThrowsExceptionAsync<InvalidOperationException>(
            () => worker.ExecuteAsync(BatchId, UserEmail, CreateHangfireContext(connection.Object)))).Should().BeSameAs(storageError);

        connection.Verify(c => c.AcquireDistributedLock($"bib-dedupe:batch:{BatchId}", It.IsAny<TimeSpan>()), Times.Once);
        tracker.VerifyNoOtherCalls();
        executor.VerifyNoOtherCalls();
        notifications.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ExecuteAsync_Legacy_Job_Cannot_Claim_Any_Batch()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();
        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        await job.ExecuteAsync(UserEmail);

        trackerMock.VerifyNoOtherCalls();
        executorMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("Ignoring legacy decision processing job without a batch ID");
    }

    private static PerformContext CreateHangfireContext(IStorageConnection? connection = null)
    {
        var storage = new Mock<JobStorage>(MockBehavior.Strict);
        var batchLock = Mock.Of<IDisposable>();
        connection ??= Mock.Of<IStorageConnection>(c =>
            c.AcquireDistributedLock(It.IsAny<string>(), It.IsAny<TimeSpan>()) == batchLock);
        return new(storage.Object, connection,
            new BackgroundJob(HangfireJobId,
                Job.FromExpression<DecisionProcessingJob>(worker => worker.ExecuteAsync(BatchId, UserEmail, null)), DateTime.UtcNow),
            Mock.Of<IJobCancellationToken>());
    }

    private static Mock<IDecisionBatchTracker> CreateTrackerMock()
    {
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        trackerMock.Setup(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), null)).ReturnsAsync(true);
        trackerMock.Setup(t => t.GetSuccessfulProcessingAsync(BatchId, UserEmail, It.IsAny<Guid>()))
            .ReturnsAsync((DecisionProcessingSummary?)null);
        return trackerMock;
    }

}
