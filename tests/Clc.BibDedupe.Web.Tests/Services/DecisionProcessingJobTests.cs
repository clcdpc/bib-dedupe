using System;
using System.Threading;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionProcessingJobTests
{
    private Mock<IDecisionProcessingExecutor> _executorMock = null!;
    private Mock<IDecisionBatchTracker> _trackerMock = null!;
    private Mock<IDecisionBatchNotificationService> _notificationServiceMock = null!;
    private TestLogger<DecisionProcessingJob> _logger = null!;
    private DecisionProcessingJob _job = null!;

    [TestInitialize]
    public void Initialize()
    {
        _executorMock = new Mock<IDecisionProcessingExecutor>(MockBehavior.Strict);
        _trackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        _notificationServiceMock = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        _logger = new TestLogger<DecisionProcessingJob>();

        _job = new DecisionProcessingJob(
            _executorMock.Object,
            _trackerMock.Object,
            _notificationServiceMock.Object,
            _logger);
    }

    [TestMethod]
    public async Task Execution_Succeeds_And_Notifies()
    {
        var userEmail = "test@example.com";
        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };

        _executorMock
            .Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summary);

        _trackerMock
            .Setup(t => t.CompleteAsync(userEmail, It.IsAny<DateTimeOffset>()))
            .Returns(Task.CompletedTask);

        _notificationServiceMock
            .Setup(n => n.NotifyCompletedAsync(userEmail, summary, It.IsAny<DateTimeOffset>()))
            .Returns(Task.CompletedTask);

        await _job.ExecuteAsync(userEmail);

        _executorMock.Verify(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()), Times.Once);
        _trackerMock.Verify(t => t.CompleteAsync(userEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        _notificationServiceMock.Verify(n => n.NotifyCompletedAsync(userEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [TestMethod]
    public async Task Notification_Failure_During_Success_Is_Logged_And_Ignored()
    {
        var userEmail = "test@example.com";
        var summary = new DecisionProcessingSummary { TotalDecisions = 10, SucceededCount = 10, FailedCount = 0 };

        _executorMock
            .Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()))
            .ReturnsAsync(summary);

        _trackerMock
            .Setup(t => t.CompleteAsync(userEmail, It.IsAny<DateTimeOffset>()))
            .Returns(Task.CompletedTask);

        var notificationException = new InvalidOperationException("Email server down");
        _notificationServiceMock
            .Setup(n => n.NotifyCompletedAsync(userEmail, summary, It.IsAny<DateTimeOffset>()))
            .ThrowsAsync(notificationException);

        await _job.ExecuteAsync(userEmail);

        _executorMock.Verify(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()), Times.Once);
        _trackerMock.Verify(t => t.CompleteAsync(userEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        _notificationServiceMock.Verify(n => n.NotifyCompletedAsync(userEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);

        _logger.Entries.Should().ContainSingle(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Error &&
            e.Message.Contains("Failed to send completion notification"));
    }

    [TestMethod]
    public async Task Execution_Failure_Updates_Tracker_Notifies_And_Rethrows()
    {
        var userEmail = "test@example.com";
        var expectedException = new InvalidOperationException("Something went wrong");

        _executorMock
            .Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()))
            .ThrowsAsync(expectedException);

        _trackerMock
            .Setup(t => t.FailAsync(userEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Contains("Something went wrong"))))
            .Returns(Task.CompletedTask);

        _notificationServiceMock
            .Setup(n => n.NotifyFailedAsync(userEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Contains("Something went wrong"))))
            .Returns(Task.CompletedTask);

        var action = () => _job.ExecuteAsync(userEmail);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("Something went wrong");

        _trackerMock.Verify(t => t.FailAsync(userEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Contains("Something went wrong"))), Times.Once);
        _notificationServiceMock.Verify(n => n.NotifyFailedAsync(userEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Contains("Something went wrong"))), Times.Once);
    }

    [TestMethod]
    public async Task Long_Exception_Message_Is_Truncated_Before_Recording_Failure()
    {
        var userEmail = "test@example.com";
        var extremelyLongMessage = new string('A', 2000);
        var expectedException = new InvalidOperationException(extremelyLongMessage);

        _executorMock
            .Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()))
            .ThrowsAsync(expectedException);

        _trackerMock
            .Setup(t => t.FailAsync(userEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Length == 1024)))
            .Returns(Task.CompletedTask);

        _notificationServiceMock
            .Setup(n => n.NotifyFailedAsync(userEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Length == 1024)))
            .Returns(Task.CompletedTask);

        var action = () => _job.ExecuteAsync(userEmail);

        await action.Should().ThrowAsync<InvalidOperationException>();

        _trackerMock.Verify(t => t.FailAsync(userEmail, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Length == 1024)), Times.Once);
        _notificationServiceMock.Verify(n => n.NotifyFailedAsync(userEmail, null, It.IsAny<DateTimeOffset>(), It.Is<string>(m => m.Length == 1024)), Times.Once);
    }

    [TestMethod]
    public async Task Notification_Failure_During_Execution_Failure_Is_Logged_And_Original_Exception_Is_Thrown()
    {
        var userEmail = "test@example.com";
        var executionException = new InvalidOperationException("Execution failed");
        var notificationException = new InvalidOperationException("Notification failed");

        _executorMock
            .Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>()))
            .ThrowsAsync(executionException);

        _trackerMock
            .Setup(t => t.FailAsync(userEmail, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .Returns(Task.CompletedTask);

        _notificationServiceMock
            .Setup(n => n.NotifyFailedAsync(userEmail, null, It.IsAny<DateTimeOffset>(), It.IsAny<string>()))
            .ThrowsAsync(notificationException);

        var action = () => _job.ExecuteAsync(userEmail);

        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("Execution failed");

        _logger.Entries.Should().Contain(e =>
            e.Level == Microsoft.Extensions.Logging.LogLevel.Error &&
            e.Message.Contains("Failed to send failure notification"));
    }
}
