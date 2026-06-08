using System.Security.Claims;
using System.Threading.Tasks;
using Clc.BibDedupe.Web.Controllers;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Clc.BibDedupe.Web.Tests.Controllers;

[TestClass]
public class AccountControllerTests
{
    private static AccountController CreateController(Mock<IAuthenticationService> authServiceMock, Mock<ISession> sessionMock, Mock<IUrlHelper>? urlHelperMock = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton(authServiceMock.Object);

        var urlHelperFactoryMock = new Mock<IUrlHelperFactory>();
        if (urlHelperMock != null)
        {
            urlHelperFactoryMock.Setup(f => f.GetUrlHelper(It.IsAny<ActionContext>())).Returns(urlHelperMock.Object);
        }
        else
        {
            var defaultUrlHelperMock = new Mock<IUrlHelper>();
            urlHelperFactoryMock.Setup(f => f.GetUrlHelper(It.IsAny<ActionContext>())).Returns(defaultUrlHelperMock.Object);
        }
        services.AddSingleton(urlHelperFactoryMock.Object);

        var serviceProvider = services.BuildServiceProvider();

        byte[]? outValue = null;
        sessionMock.Setup(s => s.TryGetValue(It.IsAny<string>(), out outValue)).Returns(false);

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceProvider,
            Session = sessionMock.Object
        };

        var controller = new AccountController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        if (urlHelperMock != null)
        {
            controller.Url = urlHelperMock.Object;
        }

        return controller;
    }

    [TestMethod]
    public async Task SignOut_Calls_SignOutAsync_And_Redirects()
    {
        var authServiceMock = new Mock<IAuthenticationService>();
        authServiceMock
            .Setup(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, null))
            .Returns(Task.CompletedTask);

        var sessionMock = new Mock<ISession>();

        var controller = CreateController(authServiceMock, sessionMock);

        var result = await controller.SignOut();

        result.Should().BeOfType<RedirectToActionResult>();
        var redirect = (RedirectToActionResult)result;
        redirect.ActionName.Should().Be("Index");
        redirect.ControllerName.Should().Be("Home");

        authServiceMock.Verify(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, null), Times.Once);
        sessionMock.Verify(s => s.Remove("AuthUserName"), Times.Once); // Called inside TakeAuthMessage
    }

    [TestMethod]
    public async Task SwitchUser_Calls_SignOutAsync_And_Challenges()
    {
        var authServiceMock = new Mock<IAuthenticationService>();
        authServiceMock
            .Setup(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, null))
            .Returns(Task.CompletedTask);

        var sessionMock = new Mock<ISession>();

        var urlHelperMock = new Mock<IUrlHelper>();
        urlHelperMock
            .Setup(u => u.Action(It.Is<UrlActionContext>(ctx => ctx.Action == "Index" && ctx.Controller == "Pairs")))
            .Returns("/pairs-url");

        var controller = CreateController(authServiceMock, sessionMock, urlHelperMock);

        var result = await controller.SwitchUser();

        result.Should().BeOfType<ChallengeResult>();
        var challenge = (ChallengeResult)result;
        challenge.AuthenticationSchemes.Should().Contain(OpenIdConnectDefaults.AuthenticationScheme);

        challenge.Properties.Should().NotBeNull();
        challenge.Properties!.RedirectUri.Should().Be("/pairs-url");
        challenge.Properties.Items.Should().ContainKey("prompt").WhoseValue.Should().Be("select_account");

        authServiceMock.Verify(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, null), Times.Once);
        sessionMock.Verify(s => s.Remove("AuthUserName"), Times.Once); // Called inside TakeAuthMessage
    }
}
