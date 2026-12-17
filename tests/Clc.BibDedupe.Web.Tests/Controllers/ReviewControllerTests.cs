using System.Linq;
using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class ReviewControllerTests
{
    private const string UserEmail = "user@example.com";

    [TestMethod]
    public async Task Index_Assigns_And_Stores_Current_Pair_On_Successful_Load()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var decisionStoreMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var currentPairStoreMock = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        var pairAssignmentStoreMock = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        var reviewPageServiceMock = new Mock<IReviewPageService>(MockBehavior.Strict);
        var navigationServiceMock = new Mock<IPostDecisionNavigationService>(MockBehavior.Strict);

        reviewPageServiceMock
            .Setup(s => s.BuildAsync(UserEmail, null, null))
            .ReturnsAsync(new ReviewPageResult
            {
                LeftBibId = 10,
                RightBibId = 20,
                Model = new IndexViewModel { LeftBibId = 10, RightBibId = 20 }
            });

        currentPairStoreMock
            .Setup(s => s.SetAsync(UserEmail, It.Is<CurrentPair>(p => p.LeftBibId == 10 && p.RightBibId == 20)))
            .Returns(Task.CompletedTask);
        pairAssignmentStoreMock.Setup(s => s.AssignAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);

        var controller = CreateController(
            repositoryMock,
            decisionStoreMock,
            currentPairStoreMock,
            pairAssignmentStoreMock,
            reviewPageServiceMock,
            navigationServiceMock);

        var result = await controller.Index(null, null);

        result.Should().BeOfType<ViewResult>();

        reviewPageServiceMock.VerifyAll();
        currentPairStoreMock.VerifyAll();
        pairAssignmentStoreMock.VerifyAll();
        navigationServiceMock.VerifyNoOtherCalls();
        repositoryMock.VerifyNoOtherCalls();
        decisionStoreMock.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Resolve_InvalidAction_ReturnsBadRequest()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var decisionStoreMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var currentPairStoreMock = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        var pairAssignmentStoreMock = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        var reviewPageServiceMock = new Mock<IReviewPageService>(MockBehavior.Strict);
        var navigationServiceMock = new Mock<IPostDecisionNavigationService>(MockBehavior.Strict);

        var controller = CreateController(
            repositoryMock,
            decisionStoreMock,
            currentPairStoreMock,
            pairAssignmentStoreMock,
            reviewPageServiceMock,
            navigationServiceMock);

        var result = await controller.Resolve("InvalidAction", 10, 20, false);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        ToDictionary(badRequest.Value!)["error"].Should().Be("Refresh the review page and try again.");
    }

    [TestMethod]
    public async Task Resolve_InvalidActionInteger_ReturnsBadRequest()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var decisionStoreMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var currentPairStoreMock = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        var pairAssignmentStoreMock = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        var reviewPageServiceMock = new Mock<IReviewPageService>(MockBehavior.Strict);
        var navigationServiceMock = new Mock<IPostDecisionNavigationService>(MockBehavior.Strict);

        var controller = CreateController(
            repositoryMock,
            decisionStoreMock,
            currentPairStoreMock,
            pairAssignmentStoreMock,
            reviewPageServiceMock,
            navigationServiceMock);

        var result = await controller.Resolve("999", 10, 20, false);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        ToDictionary(badRequest.Value!)["error"].Should().Be("Refresh the review page and try again.");
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Resolve_Requires_A_Valid_Review_Mode(bool malformed)
    {
        var controller = CreateController(
            new Mock<IBibDupePairRepository>(MockBehavior.Strict),
            new Mock<IDecisionStore>(MockBehavior.Strict),
            new Mock<ICurrentPairStore>(MockBehavior.Strict),
            new Mock<IPairAssignmentStore>(MockBehavior.Strict),
            new Mock<IReviewPageService>(MockBehavior.Strict),
            new Mock<IPostDecisionNavigationService>(MockBehavior.Strict));
        if (malformed)
        {
            controller.ModelState.AddModelError("isReReview", "The value is invalid.");
        }

        var result = await controller.Resolve("KeepLeft", 10, 20, malformed ? false : null);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        ToDictionary(badRequest.Value!)["error"].Should().Be("Refresh the review page and try again.");
    }

    [DataTestMethod]
    [DataRow(null)]
    [DataRow("invalid!")]
    [DataRow("eA==")]
    public async Task Resolve_ReReview_Requires_A_Valid_Version_And_Cleans_Up(string? version)
    {
        var currentPair = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        currentPair.Setup(s => s.ClearAsync(UserEmail)).Returns(Task.CompletedTask);
        var assignments = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        assignments.Setup(s => s.ReleaseAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);
        var controller = CreateController(
            new Mock<IBibDupePairRepository>(MockBehavior.Strict),
            new Mock<IDecisionStore>(MockBehavior.Strict),
            currentPair,
            assignments,
            new Mock<IReviewPageService>(MockBehavior.Strict),
            new Mock<IPostDecisionNavigationService>(MockBehavior.Strict));

        var result = await controller.Resolve("KeepLeft", 10, 20, true, version);

        var badRequest = result.Should().BeOfType<BadRequestObjectResult>().Subject;
        ToDictionary(badRequest.Value!)["error"].Should().Be("Refresh the review page and try again.");
        currentPair.VerifyAll();
        assignments.VerifyAll();
    }

    [TestMethod]
    public async Task Resolve_Returns_Payload_And_Releases_Pair_For_Normal_Review()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var decisionStoreMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var currentPairStoreMock = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        var pairAssignmentStoreMock = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        var reviewPageServiceMock = new Mock<IReviewPageService>(MockBehavior.Strict);
        var navigationServiceMock = new Mock<IPostDecisionNavigationService>(MockBehavior.Strict);

        repositoryMock
            .Setup(r => r.GetByBibIdsAsync(10, 20, UserEmail, true))
            .ReturnsAsync(new BibDupePair { LeftBibId = 10, RightBibId = 20 });
        decisionStoreMock.Setup(s => s.TryAddAsync(UserEmail, It.IsAny<PairDecision>())).ReturnsAsync(true);
        pairAssignmentStoreMock.Setup(s => s.ReleaseAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);
        currentPairStoreMock.Setup(s => s.ClearAsync(UserEmail)).Returns(Task.CompletedTask);

        navigationServiceMock
            .Setup(s => s.GetNavigationAsync(
                UserEmail,
                false,
                It.Is<(int leftBibId, int rightBibId)>(pair => pair.leftBibId == 10 && pair.rightBibId == 20),
                It.IsAny<Func<int, int, string?>>(),
                It.IsAny<Func<string?>>(),
                It.IsAny<Func<string?>>(),
                It.IsAny<Func<string?>>()))
            .ReturnsAsync(new PostDecisionNavigationResult
            {
                NextPairUrl = "/review/30/40",
                HasNextPair = true,
                ReReview = false
            });

        var controller = CreateController(
            repositoryMock,
            decisionStoreMock,
            currentPairStoreMock,
            pairAssignmentStoreMock,
            reviewPageServiceMock,
            navigationServiceMock);

        var result = await controller.Resolve("KeepLeft", 10, 20, false);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ToDictionary(ok.Value!);

        payload["saved"].Should().Be(true);
        payload["leftBibId"].Should().Be(10);
        payload["rightBibId"].Should().Be(20);
        payload["action"].Should().Be("KeepLeft");
        payload["nextPairUrl"].Should().Be("/review/30/40");
        payload["hasNextPair"].Should().Be(true);
        payload["reReview"].Should().Be(false);

        pairAssignmentStoreMock.VerifyAll();
        currentPairStoreMock.VerifyAll();
        repositoryMock.VerifyAll();
        decisionStoreMock.VerifyAll();
        navigationServiceMock.VerifyAll();
        reviewPageServiceMock.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Resolve_ReReview_Path_Navigates_To_Decisions_Index()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var decisionStoreMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var currentPairStoreMock = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        var pairAssignmentStoreMock = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        var reviewPageServiceMock = new Mock<IReviewPageService>(MockBehavior.Strict);
        var navigationServiceMock = new Mock<IPostDecisionNavigationService>(MockBehavior.Strict);

        var version = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        decisionStoreMock.Setup(s => s.UpdateAsync(UserEmail,
                It.Is<PairDecision>(d => d.Action == BibDupePairAction.KeepLeft && d.Pair.LeftBibId == 10 && d.Pair.RightBibId == 20),
                It.Is<byte[]>(posted => posted.SequenceEqual(version))))
            .ReturnsAsync(true);

        pairAssignmentStoreMock.Setup(s => s.ReleaseAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);
        currentPairStoreMock.Setup(s => s.ClearAsync(UserEmail)).Returns(Task.CompletedTask);

        navigationServiceMock
            .Setup(s => s.GetNavigationAsync(
                UserEmail,
                true,
                It.Is<(int leftBibId, int rightBibId)>(pair => pair.leftBibId == 10 && pair.rightBibId == 20),
                It.IsAny<Func<int, int, string?>>(),
                It.IsAny<Func<string?>>(),
                It.IsAny<Func<string?>>(),
                It.IsAny<Func<string?>>()))
            .ReturnsAsync(new PostDecisionNavigationResult
            {
                NextPairUrl = "/decisions",
                HasNextPair = false,
                ReReview = true
            });

        var controller = CreateController(
            repositoryMock,
            decisionStoreMock,
            currentPairStoreMock,
            pairAssignmentStoreMock,
            reviewPageServiceMock,
            navigationServiceMock);

        var result = await controller.Resolve("KeepLeft", 10, 20, true, Convert.ToBase64String(version));

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        var payload = ToDictionary(ok.Value!);
        payload["saved"].Should().Be(true);
        payload["leftBibId"].Should().Be(10);
        payload["rightBibId"].Should().Be(20);
        payload["action"].Should().Be("KeepLeft");
        payload["nextPairUrl"].Should().Be("/decisions");
        payload["hasNextPair"].Should().Be(false);
        payload["reReview"].Should().Be(true);

        pairAssignmentStoreMock.VerifyAll();
        currentPairStoreMock.VerifyAll();
        decisionStoreMock.VerifyAll();
        navigationServiceMock.VerifyAll();
        repositoryMock.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow(false, "conflict")]
    [DataRow(true, "A submission is already in progress.")]
    public async Task Resolve_Conflict_Still_Releases_And_Clears_Current_Pair(bool activeBatch, string expectedMessage)
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var decisionStoreMock = new Mock<IDecisionStore>(MockBehavior.Strict);
        var currentPairStoreMock = new Mock<ICurrentPairStore>(MockBehavior.Strict);
        var pairAssignmentStoreMock = new Mock<IPairAssignmentStore>(MockBehavior.Strict);
        var reviewPageServiceMock = new Mock<IReviewPageService>(MockBehavior.Strict);
        var navigationServiceMock = new Mock<IPostDecisionNavigationService>(MockBehavior.Strict);

        repositoryMock
            .Setup(r => r.GetByBibIdsAsync(10, 20, UserEmail, true))
            .ReturnsAsync(new BibDupePair { LeftBibId = 10, RightBibId = 20 });

        decisionStoreMock
            .Setup(s => s.TryAddAsync(UserEmail, It.IsAny<PairDecision>()))
            .ThrowsAsync(activeBatch
                ? new ActiveDecisionBatchExistsException(UserEmail)
                : new DecisionConflictException(10, "conflict"));

        pairAssignmentStoreMock.Setup(s => s.ReleaseAsync(UserEmail, 10, 20)).Returns(Task.CompletedTask);
        currentPairStoreMock.Setup(s => s.ClearAsync(UserEmail)).Returns(Task.CompletedTask);

        var controller = CreateController(
            repositoryMock,
            decisionStoreMock,
            currentPairStoreMock,
            pairAssignmentStoreMock,
            reviewPageServiceMock,
            navigationServiceMock);

        var result = await controller.Resolve("KeepLeft", 10, 20, false);

        var conflict = result.Should().BeOfType<ConflictObjectResult>().Subject;
        conflict.StatusCode.Should().Be(StatusCodes.Status409Conflict);

        var payload = ToDictionary(conflict.Value!);
        payload["error"].Should().Be(expectedMessage);

        pairAssignmentStoreMock.Verify(s => s.ReleaseAsync(UserEmail, 10, 20), Times.Once);
        currentPairStoreMock.Verify(s => s.ClearAsync(UserEmail), Times.Once);
        navigationServiceMock.VerifyNoOtherCalls();
    }

    private static ReviewController CreateController(
        Mock<IBibDupePairRepository> repositoryMock,
        Mock<IDecisionStore> decisionStoreMock,
        Mock<ICurrentPairStore> currentPairStoreMock,
        Mock<IPairAssignmentStore> pairAssignmentStoreMock,
        Mock<IReviewPageService> reviewPageServiceMock,
        Mock<IPostDecisionNavigationService> navigationServiceMock)
    {
        var controller = new ReviewController(
            repositoryMock.Object,
            decisionStoreMock.Object,
            currentPairStoreMock.Object,
            pairAssignmentStoreMock.Object,
            reviewPageServiceMock.Object,
            navigationServiceMock.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(
                        new[] { new Claim(ClaimTypes.Email, UserEmail) },
                        authenticationType: "test"))
                }
            }
        };

        return controller;
    }

    private static Dictionary<string, object?> ToDictionary(object value)
    {
        return value.GetType()
            .GetProperties()
            .ToDictionary(p => p.Name, p => p.GetValue(value));
    }
}
