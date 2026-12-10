using Clc.BibDedupe.Web.Models;

namespace Clc.BibDedupe.Web.Services;

public class InMemoryDecisionBatchTracker(IDecisionStore store) : IDecisionBatchTracker
{
    private readonly object gate = new();
    private readonly Dictionary<int, DecisionBatchStatus> batches = new();
    private readonly Dictionary<string, int> activeBatches = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, string> reviewers = new();
    private int nextBatchId;

    public Task<DecisionBatchStatus?> GetCurrentAsync(string userEmail)
    {
        lock (gate)
        {
            return Task.FromResult(activeBatches.TryGetValue(userEmail, out var batchId) ? batches[batchId] : null);
        }
    }

    public Task<DecisionBatchStatus?> GetByBatchIdAsync(int batchId)
    {
        lock (gate)
        {
            return Task.FromResult(batches.GetValueOrDefault(batchId));
        }
    }

    public Task<DecisionProcessingSummary?> GetSuccessfulProcessingAsync(int batchId, string userEmail, Guid claimAttemptId) =>
        Task.FromResult<DecisionProcessingSummary?>(null);

    public async Task<DecisionBatchStatus?> StartAsync(string userEmail, DateTimeOffset startedAt, IReadOnlySet<string> expectedQueue)
    {
        var decisions = await store.GetAllAsync(userEmail);
        lock (gate)
        {
            if (activeBatches.ContainsKey(userEmail))
            {
                throw new ActiveDecisionBatchExistsException(userEmail);
            }

            if (!expectedQueue.SetEquals(decisions.Select(d =>
                    DecisionQueueSnapshot.Entry(d.Pair.LeftBibId, d.Pair.RightBibId, d.QueueVersion!))))
            {
                throw new DecisionQueueChangedException();
            }

            if (expectedQueue.Count == 0)
            {
                return null;
            }

            var batch = new DecisionBatchStatus { BatchId = ++nextBatchId, JobId = string.Empty, StartedAt = startedAt };
            batches.Add(batch.BatchId, batch);
            reviewers.Add(batch.BatchId, userEmail);
            activeBatches.Add(userEmail, batch.BatchId);
            return batch;
        }
    }

    public Task<bool> TryBeginDispatchAsync(int batchId, DateTimeOffset dispatchStartedAt) =>
        Transition(batchId, batch => batch.DispatchStartedAt is null,
            batch => batch with { DispatchStartedAt = dispatchStartedAt });

    public Task<DecisionBatchStatus> SetJobIdAsync(int batchId, string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        lock (gate)
        {
            if (!batches.TryGetValue(batchId, out var batch) || batch.DispatchStartedAt is null ||
                (batch.JobId.Length != 0 && batch.JobId != jobId) || (batch.IsTerminal && batch.ExecutionStartedAt is null))
            {
                throw new InvalidOperationException($"Unable to attach Hangfire job {jobId} to batch {batchId}.");
            }

            var updated = batch with { JobId = jobId };
            batches[batchId] = updated;
            return Task.FromResult(updated);
        }
    }

    public Task<bool> CancelUnclaimedAsync(int batchId, string failureMessage) =>
        Transition(batchId, batch => batch.ExecutionStartedAt is null,
            batch => batch with { FailedAt = DateTimeOffset.Now, FailureMessage = failureMessage });

    public Task<bool> TryClaimAsync(int batchId, string userEmail, Guid claimAttemptId, DateTimeOffset executionStartedAt) =>
        Transition(batchId, batch => batch.DispatchStartedAt is not null && batch.ExecutionStartedAt is null &&
            StringComparer.OrdinalIgnoreCase.Equals(reviewers[batchId], userEmail),
            batch => batch with { ExecutionStartedAt = executionStartedAt, ExecutionClaimAttemptId = claimAttemptId });

    public Task<bool> CompleteAsync(int batchId, DateTimeOffset completedAt) =>
        Transition(batchId, batch => batch.ExecutionStartedAt is not null,
            batch => batch with { CompletedAt = completedAt, ProcessingFinishedAt = completedAt });

    public Task<bool> FailAsync(int batchId, DateTimeOffset failedAt, string errorMessage) =>
        Transition(batchId, batch => batch.ExecutionStartedAt is not null,
            batch => batch with { FailedAt = failedAt, ProcessingFinishedAt = failedAt, FailureMessage = errorMessage });

    public Task<bool> TryRecordRecoveryDiagnosticAsync(int batchId, Guid claimAttemptId, string diagnostic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnostic);
        return Transition(batchId, batch => batch.ExecutionClaimAttemptId == claimAttemptId && string.IsNullOrWhiteSpace(batch.FailureMessage),
            batch => batch with { FailureMessage = DecisionBatchStatus.LimitFailureMessage(diagnostic) });
    }

    private Task<bool> Transition(int batchId, Predicate<DecisionBatchStatus> eligible,
        Func<DecisionBatchStatus, DecisionBatchStatus> update)
    {
        lock (gate)
        {
            if (!batches.TryGetValue(batchId, out var batch) || batch.IsTerminal || !eligible(batch))
            {
                return Task.FromResult(false);
            }

            var updated = update(batch);
            batches[batchId] = updated;
            if (updated.IsTerminal)
            {
                activeBatches.Remove(reviewers[batchId]);
            }

            return Task.FromResult(true);
        }
    }
}
