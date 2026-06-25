using System.Threading.Tasks;
using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using FluentAssertions;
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
    [TestMethod]
    public async Task SignOut_SignsOut_TakesAuthMessage_And_Redirects()
    {
        var authServiceMock = new Mock<IAuthenticationService>(MockBehavior.Strict);
        authServiceMock
            .Setup(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, It.IsAny<AuthenticationProperties>()))
            .Returns(Task.CompletedTask);

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IAuthenticationService>(authServiceMock.Object);

        var urlHelperFactoryMock = new Mock<IUrlHelperFactory>();
        urlHelperFactoryMock.Setup(x => x.GetUrlHelper(It.IsAny<ActionContext>())).Returns(new Mock<IUrlHelper>().Object);
        serviceCollection.AddSingleton<IUrlHelperFactory>(urlHelperFactoryMock.Object);

        var testSession = new TestSession();
        testSession.SetAuthMessage("test message");

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceCollection.BuildServiceProvider(),
            Session = testSession
        };

        var controller = new AccountController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        var result = await controller.SignOut();

        var redirectResult = result.Should().BeOfType<RedirectToActionResult>().Subject;
        redirectResult.ActionName.Should().Be("Index");
        redirectResult.ControllerName.Should().Be("Home");

        testSession.TakeAuthMessage().Should().BeNull(); // Verifies it was taken

        authServiceMock.VerifyAll();
    }

    [TestMethod]
    public async Task SwitchUser_SignsOut_TakesAuthMessage_And_Challenges()
    {
        var authServiceMock = new Mock<IAuthenticationService>(MockBehavior.Strict);
        authServiceMock
            .Setup(a => a.SignOutAsync(It.IsAny<HttpContext>(), CookieAuthenticationDefaults.AuthenticationScheme, It.IsAny<AuthenticationProperties>()))
            .Returns(Task.CompletedTask);

        var serviceCollection = new ServiceCollection();
        serviceCollection.AddSingleton<IAuthenticationService>(authServiceMock.Object);

        var urlHelperMock = new Mock<IUrlHelper>(MockBehavior.Strict);
        urlHelperMock.Setup(u => u.Action(It.Is<UrlActionContext>(c => c.Action == "Index" && c.Controller == "Pairs"))).Returns("/Pairs");
        var urlHelperFactoryMock = new Mock<IUrlHelperFactory>(MockBehavior.Strict);
        urlHelperFactoryMock.Setup(x => x.GetUrlHelper(It.IsAny<ActionContext>())).Returns(urlHelperMock.Object);
        serviceCollection.AddSingleton<IUrlHelperFactory>(urlHelperFactoryMock.Object);

        var testSession = new TestSession();
        testSession.SetAuthMessage("test message");

        var httpContext = new DefaultHttpContext
        {
            RequestServices = serviceCollection.BuildServiceProvider(),
            Session = testSession
        };

        var controller = new AccountController
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = httpContext
            }
        };

        var result = await controller.SwitchUser();

        var challengeResult = result.Should().BeOfType<ChallengeResult>().Subject;
        challengeResult.AuthenticationSchemes.Should().Contain(OpenIdConnectDefaults.AuthenticationScheme);
        challengeResult.Properties!.RedirectUri.Should().Be("/Pairs");
        challengeResult.Properties.Items["prompt"].Should().Be("select_account");

        testSession.TakeAuthMessage().Should().BeNull(); // Verifies it was taken
    }
}
