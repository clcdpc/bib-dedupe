using System.Security.Claims;
using System.Text.Json;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class DecisionsControllerTests
{
    private const string UserEmail = "user@example.com";
    private static readonly DateTimeOffset StartedAt = new(2026, 1, 15, 10, 0, 0, TimeSpan.FromHours(-5));
    private static readonly DecisionBatchStatus ActiveBatch = new() { JobId = "batch-1", StartedAt = StartedAt };

    private readonly Mock<IDecisionStore> _store = new(MockBehavior.Strict);
    private readonly Mock<IDecisionSubmissionService> _submission = new(MockBehavior.Strict);
    private readonly Mock<IDecisionBatchTracker> _tracker = new(MockBehavior.Strict);
    private readonly Mock<IDecisionBatchHistoryService> _history = new(MockBehavior.Strict);

    [TestMethod]
    public async Task Index_Lists_Decisions_When_No_Batch_Is_Active()
    {
        var decisions = new[]
        {
            new PairDecision { Pair = new BibDupePair { LeftBibId = 1, RightBibId = 2 }, Action = BibDupePairAction.KeepLeft }
        };
        _submission.Setup(s => s.GetCurrentBatchAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        _store.Setup(s => s.GetAllAsync(UserEmail)).ReturnsAsync(decisions);

        var view = (await CreateController().Index()).Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<DecisionIndexViewModel>().Subject;

        model.Decisions.Should().Equal(decisions);
        model.BatchStatus.Should().BeNull();
        model.ContainerClass.Should().Be("container-fluid");
        _submission.Verify(s => s.GetCurrentBatchAsync(UserEmail), Times.Once);
        _store.Verify(s => s.GetAllAsync(UserEmail), Times.Once);
    }

    [TestMethod]
    public async Task Index_Shows_The_Active_Batch_Without_Reading_Decisions()
    {
        _submission.Setup(s => s.GetCurrentBatchAsync(UserEmail)).ReturnsAsync(ActiveBatch);

        var view = (await CreateController().Index()).Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<DecisionIndexViewModel>().Subject;

        model.Decisions.Should().BeEmpty();
        model.BatchStatus.Should().Be(ActiveBatch);
        model.ContainerClass.Should().Be("container-fluid");
        _submission.Verify(s => s.GetCurrentBatchAsync(UserEmail), Times.Once);
        _store.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Batches_Shows_The_Reviewers_Batch_History()
    {
        var batches = new[] { new DecisionBatchHistory { BatchId = 1, StartedAt = StartedAt } };
        _history.Setup(h => h.GetHistoryAsync(UserEmail)).ReturnsAsync(batches);

        var view = (await CreateController().Batches()).Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<DecisionBatchHistoryViewModel>().Subject;

        model.Batches.Should().Equal(batches);
        model.ContainerClass.Should().Be("container-fluid");
        _history.Verify(h => h.GetHistoryAsync(UserEmail), Times.Once);
    }

    [TestMethod]
    public void Review_Redirects_To_The_Selected_Pair()
    {
        var redirect = CreateController().Review(10, 20).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ControllerName.Should().Be("Review");
        redirect.ActionName.Should().Be(nameof(ReviewController.Index));
        redirect.RouteValues.Should().ContainKey("leftBibId").WhoseValue.Should().Be(10);
        redirect.RouteValues.Should().ContainKey("rightBibId").WhoseValue.Should().Be(20);
    }

    [TestMethod]
    public async Task Remove_Rejects_The_Request_While_A_Batch_Is_Active()
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync(ActiveBatch);

        var conflict = (await CreateController().Remove(10, 20)).Should().BeOfType<ConflictObjectResult>().Subject;

        conflict.Value.Should().Be("A submission is already in progress.");
        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        _store.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Remove_Returns_Ok_For_Ajax_Requests()
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        _store.Setup(s => s.RemoveAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);

        (await CreateController(ajax: true).Remove(10, 20)).Should().BeOfType<OkResult>();

        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        _store.Verify(s => s.RemoveAsync(UserEmail, 10, 20), Times.Once);
    }

    [TestMethod]
    public async Task Remove_Redirects_For_Non_Ajax_Requests()
    {
        _tracker.Setup(t => t.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        _store.Setup(s => s.RemoveAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);

        var redirect = (await CreateController().Remove(10, 20)).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(DecisionsController.Index));
        _tracker.Verify(t => t.GetCurrentAsync(UserEmail), Times.Once);
        _store.Verify(s => s.RemoveAsync(UserEmail, 10, 20), Times.Once);
    }

    [TestMethod]
    public async Task Submit_Returns_The_Batch_Start_Time_For_Ajax_Requests()
    {
        _submission.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(DecisionSubmissionResult.Started(ActiveBatch));

        var ok = (await CreateController(ajax: true).Submit()).Should().BeOfType<OkObjectResult>().Subject;

        var startedAt = JsonSerializer.SerializeToElement(ok.Value).GetProperty("startedAt").GetDateTimeOffset();
        startedAt.EqualsExact(StartedAt).Should().BeTrue();
        _submission.Verify(s => s.SubmitAsync(UserEmail), Times.Once);
    }

    [TestMethod]
    public async Task Submit_Redirects_On_Success_For_Non_Ajax_Requests()
    {
        _submission.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(DecisionSubmissionResult.Started(ActiveBatch));

        var redirect = (await CreateController().Submit()).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(DecisionsController.Index));
        _submission.Verify(s => s.SubmitAsync(UserEmail), Times.Once);
    }

    [DataTestMethod]
    [DataRow(true, StatusCodes.Status409Conflict)]
    [DataRow(false, StatusCodes.Status400BadRequest)]
    public async Task Submit_Returns_The_Reason_For_Rejected_Ajax_Requests(bool hasActiveBatch, int expectedStatus)
    {
        var rejection = hasActiveBatch
            ? DecisionSubmissionResult.AlreadyInProgress(ActiveBatch)
            : DecisionSubmissionResult.NoDecisions();
        _submission.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(rejection);

        var response = (await CreateController(ajax: true).Submit()).Should().BeOfType<ObjectResult>().Subject;

        response.StatusCode.Should().Be(expectedStatus);
        var payload = JsonSerializer.SerializeToElement(response.Value);
        payload.GetProperty("error").GetString().Should().Be(rejection.ErrorMessage);
        payload.GetProperty("startedAt").Deserialize<DateTimeOffset?>().Should().Be(rejection.BatchStatus?.StartedAt);
        _submission.Verify(s => s.SubmitAsync(UserEmail), Times.Once);
    }

    [TestMethod]
    public async Task Submit_Redirects_With_TempData_When_A_Non_Ajax_Request_Is_Rejected()
    {
        var rejection = DecisionSubmissionResult.NoDecisions();
        _submission.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(rejection);
        var controller = CreateController();
        var tempDataProvider = new Mock<ITempDataProvider>(MockBehavior.Strict);
        tempDataProvider.Setup(p => p.LoadTempData(controller.HttpContext)).Returns(new Dictionary<string, object>());
        controller.TempData = new TempDataDictionary(controller.HttpContext, tempDataProvider.Object);

        var redirect = (await controller.Submit()).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(DecisionsController.Index));
        controller.TempData.Peek("Error").Should().Be(rejection.ErrorMessage);
        _submission.Verify(s => s.SubmitAsync(UserEmail), Times.Once);
    }

    private DecisionsController CreateController(bool ajax = false)
    {
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, UserEmail)], "test"))
        };
        if (ajax)
        {
            httpContext.Request.Headers.XRequestedWith = "XMLHttpRequest";
        }

        return new DecisionsController(_store.Object, _submission.Object, _tracker.Object, _history.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
