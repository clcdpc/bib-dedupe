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
    private const string Version = "AAAAAAAAAAA=";
    private const string Snapshot = "[\"10:20:AAAAAAAAAAA=\"]";
    private static readonly DateTimeOffset StartedAt = new(2026, 1, 15, 10, 0, 0, TimeSpan.FromHours(-5));
    private static readonly DecisionBatchStatus ActiveBatch = new() { JobId = "batch-1", StartedAt = StartedAt };

    private readonly Mock<IDecisionStore> _store = new(MockBehavior.Strict);
    private readonly Mock<IDecisionSubmissionService> _submission = new(MockBehavior.Strict);
    private readonly Mock<IDecisionBatchHistoryService> _history = new(MockBehavior.Strict);

    [TestMethod]
    public async Task PendingCount_Returns_Only_The_Authenticated_Reviewers_Count()
    {
        _store.Setup(s => s.CountPendingAsync(UserEmail)).ReturnsAsync(2);
        var response = (await CreateController().PendingCount()).Should().BeOfType<OkObjectResult>().Subject;
        JsonSerializer.Serialize(response.Value).Should().Be("""{"count":2}""");
    }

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

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("invalid")]
    [DataRow("[\"10:20:bad-version\"]")]
    [DataRow("[\"10:20:AAAAAAAAAAA=\",\"10:20:AAAAAAAAAAE=\"]")]
    public async Task Submit_Rejects_Missing_Or_Invalid_Snapshots(string? snapshot)
    {
        var error = (await CreateController(ajax: true).Submit(snapshot)).Should().BeOfType<ObjectResult>().Subject;
        error.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        JsonSerializer.SerializeToElement(error.Value).GetProperty("error").GetString().Should().Contain("Refresh");
        _submission.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("invalid")]
    [DataRow("eA==")]
    public async Task Remove_Rejects_Missing_Or_Invalid_Versions(string? version)
    {
        var error = (await CreateController(ajax: true).Remove(10, 20, version)).Should().BeOfType<ObjectResult>().Subject;
        error.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
        JsonSerializer.SerializeToElement(error.Value).GetProperty("error").GetString().Should().Contain("Refresh");
        _store.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Remove_Rejects_The_Request_While_A_Batch_Is_Active(bool ajax)
    {
        _store.Setup(s => s.RemoveAsync(UserEmail, 10, 20, It.Is<byte[]>(v => v.Length == 8 && v.All(b => b == 0)))).ThrowsAsync(new ActiveDecisionBatchExistsException(UserEmail));

        var conflict = (await CreateController(ajax).Remove(10, 20, Version)).Should().BeOfType<ConflictObjectResult>().Subject;

        var message = ajax
            ? JsonSerializer.SerializeToElement(conflict.Value).GetProperty("error").GetString()
            : conflict.Value as string;
        message.Should().Be("A submission is already in progress.");
        _store.Verify(s => s.RemoveAsync(UserEmail, 10, 20, It.Is<byte[]>(v => v.Length == 8 && v.All(b => b == 0))), Times.Once);
        _store.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Remove_Returns_The_Reviewers_Remaining_Pending_Count()
    {
        _store.Setup(s => s.RemoveAsync(UserEmail, 10, 20, It.Is<byte[]>(v => v.Length == 8 && v.All(b => b == 0)))).ReturnsAsync(true);
        _store.Setup(s => s.CountPendingAsync(UserEmail)).ReturnsAsync(2);

        var response = (await CreateController(ajax: true).Remove(10, 20, Version)).Should().BeOfType<OkObjectResult>().Subject;
        var payload = JsonSerializer.SerializeToElement(response.Value);
        payload.GetProperty("removed").GetBoolean().Should().BeTrue();
        payload.GetProperty("leftBibId").GetInt32().Should().Be(10);
        payload.GetProperty("rightBibId").GetInt32().Should().Be(20);
        payload.GetProperty("pendingCount").GetInt32().Should().Be(2);

        _store.Verify(s => s.RemoveAsync(UserEmail, 10, 20, It.Is<byte[]>(v => v.Length == 8 && v.All(b => b == 0))), Times.Once);
    }

    [TestMethod]
    public async Task Remove_Still_Succeeds_When_The_Count_Fails_After_Commit()
    {
        _store.Setup(s => s.RemoveAsync(UserEmail, 10, 20, It.IsAny<byte[]>())).ReturnsAsync(true);
        _store.Setup(s => s.CountPendingAsync(UserEmail)).ThrowsAsync(new TimeoutException());

        var response = (await CreateController(ajax: true).Remove(10, 20, Version)).Should().BeOfType<OkObjectResult>().Subject;
        var payload = JsonSerializer.SerializeToElement(response.Value);
        payload.GetProperty("removed").GetBoolean().Should().BeTrue();
        payload.GetProperty("pendingCount").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [TestMethod]
    public async Task Remove_Redirects_For_Non_Ajax_Requests()
    {
        _store.Setup(s => s.RemoveAsync(UserEmail, 10, 20, It.Is<byte[]>(v => v.Length == 8 && v.All(b => b == 0)))).ReturnsAsync(true);

        var redirect = (await CreateController().Remove(10, 20, Version)).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(DecisionsController.Index));
        _store.Verify(s => s.RemoveAsync(UserEmail, 10, 20, It.Is<byte[]>(v => v.Length == 8 && v.All(b => b == 0))), Times.Once);
    }

    [TestMethod]
    public async Task Submit_Acknowledges_Success_With_The_Batch_Start_Time_For_Ajax_Requests()
    {
        _submission.Setup(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" })))).ReturnsAsync(DecisionSubmissionResult.Started(ActiveBatch));

        var ok = (await CreateController(ajax: true).Submit(Snapshot)).Should().BeOfType<OkObjectResult>().Subject;

        var payload = JsonSerializer.SerializeToElement(ok.Value);
        payload.GetProperty("submitted").GetBoolean().Should().BeTrue();
        var startedAt = payload.GetProperty("startedAt").GetDateTimeOffset();
        startedAt.EqualsExact(StartedAt).Should().BeTrue();
        _submission.Verify(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" }))), Times.Once);
    }

    [TestMethod]
    public async Task Submit_Redirects_On_Success_For_Non_Ajax_Requests()
    {
        _submission.Setup(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" })))).ReturnsAsync(DecisionSubmissionResult.Started(ActiveBatch));

        var redirect = (await CreateController().Submit(Snapshot)).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(DecisionsController.Index));
        _submission.Verify(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" }))), Times.Once);
    }

    [DataTestMethod]
    [DataRow(true, StatusCodes.Status409Conflict)]
    [DataRow(false, StatusCodes.Status400BadRequest)]
    public async Task Submit_Returns_The_Reason_For_Rejected_Ajax_Requests(bool hasActiveBatch, int expectedStatus)
    {
        var rejection = hasActiveBatch
            ? DecisionSubmissionResult.AlreadyInProgress(ActiveBatch)
            : DecisionSubmissionResult.NoDecisions();
        _submission.Setup(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" })))).ReturnsAsync(rejection);

        var response = (await CreateController(ajax: true).Submit(Snapshot)).Should().BeOfType<ObjectResult>().Subject;

        response.StatusCode.Should().Be(expectedStatus);
        var payload = JsonSerializer.SerializeToElement(response.Value);
        payload.TryGetProperty("submitted", out _).Should().BeFalse();
        payload.GetProperty("error").GetString().Should().Be(rejection.ErrorMessage);
        payload.GetProperty("startedAt").Deserialize<DateTimeOffset?>().Should().Be(rejection.BatchStatus?.StartedAt);
        _submission.Verify(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" }))), Times.Once);
    }

    [TestMethod]
    public async Task Submit_Redirects_With_TempData_When_A_Non_Ajax_Request_Is_Rejected()
    {
        var rejection = DecisionSubmissionResult.NoDecisions();
        _submission.Setup(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" })))).ReturnsAsync(rejection);
        var controller = CreateController();
        var tempDataProvider = new Mock<ITempDataProvider>(MockBehavior.Strict);
        tempDataProvider.Setup(p => p.LoadTempData(controller.HttpContext)).Returns(new Dictionary<string, object>());
        controller.TempData = new TempDataDictionary(controller.HttpContext, tempDataProvider.Object);

        var redirect = (await controller.Submit(Snapshot)).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(DecisionsController.Index));
        controller.TempData.Peek("Error").Should().Be(rejection.ErrorMessage);
        _submission.Verify(s => s.SubmitAsync(UserEmail, It.Is<IReadOnlySet<string>>(v => v.SetEquals(new[] { "10:20:AAAAAAAAAAA=" }))), Times.Once);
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

        return new DecisionsController(_store.Object, _submission.Object, _history.Object)
        {
            ControllerContext = new ControllerContext { HttpContext = httpContext }
        };
    }
}
