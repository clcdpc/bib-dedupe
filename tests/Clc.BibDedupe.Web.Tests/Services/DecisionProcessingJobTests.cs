using System;
using System.Threading.Tasks;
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

    [TestMethod]
    public async Task ExecuteAsync_SuccessfullyProcessesDecisions()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary
        {
            TotalDecisions = 5,
            SucceededCount = 5,
            FailedCount = 0
        };

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(summary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(
            executorMock.Object,
            trackerMock.Object,
            notificationMock.Object,
            logger);

        await job.ExecuteAsync(UserEmail);

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        notificationMock.Verify(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);

        logger.Entries.Should().BeEmpty();
    }

    [TestMethod]
    public async Task ExecuteAsync_WhenNotificationFails_CatchesAndLogsException()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary
        {
            TotalDecisions = 5,
            SucceededCount = 5,
            FailedCount = 0
        };

        var notificationException = new InvalidOperationException("Notification failed");

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>())).ReturnsAsync(summary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>())).ThrowsAsync(notificationException);

        var job = new DecisionProcessingJob(
            executorMock.Object,
            trackerMock.Object,
            notificationMock.Object,
            logger);

        // Act - Should not throw
        await job.ExecuteAsync(UserEmail);

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        notificationMock.Verify(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);

        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error &&
            entry.Message.Contains($"Failed to send completion notification for {UserEmail}"));
    }

    [TestMethod]
    public async Task ExecuteAsync_WhenExecutorFails_UpdatesTrackerAndSendsFailureNotification()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var processingException = new InvalidOperationException("Executor failed processing");

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>())).ThrowsAsync(processingException);
        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(
            executorMock.Object,
            trackerMock.Object,
            notificationMock.Object,
            logger);

        // Act & Assert
        var act = () => job.ExecuteAsync(UserEmail);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Executor failed processing");

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(msg => msg.Contains("Executor failed processing"))), Times.Once);
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(msg => msg.Contains("Executor failed processing"))), Times.Once);

        logger.Entries.Should().ContainSingle(entry =>
            entry.Level == LogLevel.Error &&
            entry.Message.Contains($"Failed to process decision batch for {UserEmail}"));
    }

    [TestMethod]
    public async Task ExecuteAsync_WhenExecutorAndFailureNotificationFail_CatchesAndLogsException()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var processingException = new InvalidOperationException("Executor failed processing");
        var notificationException = new InvalidOperationException("Notification failed");

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>())).ThrowsAsync(processingException);
        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).ThrowsAsync(notificationException);

        var job = new DecisionProcessingJob(
            executorMock.Object,
            trackerMock.Object,
            notificationMock.Object,
            logger);

        // Act & Assert
        var act = () => job.ExecuteAsync(UserEmail);
        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("Executor failed processing");

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, It.IsAny<System.Threading.CancellationToken>()), Times.Once);
        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(msg => msg.Contains("Executor failed processing"))), Times.Once);
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(msg => msg.Contains("Executor failed processing"))), Times.Once);

        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Error &&
            entry.Message.Contains($"Failed to process decision batch for {UserEmail}"));

        logger.Entries.Should().Contain(entry =>
            entry.Level == LogLevel.Error &&
            entry.Message.Contains($"Failed to send failure notification for {UserEmail}"));
    }
}
