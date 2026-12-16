using System.Threading.Tasks;
using Clc.BibDedupe.Web;
using Clc.BibDedupe.Web.Extensions;
using Clc.BibDedupe.Web.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Clc.BibDedupe.Web.Controllers;

public class AccountController : Controller
{
    [Authorize(Policy = "AuthorizedUser")]
    [HttpPost]
    [ValidateAntiForgeryToken]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> CheckSignOut(
        [FromServices] IDecisionStore store,
        [FromServices] ILogger<AccountController> logger)
    {
        var email = User.GetEmail();
        if (string.IsNullOrWhiteSpace(email)) return Forbid();

        var pending = await store.TryCountPendingAsync(email, logger);
        if (pending == 0) return await SignOut();
        if (!Request.IsAjaxRequest()) return View(pending);
        return pending is null ? Ok(new { unavailable = true }) : Ok(new { count = pending });
    }

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SignOut()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        HttpContext.Session.TakeAuthMessage();

        return Request.IsAjaxRequest() ? Ok(new { signedOut = true }) : RedirectToAction("Index", "Home");
    }

    [AllowAnonymous]
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> SwitchUser()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        HttpContext.Session.TakeAuthMessage();

        var redirectUri = Url.Action("Index", "Pairs") ?? "/";
        var properties = new AuthenticationProperties
        {
            RedirectUri = redirectUri
        };
        properties.Items["prompt"] = "select_account";

        return Challenge(properties, OpenIdConnectDefaults.AuthenticationScheme);
    }
}
