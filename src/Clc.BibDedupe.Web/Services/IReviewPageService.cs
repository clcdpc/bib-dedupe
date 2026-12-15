using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public enum FlagResult { Invalid, Unavailable, HasItems, Unverified, Saved }

public interface IReviewPageService
{
    Task<FlagResult> FlagAsync(string userEmail, int left, int right, int bibId, string token);
    Task<ReviewPageResult?> BuildAsync(string userEmail, int? leftBibId, int? rightBibId);
}
