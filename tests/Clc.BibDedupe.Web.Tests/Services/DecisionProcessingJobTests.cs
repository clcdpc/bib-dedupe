using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.Extensions.Logging;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionProcessingJobTests
{
    private const int BatchId = 37;
    private const string UserEmail = "user@example.com";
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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
        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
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

    [TestMethod]
    public async Task ExecuteAsync_When_Claim_Is_Rejected_Leaves_Processing_And_Notifications_Untouched()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();
        trackerMock.Setup(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>())).ReturnsAsync(false);
        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        await job.ExecuteAsync(BatchId, UserEmail);

        trackerMock.Verify(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        executorMock.VerifyNoOtherCalls();
        notificationMock.VerifyNoOtherCalls();
        logger.Entries.Should().BeEmpty();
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

    private static Mock<IDecisionBatchTracker> CreateTrackerMock()
    {
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        trackerMock.Setup(t => t.TryClaimAsync(BatchId, UserEmail, It.IsAny<Guid>(), It.IsAny<DateTimeOffset>())).ReturnsAsync(true);
        trackerMock.Setup(t => t.GetSuccessfulProcessingAsync(BatchId, UserEmail, It.IsAny<Guid>()))
            .ReturnsAsync((DecisionProcessingSummary?)null);
        return trackerMock;
    }

}
