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
        if (!await tracker.TryClaimAsync(batchId, userEmail, DateTimeOffset.Now))
        {
            return;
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
            var failureMessage = ex.ToString();
            if (failureMessage.Length > 1024)
            {
                failureMessage = failureMessage[..1024];
            }

            try
            {
                if (await tracker.FailAsync(batchId, failedAt, failureMessage))
                {
                    await TryNotifyFailedAsync(userEmail, null, failedAt, failureMessage);
                }
                else
                {
                    logger.LogWarning("Failure status could not be confirmed for decision batch {BatchId}", batchId);
                }
            }
            catch (Exception trackingException)
            {
                logger.LogError(trackingException, "Failed to record processing failure for decision batch {BatchId}", batchId);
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
            logger.LogError(ex, "Failed to record completion for decision batch {BatchId}", batchId);
            throw;
        }

        await TryNotifyCompletedAsync(userEmail, summary, completedAt);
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
