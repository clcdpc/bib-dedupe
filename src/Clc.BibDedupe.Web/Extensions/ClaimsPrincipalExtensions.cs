using System.Security.Claims;

namespace Clc.BibDedupe.Web.Extensions;

public static class ClaimsPrincipalExtensions
{
    public static string GetEmail(this ClaimsPrincipal? principal)
    {
        if (principal is null)
        {
            return string.Empty;
        }

        return principal.FindFirst(ClaimTypes.Email)?.Value
            ?? principal.FindFirst("preferred_username")?.Value
            ?? string.Empty;
    }

    public static string? GetUsername(this ClaimsPrincipal? principal)
    {
        if (principal?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var userName = principal.GetEmail();

        if (string.IsNullOrEmpty(userName))
        {
            userName = principal.FindFirst(ClaimTypes.Upn)?.Value ??
                       principal.FindFirst(ClaimTypes.Name)?.Value ??
                       principal.Identity?.Name;
        }

        return userName;
    }
}
