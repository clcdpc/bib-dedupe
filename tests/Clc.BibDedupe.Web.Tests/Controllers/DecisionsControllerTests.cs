using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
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

    [TestMethod]
    public async Task Index_Returns_View_With_Items_When_No_Batch_In_Progress()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var items = new List<PairDecision> { new() { Pair = new BibDupePair { LeftBibId = 1, RightBibId = 2 } } };

        submissionServiceMock.Setup(s => s.GetCurrentBatchAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        storeMock.Setup(s => s.GetAllAsync(UserEmail)).ReturnsAsync(items);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<DecisionIndexViewModel>().Subject;

        model.Decisions.Should().BeEquivalentTo(items);
        model.BatchStatus.Should().BeNull();
        model.ContainerClass.Should().Be("container-fluid");

        submissionServiceMock.VerifyAll();
        storeMock.VerifyAll();
    }

    [TestMethod]
    public async Task Index_Returns_View_With_Empty_Items_When_Batch_In_Progress()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var batchStatus = new DecisionBatchStatus { JobId = "batch123", StartedAt = DateTimeOffset.Now };

        submissionServiceMock.Setup(s => s.GetCurrentBatchAsync(UserEmail)).ReturnsAsync(batchStatus);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<DecisionIndexViewModel>().Subject;

        model.Decisions.Should().BeEmpty();
        model.BatchStatus.Should().Be(batchStatus);
        model.ContainerClass.Should().Be("container-fluid");

        submissionServiceMock.VerifyAll();
        storeMock.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Batches_Returns_View_With_History()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var history = new List<DecisionBatchHistory> { new() { BatchId = 1, StartedAt = DateTimeOffset.Now } };

        historyServiceMock.Setup(s => s.GetHistoryAsync(UserEmail)).ReturnsAsync(history);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Batches();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<DecisionBatchHistoryViewModel>().Subject;

        model.Batches.Should().BeEquivalentTo(history);
        model.ContainerClass.Should().Be("container-fluid");

        historyServiceMock.VerifyAll();
    }

    [TestMethod]
    public void Review_Redirects_To_ReviewController()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = controller.Review(10, 20);

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ControllerName.Should().Be("Review");
        redirectResult.ActionName.Should().Be("Index");
        redirectResult.RouteValues.Should().ContainKey("leftBibId").WhoseValue.Should().Be(10);
        redirectResult.RouteValues.Should().ContainKey("rightBibId").WhoseValue.Should().Be(20);
    }

    [TestMethod]
    public async Task Remove_Returns_Conflict_When_Batch_In_Progress()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        batchTrackerMock.Setup(s => s.GetCurrentAsync(UserEmail)).ReturnsAsync(new DecisionBatchStatus { JobId = "batch1", StartedAt = DateTimeOffset.Now });

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Remove(10, 20);

        var conflictResult = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflictResult.Value.Should().Be("A submission is already in progress.");

        batchTrackerMock.VerifyAll();
        storeMock.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Remove_Removes_From_Store_And_Redirects_When_Not_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        batchTrackerMock.Setup(s => s.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        storeMock.Setup(s => s.RemoveAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Remove(10, 20);

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");

        batchTrackerMock.VerifyAll();
        storeMock.VerifyAll();
    }

    [TestMethod]
    public async Task Remove_Removes_From_Store_And_Returns_Ok_When_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        batchTrackerMock.Setup(s => s.GetCurrentAsync(UserEmail)).ReturnsAsync((DecisionBatchStatus?)null);
        storeMock.Setup(s => s.RemoveAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var result = await controller.Remove(10, 20);

        result.Should().BeOfType<OkResult>();

        batchTrackerMock.VerifyAll();
        storeMock.VerifyAll();
    }

    [TestMethod]
    public async Task Submit_Success_Redirects_When_Not_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var submitResult = DecisionSubmissionResult.Started(new DecisionBatchStatus { JobId = "b1", StartedAt = DateTimeOffset.Now });
        submissionServiceMock.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(submitResult);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Submit();

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");

        submissionServiceMock.VerifyAll();
    }

    [TestMethod]
    public async Task Submit_Success_Returns_Ok_With_StartedAt_When_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var startedAt = DateTimeOffset.Now;
        var submitResult = DecisionSubmissionResult.Started(new DecisionBatchStatus { JobId = "b1", StartedAt = startedAt });
        submissionServiceMock.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(submitResult);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var result = await controller.Submit();

        var okResult = result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ToDictionary(okResult.Value!);
        payload["startedAt"].Should().Be(startedAt);

        submissionServiceMock.VerifyAll();
    }

    [TestMethod]
    public async Task Submit_Failure_With_BatchStatus_Returns_Conflict_When_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var startedAt = DateTimeOffset.Now;
        var submitResult = DecisionSubmissionResult.AlreadyInProgress(new DecisionBatchStatus { JobId = "b1", StartedAt = startedAt });
        submissionServiceMock.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(submitResult);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var result = await controller.Submit();

        var statusCodeResult = result.Should().BeOfType<ObjectResult>().Subject;
        statusCodeResult.StatusCode.Should().Be(StatusCodes.Status409Conflict);

        var payload = ToDictionary(statusCodeResult.Value!);
        payload["error"].Should().Be(submitResult.ErrorMessage);
        payload["startedAt"].Should().Be(startedAt);

        submissionServiceMock.VerifyAll();
    }

    [TestMethod]
    public async Task Submit_Failure_Without_BatchStatus_Returns_BadRequest_When_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var submitResult = DecisionSubmissionResult.NoDecisions();
        submissionServiceMock.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(submitResult);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);
        controller.Request.Headers.XRequestedWith = "XMLHttpRequest";

        var result = await controller.Submit();

        var statusCodeResult = result.Should().BeOfType<ObjectResult>().Subject;
        statusCodeResult.StatusCode.Should().Be(StatusCodes.Status400BadRequest);

        var payload = ToDictionary(statusCodeResult.Value!);
        payload["error"].Should().Be(submitResult.ErrorMessage);
        payload["startedAt"].Should().BeNull();

        submissionServiceMock.VerifyAll();
    }

    [TestMethod]
    public async Task Submit_Failure_Sets_TempData_And_Redirects_When_Not_Ajax()
    {
        var storeMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var submissionServiceMock = new Mock<IDecisionSubmissionService>(MockBehavior.Strict);
        var batchTrackerMock = new Mock<IDecisionBatchTracker>(MockBehavior.Strict);
        var historyServiceMock = new Mock<IDecisionBatchHistoryService>(MockBehavior.Strict);

        var submitResult = DecisionSubmissionResult.NoDecisions();
        submissionServiceMock.Setup(s => s.SubmitAsync(UserEmail)).ReturnsAsync(submitResult);

        var controller = CreateController(storeMock, submissionServiceMock, batchTrackerMock, historyServiceMock);

        var result = await controller.Submit();

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");

        controller.TempData["Error"].Should().Be(submitResult.ErrorMessage);

        submissionServiceMock.VerifyAll();
    }

    private static DecisionsController CreateController(
        Mock<IDecisionStore> storeMock,
        Mock<IDecisionSubmissionService> submissionServiceMock,
        Mock<IDecisionBatchTracker> batchTrackerMock,
        Mock<IDecisionBatchHistoryService> historyServiceMock)
    {
        var controller = new DecisionsController(
            storeMock.Object,
            submissionServiceMock.Object,
            batchTrackerMock.Object,
            historyServiceMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.Email, UserEmail) },
                        authenticationType: "test"))
                }
            },
            TempData = new Mock<ITempDataDictionary>().Object
        };

        // Re-assign TempData to use a real TempDataDictionary for testing
        var tempDataProvider = new Mock<ITempDataProvider>();
        controller.TempData = new TempDataDictionary(controller.HttpContext, tempDataProvider.Object);

        return controller;
    }

    private static Dictionary<string, object?> ToDictionary(object value)
    {
        return value.GetType()
            .GetProperties()
            .ToDictionary(p => p.Name, p => p.GetValue(value));
    }
}
