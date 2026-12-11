using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public sealed class DisabledDecisionBatchTracker : IDecisionBatchTracker
{
    public Task<DecisionBatchStatus?> GetCurrentAsync(string userEmail) => Task.FromResult<DecisionBatchStatus?>(null);

    public Task<DecisionBatchStatus?> GetByBatchIdAsync(int batchId) => Task.FromResult<DecisionBatchStatus?>(null);

    public Task<DecisionProcessingSummary?> GetSuccessfulProcessingAsync(int batchId, string userEmail, Guid claimAttemptId) =>
        Task.FromResult<DecisionProcessingSummary?>(null);

    public Task<DecisionBatchStatus?> StartAsync(string userEmail, DateTimeOffset startedAt, IReadOnlySet<string> expectedQueue) =>
        Task.FromResult<DecisionBatchStatus?>(null);

    public Task<bool> TryBeginDispatchAsync(int batchId, DateTimeOffset dispatchStartedAt) => Task.FromResult(false);

    public Task<DecisionBatchStatus> SetJobIdAsync(int batchId, string jobId) =>
        Task.FromException<DecisionBatchStatus>(new InvalidOperationException("Decision processing is disabled."));

    public Task<bool> CancelUnclaimedAsync(int batchId, string failureMessage) => Task.FromResult(false);

    public Task<bool> TryClaimAsync(int batchId, string userEmail, Guid claimAttemptId, DateTimeOffset executionStartedAt, string? jobId = null) =>
        Task.FromResult(false);

    public Task<bool> CompleteAsync(int batchId, DateTimeOffset completedAt) => Task.FromResult(false);

    public Task<bool> FailAsync(int batchId, DateTimeOffset failedAt, string errorMessage) => Task.FromResult(false);

    public Task<bool> TryRecordRecoveryDiagnosticAsync(int batchId, Guid claimAttemptId, string diagnostic) => Task.FromResult(false);
}
