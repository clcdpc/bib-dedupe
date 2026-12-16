using Clc.BibDedupe.Web.Controllers;
using Clc.BibDedupe.Web.Extensions;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Clc.BibDedupe.Web.Authorization;

public static class PendingCountChallenge
{
    // After authentication, avoid starting an interactive OIDC challenge from a background refresh.
    public static Task HandleAsync(HttpContext context, RequestDelegate next)
    {
        if (context.User.Identity?.IsAuthenticated != true && context.Request.IsAjaxRequest() &&
            context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>() is
            { ControllerName: "Decisions", ActionName: nameof(DecisionsController.PendingCount) })
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        }

        return next(context);
    }
}
