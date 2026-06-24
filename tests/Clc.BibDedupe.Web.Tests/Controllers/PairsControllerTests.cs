using System.Collections.Generic;
using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Primitives;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class PairsControllerTests
{
    private const string UserEmail = "user@example.com";

    private static PairsController CreateController(
        Mock<IBibDupePairRepository> repositoryMock,
        Mock<IPairFilterStore> pairFilterStoreMock,
        Dictionary<string, StringValues>? queryParams = null)
    {
        var controller = new PairsController(repositoryMock.Object, pairFilterStoreMock.Object);

        var queryCollection = new QueryCollection(queryParams ?? new Dictionary<string, StringValues>());

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.Email, UserEmail) }, "TestAuthType")),
            Request = { Query = queryCollection }
        };

        controller.ControllerContext = new ControllerContext
        {
            HttpContext = httpContext
        };

        return controller;
    }

    [TestMethod]
    public async Task Index_ClearFilters_True_ClearsStore_And_Redirects()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var pairFilterStoreMock = new Mock<IPairFilterStore>(MockBehavior.Strict);

        pairFilterStoreMock
            .Setup(s => s.SetAsync(UserEmail, null))
            .Returns(Task.CompletedTask);

        var controller = CreateController(repositoryMock, pairFilterStoreMock);

        var result = await controller.Index(clearFilters: true);

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");

        pairFilterStoreMock.VerifyAll();
        repositoryMock.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Index_NoQuery_NoStore_UsesDefaults_And_ReturnsView()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var pairFilterStoreMock = new Mock<IPairFilterStore>(MockBehavior.Strict);

        pairFilterStoreMock
            .Setup(s => s.GetAsync(UserEmail))
            .ReturnsAsync((PairFilterOptions?)null);

        pairFilterStoreMock
            .Setup(s => s.SetAsync(UserEmail, It.Is<PairFilterOptions>(o =>
                o.TomId == null && o.MatchType == null && o.HasHolds == null)))
            .Returns(Task.CompletedTask);

        var pagedResult = new PairsPageResult
        {
            Items = new List<BibDupePair>(),
            TotalCount = 0,
            TomOptions = new List<TomOption>(),
            MatchTypeOptions = new List<string>()
        };

        repositoryMock
            .Setup(r => r.GetPagedAsync(1, 20, UserEmail, null, null, null, true))
            .ReturnsAsync(pagedResult);

        var controller = CreateController(repositoryMock, pairFilterStoreMock);

        var result = await controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<PairsListViewModel>().Subject;

        model.Items.Should().BeEmpty();
        model.Page.Should().Be(1);
        model.PageSize.Should().Be(20);
        model.TotalCount.Should().Be(0);
        model.SelectedTomId.Should().BeNull();
        model.SelectedMatchType.Should().BeNull();
        model.SelectedHasHolds.Should().BeNull();

        pairFilterStoreMock.VerifyAll();
        repositoryMock.VerifyAll();
    }

    [TestMethod]
    [DataRow("true", true)]
    [DataRow("false", false)]
    [DataRow("TRUE", true)]
    [DataRow("FALSE", false)]
    [DataRow("INVALID", null)]
    [DataRow("", null)]
    [DataRow(null, null)]
    public async Task Index_HasHolds_Parsing_Logic(string? hasHoldsString, bool? expectedHasHolds)
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var pairFilterStoreMock = new Mock<IPairFilterStore>(MockBehavior.Strict);

        var queryParams = new Dictionary<string, StringValues>
        {
            { "hasHolds", hasHoldsString }
        };

        pairFilterStoreMock
            .Setup(s => s.GetAsync(UserEmail))
            .ReturnsAsync((PairFilterOptions?)null);

        pairFilterStoreMock
            .Setup(s => s.SetAsync(UserEmail, It.Is<PairFilterOptions>(o =>
                o.TomId == null && o.MatchType == null && o.HasHolds == expectedHasHolds)))
            .Returns(Task.CompletedTask);

        var pagedResult = new PairsPageResult();

        repositoryMock
            .Setup(r => r.GetPagedAsync(1, 20, UserEmail, null, null, expectedHasHolds, true))
            .ReturnsAsync(pagedResult);

        var controller = CreateController(repositoryMock, pairFilterStoreMock, queryParams);

        var result = await controller.Index(hasHolds: hasHoldsString);

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<PairsListViewModel>().Subject;

        model.SelectedHasHolds.Should().Be(expectedHasHolds);

        pairFilterStoreMock.VerifyAll();
        repositoryMock.VerifyAll();
    }

    [TestMethod]
    public async Task Index_NoQuery_WithStore_UsesStore_And_ReturnsView()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var pairFilterStoreMock = new Mock<IPairFilterStore>(MockBehavior.Strict);

        var storedFilters = new PairFilterOptions
        {
            TomId = 1,
            MatchType = "Title",
            HasHolds = false
        };

        pairFilterStoreMock
            .Setup(s => s.GetAsync(UserEmail))
            .ReturnsAsync(storedFilters);

        pairFilterStoreMock
            .Setup(s => s.SetAsync(UserEmail, It.Is<PairFilterOptions>(o =>
                o.TomId == 1 && o.MatchType == "Title" && o.HasHolds == false)))
            .Returns(Task.CompletedTask);

        var pagedResult = new PairsPageResult();

        repositoryMock
            .Setup(r => r.GetPagedAsync(1, 20, UserEmail, 1, "Title", false, true))
            .ReturnsAsync(pagedResult);

        var controller = CreateController(repositoryMock, pairFilterStoreMock);

        var result = await controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<PairsListViewModel>().Subject;

        model.SelectedTomId.Should().Be(1);
        model.SelectedMatchType.Should().Be("Title");
        model.SelectedHasHolds.Should().Be(false);

        pairFilterStoreMock.VerifyAll();
        repositoryMock.VerifyAll();
    }

    [TestMethod]
    public async Task Index_WithQuery_OverridesStore_And_ReturnsView()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var pairFilterStoreMock = new Mock<IPairFilterStore>(MockBehavior.Strict);

        var queryParams = new Dictionary<string, StringValues>
        {
            { "tom", "5" },
            { "matchType", "ISBN" },
            { "hasHolds", "true" }
        };

        var storedFilters = new PairFilterOptions
        {
            TomId = 1,
            MatchType = "Title",
            HasHolds = false
        };

        pairFilterStoreMock
            .Setup(s => s.GetAsync(UserEmail))
            .ReturnsAsync(storedFilters);

        pairFilterStoreMock
            .Setup(s => s.SetAsync(UserEmail, It.Is<PairFilterOptions>(o =>
                o.TomId == 5 && o.MatchType == "ISBN" && o.HasHolds == true)))
            .Returns(Task.CompletedTask);

        var pagedResult = new PairsPageResult();

        repositoryMock
            .Setup(r => r.GetPagedAsync(1, 20, UserEmail, 5, "ISBN", true, true))
            .ReturnsAsync(pagedResult);

        var controller = CreateController(repositoryMock, pairFilterStoreMock, queryParams);

        var result = await controller.Index(tom: 5, matchType: "ISBN", hasHolds: "true");

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<PairsListViewModel>().Subject;

        model.SelectedTomId.Should().Be(5);
        model.SelectedMatchType.Should().Be("ISBN");
        model.SelectedHasHolds.Should().Be(true);

        pairFilterStoreMock.VerifyAll();
        repositoryMock.VerifyAll();
    }

    [TestMethod]
    public async Task Index_WithEmptyQuery_ClearsStore_And_ReturnsView()
    {
        var repositoryMock = new Mock<IBibDupePairRepository>(MockBehavior.Strict);
        var pairFilterStoreMock = new Mock<IPairFilterStore>(MockBehavior.Strict);

        var queryParams = new Dictionary<string, StringValues>
        {
            { "tom", "-1" },
            { "matchType", " " },
            { "hasHolds", "invalid" }
        };

        var storedFilters = new PairFilterOptions
        {
            TomId = 1,
            MatchType = "Title",
            HasHolds = true
        };

        pairFilterStoreMock
            .Setup(s => s.GetAsync(UserEmail))
            .ReturnsAsync(storedFilters);

        pairFilterStoreMock
            .Setup(s => s.SetAsync(UserEmail, It.Is<PairFilterOptions>(o =>
                o.TomId == null && o.MatchType == null && o.HasHolds == null)))
            .Returns(Task.CompletedTask);

        var pagedResult = new PairsPageResult();

        repositoryMock
            .Setup(r => r.GetPagedAsync(1, 20, UserEmail, null, null, null, true))
            .ReturnsAsync(pagedResult);

        var controller = CreateController(repositoryMock, pairFilterStoreMock, queryParams);

        var result = await controller.Index(tom: -1, matchType: " ", hasHolds: "invalid");

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<PairsListViewModel>().Subject;

        model.SelectedTomId.Should().BeNull();
        model.SelectedMatchType.Should().BeNull();
        model.SelectedHasHolds.Should().BeNull();

        pairFilterStoreMock.VerifyAll();
        repositoryMock.VerifyAll();
    }
}