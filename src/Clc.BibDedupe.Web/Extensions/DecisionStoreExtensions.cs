using Clc.BibDedupe.Web.Services;

namespace Clc.BibDedupe.Web.Extensions;

internal static class DecisionStoreExtensions
{
    // A warning lookup must not interrupt page rendering or a committed queue change.
    public static async Task<int?> TryCountPendingAsync(this IDecisionStore store, string email, ILogger? logger)
    {
        try
        {
            return await store.CountPendingAsync(email);
        }
        catch (Exception ex)
        {
            logger?.LogWarning(ex, "Could not verify the pending decision count.");
            return null;
        }
    }
}
