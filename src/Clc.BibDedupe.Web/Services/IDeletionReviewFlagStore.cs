using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public interface IDeletionReviewFlagStore
{
    Task<IReadOnlyList<DeletionReviewFlag>> GetAllAsync(string email);
    Task<IReadOnlySet<int>> GetFlaggedIdsAsync(string email, int left, int right);
    Task SaveAsync(string email, int bibId, string? title);
    Task<bool> RemoveAsync(string email, int bibId, byte[] version);
}
