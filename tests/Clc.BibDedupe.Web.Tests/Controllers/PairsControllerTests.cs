using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Data;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class PairsControllerTests
{
    private const string UserEmail = "user@example.com";
    private readonly Mock<IBibDupePairRepository> _repository = new(MockBehavior.Strict);
    private readonly SessionPairFilterStore _filters = new(TestHttpContextAccessor.WithSession(new TestSession()));
    private readonly PairsPageResult _page = new()
    {
        Items = [new BibDupePair { LeftBibId = 1, RightBibId = 2 }],
        TotalCount = 21,
        TomOptions = [new TomOption(1, "Book")],
        MatchTypeOptions = ["Title"]
    };

    public PairsControllerTests()
    {
        _repository.Setup(r => r.GetPagedAsync(It.IsAny<int>(), 20, UserEmail,
            It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool?>(), true)).ReturnsAsync(_page);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task Index_Uses_Default_Pagination_And_Filters(bool hasResults)
    {
        var page = hasResults ? _page : new PairsPageResult { Items = [] };
        _repository.Setup(r => r.GetPagedAsync(1, 20, UserEmail, null, null, null, true)).ReturnsAsync(page);

        var result = await CreateController().Index();

        var model = await VerifyPageAsync(result, 1, null, null, null);
        model.Items.Should().Equal(page.Items);
        model.TotalCount.Should().Be(page.TotalCount);
        model.TomOptions.Should().Equal(page.TomOptions);
        model.MatchTypeOptions.Should().Equal(page.MatchTypeOptions);
    }

    [TestMethod]
    public async Task Index_Clears_Stored_Filters_And_Redirects()
    {
        await SeedFiltersAsync();

        var redirect = (await CreateController("?clearFilters=true").Index(clearFilters: true))
            .Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ActionName.Should().Be(nameof(PairsController.Index));
        (await _filters.GetAsync(UserEmail)).Should().BeNull();
        _repository.VerifyNoOtherCalls();
    }

    [DataTestMethod]
    [DataRow("", 1)]
    [DataRow("?page=2", 2)]
    public async Task Index_Keeps_Stored_Filters_Without_Filter_Parameters(string query, int page)
    {
        await SeedFiltersAsync();

        var result = await CreateController(query).Index(page: page);

        await VerifyPageAsync(result, page, 1, "Title", false);
    }

    [TestMethod]
    public async Task Index_Query_Parameters_Override_Stored_Filters()
    {
        await SeedFiltersAsync();

        var result = await CreateController("?tom=5&matchType=+ISBN+&hasHolds=true")
            .Index(tom: 5, matchType: " ISBN ", hasHolds: "true");

        await VerifyPageAsync(result, 1, 5, "ISBN", true);
    }

    [DataTestMethod]
    [DataRow("?tom=&matchType=&hasHolds=", null, "", "")]
    [DataRow("?tom=-1&matchType=+&hasHolds=invalid", -1, " ", "invalid")]
    [DataRow("?tom=invalid&matchType=&hasHolds=", null, null, null)]
    public async Task Index_Empty_Or_Invalid_Query_Filters_Clear_Stored_Values(
        string query, int? tom, string? matchType, string? hasHolds)
    {
        await SeedFiltersAsync();

        var result = await CreateController(query).Index(tom: tom, matchType: matchType, hasHolds: hasHolds);

        await VerifyPageAsync(result, 1, null, null, null);
    }

    [DataTestMethod]
    [DataRow("true", true)]
    [DataRow("false", false)]
    [DataRow("TrUe", true)]
    [DataRow("FaLsE", false)]
    public async Task Index_Applies_HasHolds_Without_Other_Filters(string value, bool expectedHasHolds)
    {
        var result = await CreateController($"?hasHolds={value}").Index(hasHolds: value);

        await VerifyPageAsync(result, 1, null, null, expectedHasHolds);
    }

    [DataTestMethod]
    [DataRow("true", true)]
    [DataRow("false", false)]
    [DataRow("TrUe", true)]
    [DataRow("FaLsE", false)]
    [DataRow("invalid", null)]
    [DataRow("", null)]
    [DataRow(null, null)]
    public async Task Index_Parses_HasHolds_Without_Changing_Other_Filters(string? value, bool? expectedHasHolds)
    {
        await SeedFiltersAsync(hasHolds: expectedHasHolds is false);

        var result = await CreateController($"?hasHolds={value}").Index(hasHolds: value);

        await VerifyPageAsync(result, 1, 1, "Title", expectedHasHolds);
    }

    private Task SeedFiltersAsync(bool hasHolds = false) => _filters.SetAsync(UserEmail,
        new PairFilterOptions { TomId = 1, MatchType = "Title", HasHolds = hasHolds });

    private PairsController CreateController(string query = "") => new(_repository.Object, _filters)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Email, UserEmail)], "test")),
                Request = { QueryString = new QueryString(query) }
            }
        }
    };

    private async Task<PairsListViewModel> VerifyPageAsync(
        IActionResult result, int page, int? tom, string? matchType, bool? hasHolds)
    {
        var view = result.Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<PairsListViewModel>().Subject;
        model.Page.Should().Be(page);
        model.PageSize.Should().Be(20);
        (model.SelectedTomId, model.SelectedMatchType, model.SelectedHasHolds).Should().Be((tom, matchType, hasHolds));
        var stored = await _filters.GetAsync(UserEmail);
        (stored?.TomId, stored?.MatchType, stored?.HasHolds).Should().Be((tom, matchType, hasHolds));
        _repository.Verify(r => r.GetPagedAsync(page, 20, UserEmail, tom, matchType, hasHolds, true), Times.Once);
        _repository.VerifyNoOtherCalls();
        return model;
    }
}
