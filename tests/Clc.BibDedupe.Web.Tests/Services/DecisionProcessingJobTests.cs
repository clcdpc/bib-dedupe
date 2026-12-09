using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.Extensions.Logging;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionProcessingJobTests
{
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
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var writeStarted = new TaskCompletionSource<DateTimeOffset>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifiedAfterWrite = false;

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ReturnsAsync(MixedSummary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()))
            .Callback((string _, DateTimeOffset timestamp) => writeStarted.TrySetResult(timestamp))
            .Returns(writeCompleted.Task);
        notificationMock.Setup(n => n.NotifyCompletedAsync(UserEmail, It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()))
            .Callback(() => notifiedAfterWrite = writeCompleted.Task.IsCompletedSuccessfully)
            .Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var execution = job.ExecuteAsync(UserEmail);

        DateTimeOffset completedAt;
        try
        {
            completedAt = await writeStarted.Task.WaitAsync(TestTimeout);
            notificationMock.VerifyNoOtherCalls();
        }
        finally
        {
            writeCompleted.TrySetResult();
            await execution.WaitAsync(TestTimeout);
        }

        notifiedAfterWrite.Should().BeTrue();
        completedAt.Offset.Should().Be(TimeZoneInfo.Local.GetUtcOffset(completedAt));
        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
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
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };
        var sequence = new MockSequence();
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completedAt = default(DateTimeOffset);

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ReturnsAsync(summary);
        trackerMock.InSequence(sequence).Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()))
            .Callback((string _, DateTimeOffset timestamp) => completedAt = timestamp)
            .Returns(Task.CompletedTask);
        notificationMock.InSequence(sequence)
            .Setup(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>()))
            .Returns(notification.Task);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        // The executor and tracker tasks complete inline, so the notification is the first pending task.
        var execution = job.ExecuteAsync(UserEmail);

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

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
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
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var exception = new InvalidOperationException("Executor failed");
        var writeStarted = new TaskCompletionSource<(DateTimeOffset Timestamp, string Message)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var writeCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notifiedAfterWrite = false;

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((string _, DateTimeOffset timestamp, string message) => writeStarted.TrySetResult((timestamp, message)))
            .Returns(writeCompleted.Task);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback(() => notifiedAfterWrite = writeCompleted.Task.IsCompletedSuccessfully)
            .Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var execution = job.ExecuteAsync(UserEmail);

        (DateTimeOffset Timestamp, string Message) failure;
        try
        {
            failure = await writeStarted.Task.WaitAsync(TestTimeout);
            notificationMock.VerifyNoOtherCalls();
        }
        finally
        {
            writeCompleted.TrySetResult();
            var thrown = await FluentActions.Awaiting(() => execution.WaitAsync(TestTimeout))
                .Should().ThrowAsync<InvalidOperationException>();
            thrown.Which.Should().BeSameAs(exception);
        }

        notifiedAfterWrite.Should().BeTrue();
        failure.Timestamp.Offset.Should().Be(TimeZoneInfo.Local.GetUtcOffset(failure.Timestamp));
        failure.Message.Should().Contain(exception.Message);
        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), failure.Message), Times.Once);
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
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var longMessage = new string('a', 2000);
        var exception = new InvalidOperationException(longMessage);
        var failedAt = default(DateTimeOffset);

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((string _, DateTimeOffset timestamp, string _) => failedAt = timestamp)
            .Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(UserEmail);

        var thrown = await act.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(exception);

        var expectedFailureMessage = exception.ToString()[..1024];
        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), expectedFailureMessage), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null,
            It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(failedAt)), expectedFailureMessage), Times.Once);
        notificationMock.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Tracker_Complete_Throws_Uses_Summary_In_Failure_Notification()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var exception = new Exception("Tracker complete failed");
        var failedAt = default(DateTimeOffset);
        var failureMessage = string.Empty;

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ReturnsAsync(MixedSummary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>())).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((string _, DateTimeOffset timestamp, string message) => (failedAt, failureMessage) = (timestamp, message))
            .Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(UserEmail);

        var thrown = await act.Should().ThrowAsync<Exception>();
        thrown.Which.Should().BeSameAs(exception);

        failureMessage.Should().Contain(exception.Message);
        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), failureMessage), Times.Once);
        trackerMock.VerifyNoOtherCalls();
        notificationMock.Verify(n => n.NotifyCompletedAsync(It.IsAny<string>(), It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()), Times.Never);
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail,
            It.Is<DecisionProcessingSummary>(s => s != null && s.TotalDecisions == 10 && s.SucceededCount == 8 && s.FailedCount == 2),
            It.Is<DateTimeOffset>(timestamp => timestamp.EqualsExact(failedAt)), failureMessage), Times.Once);
        notificationMock.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExecuteAsync_Awaits_Failure_Notification_And_Rethrows_Original_Exception(bool deliveryFails)
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var originalException = new InvalidOperationException("Executor failed");
        var sequence = new MockSequence();
        var notification = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedAt = default(DateTimeOffset);
        var failureMessage = string.Empty;

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ThrowsAsync(originalException);
        trackerMock.InSequence(sequence).Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Callback((string _, DateTimeOffset timestamp, string message) => (failedAt, failureMessage) = (timestamp, message))
            .Returns(Task.CompletedTask);
        notificationMock.InSequence(sequence)
            .Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Returns(notification.Task);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);
        var execution = job.ExecuteAsync(UserEmail);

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
        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), failureMessage), Times.Once);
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
}
