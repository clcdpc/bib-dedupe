using Clc.BibDedupe.Web.Models;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.Extensions.Logging;

namespace Clc.BibDedupe.Web.Services;

public class DecisionSubmissionService(
    IDecisionBatchTracker tracker,
    IDecisionProcessingExecutor executor,
    IBackgroundJobClient backgroundJobs,
    ILogger<DecisionSubmissionService> logger) : IDecisionSubmissionService
{
    public Task<DecisionBatchStatus?> GetCurrentBatchAsync(string userEmail) => tracker.GetCurrentAsync(userEmail);

    public async Task<DecisionSubmissionResult> SubmitAsync(string userEmail, IReadOnlySet<string> expectedQueue)
    {
        DecisionBatchStatus? reservation;
        try
        {
            var current = await tracker.GetCurrentAsync(userEmail);
            if (current is not null)
            {
                return DecisionSubmissionResult.AlreadyInProgress(current);
            }

            if (!await executor.CanProcessAsync())
            {
                logger.LogWarning("Decision processing is not available for {UserEmail}", userEmail);
                return DecisionSubmissionResult.ProcessingUnavailable();
            }

            reservation = await tracker.StartAsync(userEmail, DateTimeOffset.Now, expectedQueue);
        }
        catch (DecisionQueueChangedException)
        {
            return DecisionSubmissionResult.QueueChanged();
        }
        catch (ActiveDecisionBatchExistsException)
        {
            try
            {
                var current = await tracker.GetCurrentAsync(userEmail);
                if (current is not null)
                {
                    return DecisionSubmissionResult.AlreadyInProgress(current);
                }
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not read the active decision batch for {UserEmail}", userEmail);
            }

            return DecisionSubmissionResult.ProcessingUnavailable();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not reserve a decision batch for {UserEmail}", userEmail);
            return DecisionSubmissionResult.ProcessingUnavailable();
        }

        if (reservation is null)
        {
            return DecisionSubmissionResult.NoDecisions();
        }

        var batchId = reservation.BatchId;
        Job job;
        EnqueuedState state;
        try
        {
            if (!await tracker.TryBeginDispatchAsync(batchId, DateTimeOffset.Now))
            {
                return DecisionSubmissionResult.ProcessingUnavailable();
            }

            job = Job.FromExpression<DecisionProcessingJob>(worker => worker.ExecuteAsync(batchId, userEmail, null));
            state = new EnqueuedState();
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not prepare dispatch for decision batch {BatchId}", batchId);
            await TryCancelUnclaimedAsync(batchId, $"Dispatch failed before calling Hangfire. {ex}");
            return DecisionSubmissionResult.ProcessingUnavailable();
        }

        string? jobId;
        try
        {
            jobId = backgroundJobs.Create(job, state);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not confirm dispatch for decision batch {BatchId}", batchId);
            return await ReconcileAsync(batchId, expectedJobId: null);
        }

        if (jobId is null)
        {
            await TryCancelUnclaimedAsync(batchId, "Hangfire canceled decision batch creation.");
            return DecisionSubmissionResult.ProcessingUnavailable();
        }

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var status = await tracker.SetJobIdAsync(batchId, jobId);
                logger.LogInformation("Queued decision batch {BatchId} as Hangfire job {JobId}", batchId, jobId);
                return DecisionSubmissionResult.Started(status);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Could not attach Hangfire job {JobId} to decision batch {BatchId}", jobId, batchId);
            }
        }

        return await ReconcileAsync(batchId, jobId);
    }

    private async Task TryCancelUnclaimedAsync(int batchId, string diagnostic)
    {
        try
        {
            if (!await tracker.CancelUnclaimedAsync(batchId, DecisionBatchStatus.LimitFailureMessage(diagnostic)))
            {
                logger.LogWarning("Could not cancel the unclaimed reservation for decision batch {BatchId}", batchId);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not persist cancellation for decision batch {BatchId}", batchId);
        }
    }

    private async Task<DecisionSubmissionResult> ReconcileAsync(int batchId, string? expectedJobId)
    {
        try
        {
            var persisted = await tracker.GetByBatchIdAsync(batchId);
            if (persisted is not null && !string.IsNullOrEmpty(persisted.JobId) &&
                (!persisted.IsTerminal || persisted.ExecutionStartedAt is not null) &&
                (expectedJobId is null || persisted.JobId == expectedJobId))
            {
                return DecisionSubmissionResult.Started(persisted);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Could not reconcile dispatch for decision batch {BatchId}", batchId);
        }

        return DecisionSubmissionResult.ProcessingUnavailable();
    }
}
