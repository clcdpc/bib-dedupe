using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public sealed class DisabledDecisionBatchHistoryService : IDecisionBatchHistoryService
{
    public Task<IReadOnlyList<DecisionBatchHistory>> GetHistoryAsync(string userEmail) =>
        Task.FromResult<IReadOnlyList<DecisionBatchHistory>>(Array.Empty<DecisionBatchHistory>());
}
