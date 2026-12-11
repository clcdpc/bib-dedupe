using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public interface IDecisionBatchTracker
{
    Task<DecisionBatchStatus?> GetCurrentAsync(string userEmail);
    Task<DecisionBatchStatus?> GetByBatchIdAsync(int batchId);
    Task<DecisionProcessingSummary?> GetSuccessfulProcessingAsync(int batchId, string userEmail, Guid claimAttemptId);
    Task<DecisionBatchStatus?> StartAsync(string userEmail, DateTimeOffset startedAt, IReadOnlySet<string> expectedQueue);
    Task<bool> TryBeginDispatchAsync(int batchId, DateTimeOffset dispatchStartedAt);
    Task<DecisionBatchStatus> SetJobIdAsync(int batchId, string jobId);
    Task<bool> CancelUnclaimedAsync(int batchId, string failureMessage);
    Task<bool> TryClaimAsync(int batchId, string userEmail, Guid claimAttemptId, DateTimeOffset executionStartedAt, string? jobId = null);
    Task<bool> CompleteAsync(int batchId, DateTimeOffset completedAt);
    Task<bool> FailAsync(int batchId, DateTimeOffset failedAt, string errorMessage);
    Task<bool> TryRecordRecoveryDiagnosticAsync(int batchId, Guid claimAttemptId, string diagnostic);
}
