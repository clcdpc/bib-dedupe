using System.Diagnostics;
using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class HomeControllerTests
{
    private HomeController CreateController(bool isAuthenticated = false)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Session = new TestSession();

        if (isAuthenticated)
        {
            var claims = new[] { new Claim(ClaimTypes.Name, "TestUser") };
            var identity = new ClaimsIdentity(claims, "TestAuthType");
            var principal = new ClaimsPrincipal(identity);
            httpContext.User = principal;
        }

        return new HomeController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };
    }

    [TestMethod]
    public void Index_WhenNotAuthenticated_ReturnsViewWithLandingPageViewModel()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: false);
        controller.HttpContext.Session.SetAuthMessage("Test Message", "TestUserName");

        // Act
        var result = controller.Index();

        // Assert
        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<LandingPageViewModel>().Subject;

        model.Message.Should().Be("Test Message");
        model.CurrentUserName.Should().Be("TestUserName");
    }

    [TestMethod]
    public void Index_WhenAuthenticatedAndMessageIsEmpty_RedirectsToPairsIndex()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: true);

        // Act
        var result = controller.Index();

        // Assert
        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");
        redirectResult.ControllerName.Should().Be("Pairs");
    }

    [TestMethod]
    public void Index_WhenAuthenticatedAndMessageIsNotEmpty_ReturnsViewWithLandingPageViewModel()
    {
        // Arrange
        var controller = CreateController(isAuthenticated: true);
        controller.HttpContext.Session.SetAuthMessage("Test Message", "TestUserName");

        // Act
        var result = controller.Index();

        // Assert
        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<LandingPageViewModel>().Subject;

        model.Message.Should().Be("Test Message");
        model.CurrentUserName.Should().Be("TestUserName");
    }

    [TestMethod]
    public void Privacy_ReturnsViewResult()
    {
        // Arrange
        var controller = CreateController();

        // Act
        var result = controller.Privacy();

        // Assert
        result.Should().BeOfType<ViewResult>();
    }

    [TestMethod]
    public void Error_ReturnsViewWithErrorViewModel()
    {
        // Arrange
        var controller = CreateController();
        controller.HttpContext.TraceIdentifier = "test-trace-id";

        // Ensure Activity.Current is null for consistent test behavior
        var previousActivity = Activity.Current;
        Activity.Current = null;

        try
        {
            // Act
            var result = controller.Error();

            // Assert
            var viewResult = result.Should().BeOfType<ViewResult>().Subject;
            var model = viewResult.Model.Should().BeOfType<ErrorViewModel>().Subject;

            model.RequestId.Should().Be("test-trace-id");
            model.ShowRequestId.Should().BeTrue();
        }
        finally
        {
            Activity.Current = previousActivity;
        }
    }
}
