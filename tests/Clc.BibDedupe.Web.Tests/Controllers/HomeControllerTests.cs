using System.Diagnostics;
using System.Security.Claims;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class HomeControllerTests
{
    [TestMethod]
    public void Index_Without_Authentication_Or_Message_Shows_Empty_Model()
    {
        var controller = CreateController(isAuthenticated: false);

        var view = controller.Index().Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<LandingPageViewModel>().Subject;
        model.Message.Should().BeNull();
        model.CurrentUserName.Should().BeNull();
    }

    [TestMethod]
    public void Index_With_Authentication_And_No_Message_Redirects_To_Pairs()
    {
        var controller = CreateController(isAuthenticated: true);

        var redirect = controller.Index().Should().BeOfType<RedirectToActionResult>().Subject;
        redirect.ControllerName.Should().Be("Pairs");
        redirect.ActionName.Should().Be(nameof(PairsController.Index));
    }

    [DataTestMethod]
    [DataRow(false, "Test User")]
    [DataRow(true, "Test User")]
    [DataRow(true, null)]
    public void Index_Shows_The_Stored_Authorization_Message_And_User_Once(bool isAuthenticated, string? storedName)
    {
        var controller = CreateController(isAuthenticated);
        controller.HttpContext.Session.SetAuthMessage("Access denied", storedName);

        var view = controller.Index().Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<LandingPageViewModel>().Subject;
        model.Message.Should().Be("Access denied");
        model.CurrentUserName.Should().Be(storedName);
        controller.HttpContext.Session.Keys.Should().BeEmpty();
    }

    [TestMethod]
    public void Privacy_Returns_The_View()
    {
        CreateController(isAuthenticated: false).Privacy().Should().BeOfType<ViewResult>();
    }

    [TestMethod]
    public void Error_Uses_The_Current_Activity_Id()
    {
        var controller = CreateController(isAuthenticated: false);
        controller.HttpContext.TraceIdentifier = "test-trace-id";
        using var activity = new Activity(nameof(Error_Uses_The_Current_Activity_Id)).Start();

        var view = controller.Error().Should().BeOfType<ViewResult>().Subject;
        var model = view.Model.Should().BeOfType<ErrorViewModel>().Subject;
        model.RequestId.Should().Be(activity.Id);
        model.ShowRequestId.Should().BeTrue();
    }

    [TestMethod]
    public void Error_Uses_The_Trace_Id_Without_An_Activity()
    {
        var controller = CreateController(isAuthenticated: false);
        controller.HttpContext.TraceIdentifier = "test-trace-id";
        var previousActivity = Activity.Current;
        Activity.Current = null;

        try
        {
            var view = controller.Error().Should().BeOfType<ViewResult>().Subject;
            var model = view.Model.Should().BeOfType<ErrorViewModel>().Subject;
            model.RequestId.Should().Be("test-trace-id");
            model.ShowRequestId.Should().BeTrue();
        }
        finally
        {
            Activity.Current = previousActivity;
        }
    }

    private static HomeController CreateController(bool isAuthenticated)
    {
        var httpContext = new DefaultHttpContext { Session = new TestSession() };
        if (isAuthenticated)
        {
            httpContext.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "Signed-in User")], "test"));
        }

        return new HomeController { ControllerContext = new ControllerContext { HttpContext = httpContext } };
    }
}
