using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public interface IDecisionStore
{
    Task AddAsync(string userId, PairDecision decision);
    Task<bool> TryAddAsync(string userId, PairDecision decision);
    Task<PairDecision?> GetAsync(string userId, int leftBibId, int rightBibId);
    Task<IEnumerable<PairDecision>> GetAllAsync(string userId);
    Task<bool> RemoveAsync(string userId, int leftBibId, int rightBibId, byte[] expectedVersion);
    Task<bool> UpdateAsync(string userId, PairDecision decision, byte[] expectedVersion);
    Task<int> CountAsync(string userId);
}
