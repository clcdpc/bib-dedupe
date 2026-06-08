using System;
using System.Threading;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Moq;
using FluentAssertions;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionProcessingJobTests
{
    private const string UserEmail = "user@example.com";

    [TestMethod]
    public async Task ExecuteAsync_Successfully_Processes_And_Notifies()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ReturnsAsync(summary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        await job.ExecuteAsync(UserEmail);

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        notificationMock.Verify(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);
        logger.Entries.Should().BeEmpty();
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Notification_Throws_Logs_Error_But_Succeeds()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ReturnsAsync(summary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>())).ThrowsAsync(new Exception("Notification failed"));

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        await job.ExecuteAsync(UserEmail);

        executorMock.Verify(e => e.ExecuteAsync(UserEmail, default), Times.Once);
        trackerMock.Verify(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        notificationMock.Verify(n => n.NotifyCompletedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);

        logger.Entries.Should().ContainSingle(e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains("Failed to send completion notification for user@example.com", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Executor_Throws_Fails_Tracker_And_Notifies()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var exception = new Exception("Executor failed");

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(UserEmail);

        await act.Should().ThrowAsync<Exception>().WithMessage("Executor failed");

        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(s => s.Contains("Executor failed", StringComparison.Ordinal))), Times.Once);
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(s => s.Contains("Executor failed", StringComparison.Ordinal))), Times.Once);

        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains("Failed to process decision batch for user@example.com", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Exception_Message_Is_Too_Long_Truncates_Message()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var longMessage = new string('a', 2000);
        var exception = new Exception(longMessage);

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(UserEmail);

        await act.Should().ThrowAsync<Exception>();

        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(s => s.Length <= 1024)), Times.Once);
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(s => s.Length <= 1024)), Times.Once);
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Tracker_Complete_Throws_Uses_Summary_In_Failure_Notification()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };
        var exception = new Exception("Tracker complete failed");

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ReturnsAsync(summary);
        trackerMock.Setup(t => t.CompleteAsync(UserEmail, It.IsAny<DateTimeOffset>())).ThrowsAsync(exception);

        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(UserEmail);

        await act.Should().ThrowAsync<Exception>().WithMessage("Tracker complete failed");

        trackerMock.Verify(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(s => s.Contains("Tracker complete failed", StringComparison.Ordinal))), Times.Once);
        notificationMock.Verify(n => n.NotifyFailedAsync(UserEmail, summary, It.IsAny<DateTimeOffset>(), It.Is<string>(s => s.Contains("Tracker complete failed", StringComparison.Ordinal))), Times.Once);
    }

    [TestMethod]
    public async Task ExecuteAsync_When_Failure_Notification_Throws_Logs_Error_But_Still_Throws_Original_Exception()
    {
        var executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        var trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var notificationMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var logger = new TestLogger<DecisionProcessingJob>();

        var originalException = new Exception("Executor failed");
        var notificationException = new Exception("Failure notification failed");

        executorMock.Setup(e => e.ExecuteAsync(UserEmail, default)).ThrowsAsync(originalException);
        trackerMock.Setup(t => t.FailAsync(UserEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).Returns(Task.CompletedTask);
        notificationMock.Setup(n => n.NotifyFailedAsync(UserEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>())).ThrowsAsync(notificationException);

        var job = new DecisionProcessingJob(executorMock.Object, trackerMock.Object, notificationMock.Object, logger);

        var act = () => job.ExecuteAsync(UserEmail);

        await act.Should().ThrowAsync<Exception>().WithMessage("Executor failed");

        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains("Failed to process decision batch for user@example.com", StringComparison.Ordinal));

        logger.Entries.Should().Contain(e =>
            e.Level == LogLevel.Error &&
            e.Message.Contains("Failed to send failure notification for user@example.com", StringComparison.Ordinal));
    }
}
