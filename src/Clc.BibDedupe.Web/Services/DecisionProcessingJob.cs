using Clc.BibDedupe.Web.Models;
using Hangfire;
using Hangfire.Server;
using Hangfire.States;
using Microsoft.Extensions.Logging;

namespace Clc.BibDedupe.Web.Services;

public class DecisionProcessingJob(
    IDecisionProcessingExecutor executor,
    IDecisionBatchTracker tracker,
    IDecisionBatchNotificationService notificationService,
    ILogger<DecisionProcessingJob> logger,
    TimeProvider? timeProvider = null)
{
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    [AutomaticRetry(Attempts = 0)]
    public Task ExecuteAsync(string userEmail)
    {
        logger.LogWarning("Ignoring legacy decision processing job without a batch ID for {UserEmail}", userEmail);
        return Task.CompletedTask;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(int batchId, string userEmail, PerformContext? context = null)
    {
        var jobId = context?.BackgroundJob.Id;
        var claimAttemptId = Guid.NewGuid();
        bool claimed;
        try
        {
            claimed = await tracker.TryClaimAsync(batchId, userEmail, claimAttemptId, DateTimeOffset.Now, jobId);
        }
        catch (Exception ex)
        {
            if (!await HasUnstartedClaimAsync(batchId, userEmail, claimAttemptId, jobId))
            {
                logger.LogError(ex, "Could not confirm execution claim {ClaimAttemptId} for decision batch {BatchId}",
                    claimAttemptId, batchId);
                await TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId, "The execution claim could not be confirmed.", ex);
                throw;
            }

            logger.LogWarning(ex, "Recovered execution claim {ClaimAttemptId} for decision batch {BatchId} from durable state",
                claimAttemptId, batchId);
            claimed = true;
        }

        if (!claimed)
        {
            if (context is not null)
            {
                await CheckRejectedClaimOutcomeAsync(batchId, context);
            }
            return;
        }

        DecisionProcessingSummary summary;
        try
        {
            summary = await executor.ExecuteAsync(batchId, userEmail);
        }
        catch (Exception ex)
        {
            var recoveredSummary = await ReadSuccessfulProcessingAsync(batchId, userEmail, claimAttemptId);
            if (recoveredSummary is null)
            {
                await RecordProcessingFailureAsync(batchId, userEmail, claimAttemptId, ex);
                throw;
            }

            summary = recoveredSummary;
            logger.LogWarning(ex, "Recovered processing outcome for decision batch {BatchId} and claim {ClaimAttemptId} from durable state",
                batchId, claimAttemptId);
        }

        var completedAt = _timeProvider.GetLocalNow();
        try
        {
            if (!await tracker.CompleteAsync(batchId, completedAt))
            {
                throw new InvalidOperationException($"Completion status could not be confirmed for decision batch {batchId}.");
            }
        }
        catch (Exception ex)
        {
            var persisted = await ReadClaimedBatchAsync(batchId, claimAttemptId, "completion");
            if (persisted is not { CompletedAt: { } persistedCompletedAt, FailedAt: null })
            {
                logger.LogError(ex, "Failed to record completion for decision batch {BatchId}", batchId);
                await TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId,
                    "Processing finished, but the final status could not be confirmed.", ex);
                throw;
            }

            completedAt = ReconcileTimestamp(completedAt, persistedCompletedAt);
            logger.LogWarning(ex, "Recovered completion for decision batch {BatchId} and claim {ClaimAttemptId} from durable state",
                batchId, claimAttemptId);
        }

        await TryNotifyCompletedAsync(userEmail, summary, completedAt);
    }

    private async Task CheckRejectedClaimOutcomeAsync(int batchId, PerformContext context)
    {
        var jobId = context.BackgroundJob.Id;
        DecisionBatchStatus? batch;
        try
        {
            batch = await tracker.GetByBatchIdAsync(batchId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not confirm the outcome of Hangfire job {JobId} for decision batch {BatchId}", jobId, batchId);
            throw;
        }

        if (batch is not { ExecutionStartedAt: not null, CompletedAt: null } || batch.BatchId != batchId ||
            string.IsNullOrWhiteSpace(batch.JobId) || !string.Equals(batch.JobId, jobId, StringComparison.Ordinal))
        {
            return;
        }

        if (batch.FailedAt is not null)
        {
            throw new InvalidOperationException($"Decision batch {batchId} has a recorded processing failure. See Batch History for details.");
        }

        if (!string.IsNullOrWhiteSpace(batch.FailureMessage))
        {
            throw new InvalidOperationException($"Decision batch {batchId} is awaiting recovery. See Batch History for the saved diagnostic.");
        }

        bool earlierAttemptNeedsRecovery;
        try
        {
            // Hangfire writes the current Processing state before invoking the worker.
            var history = context.Storage?.GetMonitoringApi()?.JobDetails(jobId)?.History;
            if (history is not { Count: > 0 })
            {
                throw new InvalidOperationException($"The state history of Hangfire job {jobId} is unavailable.");
            }

            earlierAttemptNeedsRecovery = history.Any(state => state.StateName == FailedState.StateName) ||
                history.Count(state => state.StateName == ProcessingState.StateName) > 1;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not confirm the state history of Hangfire job {JobId} for decision batch {BatchId}", jobId, batchId);
            throw;
        }

        if (earlierAttemptNeedsRecovery)
        {
            throw new InvalidOperationException($"Decision batch {batchId} is awaiting recovery after a failed or interrupted Hangfire attempt. See Batch History for its current status.");
        }
    }

    private async Task<bool> HasUnstartedClaimAsync(int batchId, string userEmail, Guid claimAttemptId, string? jobId)
    {
        try
        {
            var batch = await tracker.GetCurrentAsync(userEmail);
            return batch is { IsTerminal: false, ProcessingStartedAt: null, ProcessingFinishedAt: null } &&
                batch.BatchId == batchId && batch.ExecutionClaimAttemptId == claimAttemptId &&
                (jobId is null || string.Equals(batch.JobId, jobId, StringComparison.Ordinal));
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read the execution claim for decision batch {BatchId}", batchId);
            return false;
        }
    }

    private async Task<DecisionProcessingSummary?> ReadSuccessfulProcessingAsync(int batchId, string userEmail, Guid claimAttemptId)
    {
        try
        {
            return await tracker.GetSuccessfulProcessingAsync(batchId, userEmail, claimAttemptId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read the processing outcome for decision batch {BatchId}", batchId);
            return null;
        }
    }

    private async Task RecordProcessingFailureAsync(int batchId, string userEmail, Guid claimAttemptId, Exception exception)
    {
        logger.LogError(exception, "Failed to process decision batch for {UserEmail} (batch {BatchId})", userEmail, batchId);

        var failedAt = _timeProvider.GetLocalNow();
        var failureMessage = DecisionBatchStatus.LimitFailureMessage(exception.ToString());
        var failureRecorded = false;

        try
        {
            failureRecorded = await tracker.FailAsync(batchId, failedAt, failureMessage);
            if (!failureRecorded)
            {
                logger.LogWarning("Failure status could not be confirmed for decision batch {BatchId}", batchId);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record processing failure for decision batch {BatchId}", batchId);
        }

        if (!failureRecorded)
        {
            var persisted = await ReadClaimedBatchAsync(batchId, claimAttemptId, "failure");
            if (persisted is not { FailedAt: { } persistedFailedAt, CompletedAt: null })
            {
                await TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId, "Processing stopped with an error.", exception);
                return;
            }

            failedAt = ReconcileTimestamp(failedAt, persistedFailedAt);
            failureMessage = persisted.FailureMessage ?? string.Empty;
            logger.LogWarning("Recovered failure for decision batch {BatchId} and claim {ClaimAttemptId} from durable state",
                batchId, claimAttemptId);
        }

        await TryNotifyFailedAsync(userEmail, null, failedAt, failureMessage);
    }

    private static DateTimeOffset ReconcileTimestamp(DateTimeOffset attempted, DateTimeOffset persisted) =>
        attempted.DateTime == persisted.DateTime ? attempted : persisted;

    private async Task<DecisionBatchStatus?> ReadClaimedBatchAsync(int batchId, Guid claimAttemptId, string status)
    {
        try
        {
            var batch = await tracker.GetByBatchIdAsync(batchId);
            return batch is not null && batch.BatchId == batchId && batch.ExecutionClaimAttemptId == claimAttemptId
                ? batch
                : null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read {Status} status for decision batch {BatchId}", status, batchId);
            return null;
        }
    }

    private async Task TryRecordRecoveryDiagnosticAsync(int batchId, Guid claimAttemptId, string context, Exception exception)
    {
        try
        {
            await tracker.TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId,
                $"The batch outcome requires reconciliation. {context} {exception}");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to record a recovery diagnostic for decision batch {BatchId}", batchId);
        }
    }

    private async Task TryNotifyCompletedAsync(string userEmail, DecisionProcessingSummary summary, DateTimeOffset completedAt)
    {
        try
        {
            await notificationService.NotifyCompletedAsync(userEmail, summary, completedAt);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send completion notification for {UserEmail}", userEmail);
        }
    }

    private async Task TryNotifyFailedAsync(string userEmail, DecisionProcessingSummary? summary, DateTimeOffset failedAt, string failureMessage)
    {
        try
        {
            await notificationService.NotifyFailedAsync(userEmail, summary, failedAt, failureMessage);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send failure notification for {UserEmail}", userEmail);
        }
    }
}
