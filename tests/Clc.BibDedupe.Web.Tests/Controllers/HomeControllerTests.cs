using System.Diagnostics;
using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class HomeControllerTests
{
    [TestMethod]
    public void Index_WhenNotAuthenticated_AndNoSessionMessage_ReturnsViewWithEmptyModel()
    {
        var controller = CreateController(isAuthenticated: false);

        var result = controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<LandingPageViewModel>().Subject;

        model.Message.Should().BeNull();
        model.CurrentUserName.Should().BeNull();
    }

    [TestMethod]
    public void Index_WhenSessionHasMessage_ReturnsViewWithModelAndMessage()
    {
        var controller = CreateController(isAuthenticated: false);
        controller.HttpContext.Session.SetAuthMessage("Test Message", "TestUser");

        var result = controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<LandingPageViewModel>().Subject;

        model.Message.Should().Be("Test Message");
        model.CurrentUserName.Should().Be("TestUser");
    }

    [TestMethod]
    public void Index_WhenAuthenticated_AndNoSessionMessage_RedirectsToPairs()
    {
        var controller = CreateController(isAuthenticated: true);

        var result = controller.Index();

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");
        redirectResult.ControllerName.Should().Be("Pairs");
    }

    [TestMethod]
    public void Index_WhenAuthenticated_AndSessionHasMessage_ReturnsView()
    {
        var controller = CreateController(isAuthenticated: true);
        controller.HttpContext.Session.SetAuthMessage("Auth Error Message");

        var result = controller.Index();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<LandingPageViewModel>().Subject;

        model.Message.Should().Be("Auth Error Message");
        model.CurrentUserName.Should().BeNull();
    }

    [TestMethod]
    public void Privacy_ReturnsViewResult()
    {
        var controller = CreateController(isAuthenticated: false);

        var result = controller.Privacy();

        result.Should().BeOfType<ViewResult>();
    }

    [TestMethod]
    public void Error_WithCurrentActivity_ReturnsViewWithErrorViewModel()
    {
        var controller = CreateController(isAuthenticated: false);

        var activity = new Activity("TestActivity");
        activity.Start();

        try
        {
            var result = controller.Error();

            var viewResult = result.Should().BeOfType<ViewResult>().Subject;
            var model = viewResult.Model.Should().BeOfType<ErrorViewModel>().Subject;

            model.RequestId.Should().Be(activity.Id);
            model.ShowRequestId.Should().BeTrue();
        }
        finally
        {
            activity.Stop();
        }
    }

    [TestMethod]
    public void Error_WithTraceIdentifier_ReturnsViewWithErrorViewModel()
    {
        var controller = CreateController(isAuthenticated: false);
        controller.HttpContext.TraceIdentifier = "Test-Trace-Id";

        var result = controller.Error();

        var viewResult = result.Should().BeOfType<ViewResult>().Subject;
        var model = viewResult.Model.Should().BeOfType<ErrorViewModel>().Subject;

        model.RequestId.Should().Be("Test-Trace-Id");
        model.ShowRequestId.Should().BeTrue();
    }

    private static HomeController CreateController(bool isAuthenticated)
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Session = new TestSession();

        if (isAuthenticated)
        {
            var claims = new[] { new Claim(ClaimTypes.Name, "TestUser") };
            var identity = new ClaimsIdentity(claims, "TestAuthType");
            httpContext.User = new ClaimsPrincipal(identity);
        }

        var controller = new HomeController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        return controller;
    }
}
