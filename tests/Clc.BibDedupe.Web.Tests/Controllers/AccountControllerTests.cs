using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class AccountControllerTests
{
    private readonly Mock<IAuthenticationService> _authService = new(MockBehavior.Strict);

    [TestMethod]
    public async Task SignOut_Clears_The_Session_Message_And_Redirects_Home()
    {
        using var services = new ServiceCollection().AddSingleton(_authService.Object).BuildServiceProvider();
        var controller = CreateController(services);
        controller.Url = new Mock<IUrlHelper>(MockBehavior.Strict).Object;

        var redirect = (await controller.SignOut()).Should().BeOfType<RedirectToActionResult>().Subject;

        redirect.ControllerName.Should().Be("Home");
        redirect.ActionName.Should().Be(nameof(HomeController.Index));
        VerifySignOut(controller.HttpContext);
    }

    [DataTestMethod]
    [DataRow("/pairs-url", "/pairs-url")]
    [DataRow(null, "/")]
    public async Task SwitchUser_Clears_The_Session_Message_And_Challenges(string? generatedUrl, string expectedRedirect)
    {
        using var services = new ServiceCollection().AddSingleton(_authService.Object).BuildServiceProvider();
        var controller = CreateController(services);
        var urlHelper = new Mock<IUrlHelper>(MockBehavior.Strict);
        urlHelper.Setup(u => u.Action(It.Is<UrlActionContext>(c => c.Action == nameof(PairsController.Index) && c.Controller == "Pairs")))
            .Returns(generatedUrl);
        controller.Url = urlHelper.Object;

        var challenge = (await controller.SwitchUser()).Should().BeOfType<ChallengeResult>().Subject;

        challenge.AuthenticationSchemes.Should().Equal(OpenIdConnectDefaults.AuthenticationScheme);
        challenge.Properties.Should().NotBeNull();
        challenge.Properties!.RedirectUri.Should().Be(expectedRedirect);
        challenge.Properties.Items.Should().ContainKey("prompt").WhoseValue.Should().Be("select_account");
        VerifySignOut(controller.HttpContext);
    }

    private AccountController CreateController(IServiceProvider services)
    {
        var session = new TestSession();
        session.SetAuthMessage("Access denied", "Test User");
        var httpContext = new DefaultHttpContext { RequestServices = services, Session = session };
        _authService.Setup(a => a.SignOutAsync(httpContext, CookieAuthenticationDefaults.AuthenticationScheme, null))
            .Returns(Task.CompletedTask);

        return new AccountController { ControllerContext = new ControllerContext { HttpContext = httpContext } };
    }

    private void VerifySignOut(HttpContext httpContext)
    {
        _authService.Verify(a => a.SignOutAsync(httpContext, CookieAuthenticationDefaults.AuthenticationScheme, null), Times.Once);
        _authService.VerifyNoOtherCalls();
        httpContext.Session.Keys.Should().BeEmpty();
    }
}
