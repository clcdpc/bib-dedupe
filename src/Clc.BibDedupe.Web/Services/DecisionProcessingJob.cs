using Clc.BibDedupe.Web.Models;
using Hangfire;
using Hangfire.Server;
using Microsoft.Extensions.Logging;

namespace Clc.BibDedupe.Web.Services;

public class DecisionProcessingJob(
    IDecisionProcessingExecutor executor,
    IDecisionBatchTracker tracker,
    IDecisionBatchNotificationService notificationService,
    ILogger<DecisionProcessingJob> logger)
{
    [AutomaticRetry(Attempts = 0)]
    public Task ExecuteAsync(string userEmail)
    {
        logger.LogWarning("Ignoring legacy decision processing job without a batch ID for {UserEmail}", userEmail);
        return Task.CompletedTask;
    }

    [AutomaticRetry(Attempts = 0)]
    public async Task ExecuteAsync(int batchId, string userEmail, PerformContext? context = null)
    {
        var claimAttemptId = Guid.NewGuid();
        try
        {
            if (!await tracker.TryClaimAsync(batchId, userEmail, claimAttemptId, DateTimeOffset.Now))
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (!await HasUnstartedClaimAsync(batchId, userEmail, claimAttemptId))
            {
                logger.LogError(ex, "Could not confirm execution claim {ClaimAttemptId} for decision batch {BatchId}",
                    claimAttemptId, batchId);
                await TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId, "The execution claim could not be confirmed.", ex);
                throw;
            }

            logger.LogWarning(ex, "Recovered execution claim {ClaimAttemptId} for decision batch {BatchId} from durable state",
                claimAttemptId, batchId);
        }

        if (context is not null)
        {
            try
            {
                await tracker.SetJobIdAsync(batchId, context.BackgroundJob.Id);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Failed to record Hangfire job {JobId} for decision batch {BatchId}",
                    context.BackgroundJob.Id, batchId);
            }
        }

        DecisionProcessingSummary summary;
        try
        {
            summary = await executor.ExecuteAsync(batchId, userEmail);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to process decision batch for {UserEmail} (batch {BatchId})", userEmail, batchId);

            var failedAt = DateTimeOffset.Now;
            var failureMessage = DecisionBatchStatus.LimitFailureMessage(ex.ToString());
            var failureRecorded = false;

            try
            {
                failureRecorded = await tracker.FailAsync(batchId, failedAt, failureMessage);
                if (!failureRecorded)
                {
                    logger.LogWarning("Failure status could not be confirmed for decision batch {BatchId}", batchId);
                }
            }
            catch (Exception trackingException)
            {
                logger.LogError(trackingException, "Failed to record processing failure for decision batch {BatchId}", batchId);
            }

            if (failureRecorded)
            {
                await TryNotifyFailedAsync(userEmail, null, failedAt, failureMessage);
            }
            else
            {
                await TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId, "Processing stopped with an error.", ex);
            }

            throw;
        }

        var completedAt = DateTimeOffset.Now;
        try
        {
            if (!await tracker.CompleteAsync(batchId, completedAt))
            {
                throw new InvalidOperationException($"Completion status could not be confirmed for decision batch {batchId}.");
            }
        }
        catch (Exception ex)
        {
            var persistedCompletedAt = await ReadCompletedAtAsync(batchId, claimAttemptId);
            if (persistedCompletedAt is null)
            {
                logger.LogError(ex, "Failed to record completion for decision batch {BatchId}", batchId);
                await TryRecordRecoveryDiagnosticAsync(batchId, claimAttemptId,
                    "Processing finished, but the final status could not be confirmed.", ex);
                throw;
            }

            completedAt = persistedCompletedAt.Value;
            logger.LogWarning(ex, "Recovered completion for decision batch {BatchId} and claim {ClaimAttemptId} from durable state",
                batchId, claimAttemptId);
        }

        await TryNotifyCompletedAsync(userEmail, summary, completedAt);
    }

    private async Task<bool> HasUnstartedClaimAsync(int batchId, string userEmail, Guid claimAttemptId)
    {
        try
        {
            var batch = await tracker.GetCurrentAsync(userEmail);
            return batch is { IsTerminal: false, ProcessingStartedAt: null, ProcessingFinishedAt: null } &&
                batch.BatchId == batchId && batch.ExecutionClaimAttemptId == claimAttemptId;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read the execution claim for decision batch {BatchId}", batchId);
            return false;
        }
    }

    private async Task<DateTimeOffset?> ReadCompletedAtAsync(int batchId, Guid claimAttemptId)
    {
        try
        {
            var batch = await tracker.GetByBatchIdAsync(batchId);
            return batch is { FailedAt: null } && batch.BatchId == batchId && batch.ExecutionClaimAttemptId == claimAttemptId
                ? batch.CompletedAt
                : null;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to read completion status for decision batch {BatchId}", batchId);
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
