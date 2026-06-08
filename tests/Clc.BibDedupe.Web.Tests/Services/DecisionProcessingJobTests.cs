using System;
using System.Threading;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Moq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using FluentAssertions;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
public class DecisionProcessingJobTests
{
    private Mock<IDecisionProcessingExecutor> _executorMock = null!;
    private Mock<IDecisionBatchTracker> _trackerMock = null!;
    private Mock<IDecisionBatchNotificationService> _notificationServiceMock = null!;
    private TestLogger<DecisionProcessingJob> _logger = null!;
    private DecisionProcessingJob _sut = null!;

    [TestInitialize]
    public void TestInitialize()
    {
        _executorMock = new Mock<IDecisionProcessingExecutor>();
        _trackerMock = new Mock<IDecisionBatchTracker>();
        _notificationServiceMock = new Mock<IDecisionBatchNotificationService>();
        _logger = new TestLogger<DecisionProcessingJob>();

        _sut = new DecisionProcessingJob(
            _executorMock.Object,
            _trackerMock.Object,
            _notificationServiceMock.Object,
            _logger);
    }

    [TestMethod]
    public async Task ExecuteAsync_SuccessfullyProcesses_AndNotifies()
    {
        var userEmail = "test@example.com";
        var summary = new DecisionProcessingSummary { TotalDecisions = 5, SucceededCount = 5, FailedCount = 0 };
        _executorMock.Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>())).ReturnsAsync(summary);

        await _sut.ExecuteAsync(userEmail);

        _trackerMock.Verify(t => t.CompleteAsync(userEmail, It.IsAny<DateTimeOffset>()), Times.Once);
        _notificationServiceMock.Verify(n => n.NotifyCompletedAsync(userEmail, summary, It.IsAny<DateTimeOffset>()), Times.Once);
    }

    [TestMethod]
    public async Task ExecuteAsync_WhenExecutorThrowsException_FailsAndNotifiesAndRethrows()
    {
        var userEmail = "test@example.com";
        var expectedException = new InvalidOperationException("Something went wrong");
        _executorMock.Setup(e => e.ExecuteAsync(userEmail, It.IsAny<CancellationToken>())).ThrowsAsync(expectedException);

        Func<Task> act = () => _sut.ExecuteAsync(userEmail);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("Something went wrong");

        _trackerMock.Verify(t => t.FailAsync(
            userEmail,
            It.IsAny<DateTimeOffset>(),
            It.Is<string>(msg => msg.Contains("Something went wrong"))),
            Times.Once);

        _notificationServiceMock.Verify(n => n.NotifyFailedAsync(
            userEmail,
            null,
            It.IsAny<DateTimeOffset>(),
            It.Is<string>(msg => msg.Contains("Something went wrong"))),
            Times.Once);

        _logger.Entries.Should().ContainSingle(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Error)
            .Which.Message.Should().Contain("Failed to process decision batch");
    }
}
