using System.Data;
using System.Data.Common;
using Clc.BibDedupe.Web.Models;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Clc.BibDedupe.Web.Services;

public class SqlDecisionBatchTracker(IDbConnection db, ILogger<SqlDecisionBatchTracker>? logger = null) : IDecisionBatchTracker
{
    internal const string Active = "CompletedAt IS NULL AND FailedAt IS NULL";
    private const string Table = "BibDedupe.DecisionBatches";
    private const string Fields = "BatchId, JobId, StartedAt, DispatchStartedAt, ExecutionStartedAt, ExecutionClaimAttemptId, ProcessingStartedAt, ProcessingFinishedAt, CompletedAt, FailedAt, FailureMessage";
    private static readonly string InsertedFields = "inserted." + Fields.Replace(", ", ", inserted.");
    private const string ActiveIndex = "UX_DecisionBatches_ActivePerUser";
    internal const string SetOptions = """
        SET ANSI_NULLS ON;
        SET ANSI_PADDING ON;
        SET ANSI_WARNINGS ON;
        SET ARITHABORT ON;
        SET CONCAT_NULL_YIELDS_NULL ON;
        SET QUOTED_IDENTIFIER ON;
        SET NUMERIC_ROUNDABORT OFF;
        """;

    internal static string BatchTimeZone { get; } =
        TimeZoneInfo.TryConvertIanaIdToWindowsId(TimeZoneInfo.Local.Id, out var windowsId)
            ? windowsId
            : TimeZoneInfo.Local.Id;

    public async Task<DecisionBatchStatus?> GetCurrentAsync(string userEmail) =>
        (await db.QuerySingleOrDefaultAsync<DecisionBatchRow>(
            $"SELECT {Fields} FROM {Table} WHERE UserEmail = @UserEmail AND {Active}",
            new { UserEmail = userEmail }))?.ToStatus();

    public async Task<DecisionBatchStatus?> GetByBatchIdAsync(int batchId)
    {
        await using var connection = CloneReadConnection();
        return (await (connection ?? db).QuerySingleOrDefaultAsync<DecisionBatchRow>(
            $"SELECT {Fields} FROM {Table} WHERE BatchId = @BatchId", new { BatchId = batchId }))?.ToStatus();
    }

    public async Task<DecisionProcessingSummary?> GetSuccessfulProcessingAsync(int batchId, string userEmail, Guid claimAttemptId)
    {
        await using var connection = CloneReadConnection();
        return await (connection ?? db).QuerySingleOrDefaultAsync<DecisionProcessingSummary>("""
            SELECT COUNT(r.ResultId) AS TotalDecisions,
                   COUNT(CASE WHEN r.Succeeded = 1 THEN 1 END) AS SucceededCount,
                   COUNT(CASE WHEN r.Succeeded = 0 THEN 1 END) AS FailedCount
            FROM BibDedupe.DecisionBatches b WITH (HOLDLOCK)
            LEFT JOIN BibDedupe.DecisionBatchResults r WITH (HOLDLOCK) ON r.BatchId = b.BatchId
            WHERE b.BatchId = @BatchId AND b.UserEmail = @UserEmail
              AND b.ExecutionClaimAttemptId = @ClaimAttemptId
              AND b.ProcessingFinishedAt IS NOT NULL AND b.ProcessingSucceeded = 1 AND b.FailedAt IS NULL
            GROUP BY b.BatchId;
            """, new { BatchId = batchId, UserEmail = userEmail, ClaimAttemptId = claimAttemptId });
    }

    // A failed command can leave its connection unusable.
    private SqlConnection? CloneReadConnection() => db is SqlConnection sql ? (SqlConnection)((ICloneable)sql).Clone() : null;

    public async Task<DecisionBatchStatus?> StartAsync(string userEmail, DateTimeOffset startedAt, IReadOnlySet<string> expectedQueue)
    {
        var closeConnection = db.State == ConnectionState.Closed;
        if (closeConnection)
        {
            await ((DbConnection)db).OpenAsync();
        }

        IDbTransaction? transaction = null;
        try
        {
            transaction = db.BeginTransaction(IsolationLevel.ReadCommitted);
            await SqlDecisionQueueLock.AcquireAsync(db, transaction, userEmail);
            await SqlDecisionQueueLock.ThrowIfActiveAsync(db, transaction, userEmail);
            var parameters = new { UserEmail = userEmail, StartedAt = startedAt.LocalDateTime };
            var versions = await db.QueryAsync<(int LeftBibId, int RightBibId, byte[] QueueVersion)>(
                "SELECT LeftBibId, RightBibId, QueueVersion FROM BibDedupe.DecisionQueue WHERE UserEmail = @UserEmail",
                parameters, transaction);
            if (!expectedQueue.SetEquals(versions.Select(row =>
                    DecisionQueueSnapshot.Entry(row.LeftBibId, row.RightBibId, row.QueueVersion))))
            {
                throw new DecisionQueueChangedException();
            }

            var row = await db.QuerySingleOrDefaultAsync<DecisionBatchRow>($"""
                {SetOptions}
                INSERT INTO {Table} (UserEmail, JobId, StartedAt)
                OUTPUT {InsertedFields}
                SELECT @UserEmail, '', @StartedAt
                WHERE EXISTS (SELECT 1 FROM BibDedupe.DecisionQueue WHERE UserEmail = @UserEmail);
                """, parameters, transaction);
            try
            {
                transaction.Commit();
            }
            catch (Exception ex) when (row is not null)
            {
                var interruptedTransaction = transaction;
                transaction = null;
                await RecoverReservationAsync(interruptedTransaction, row.BatchId, userEmail, ex);
                throw;
            }

            return row?.ToStatus();
        }
        catch (SqlException ex) when (transaction is not null && ex.Number == 2601 &&
                                     ex.Message.Contains($"'{ActiveIndex}'", StringComparison.Ordinal))
        {
            throw new ActiveDecisionBatchExistsException(userEmail, ex);
        }
        finally
        {
            try
            {
                transaction?.Dispose();
            }
            finally
            {
                if (closeConnection)
                {
                    db.Close();
                }
            }
        }
    }

    private async Task RecoverReservationAsync(IDbTransaction interruptedTransaction, int batchId, string userEmail, Exception commitError)
    {
        logger?.LogError(commitError, "Could not confirm the reservation commit for decision batch {BatchId}", batchId);

        try
        {
            interruptedTransaction.Dispose();

            // Cloning retains the configured credentials after the original connection has opened.
            await using var connection = (SqlConnection)((ICloneable)db).Clone();
            await connection.OpenAsync();
            await using var transaction = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted);

            // Keep the lock through cancellation so a dispatcher cannot make the row ineligible between the two operations.
            var eligibleBatchId = await connection.QuerySingleOrDefaultAsync<int?>($"""
                SELECT BatchId FROM {Table} WITH (UPDLOCK)
                WHERE BatchId = @BatchId AND UserEmail = @UserEmail AND {Active}
                  AND DispatchStartedAt IS NULL AND ExecutionStartedAt IS NULL;
                """, new { BatchId = batchId, UserEmail = userEmail }, transaction);
            if (eligibleBatchId is null)
            {
                return;
            }

            var diagnostic = DecisionBatchStatus.LimitFailureMessage(
                $"The reservation commit could not be confirmed before dispatch. {commitError.Message}");
            if (await CancelUnclaimedAsync(connection, batchId, diagnostic, transaction))
            {
                await transaction.CommitAsync();
            }
            else
            {
                logger?.LogWarning("Could not confirm cancellation of decision batch {BatchId} after its reservation commit failed", batchId);
            }
        }
        catch (Exception ex)
        {
            logger?.LogError(ex, "Could not reconcile the reservation for decision batch {BatchId}", batchId);
        }
    }

    public Task<bool> TryBeginDispatchAsync(int batchId, DateTimeOffset dispatchStartedAt) =>
        UpdateAsync("DispatchStartedAt = @DispatchStartedAt", "DispatchStartedAt IS NULL",
            new { BatchId = batchId, DispatchStartedAt = dispatchStartedAt.LocalDateTime });

    public async Task<DecisionBatchStatus> SetJobIdAsync(int batchId, string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        var row = await db.QuerySingleOrDefaultAsync<DecisionBatchRow>($"""
            {SetOptions}
            UPDATE {Table} SET JobId = @JobId
            OUTPUT {InsertedFields}
            WHERE BatchId = @BatchId AND DispatchStartedAt IS NOT NULL AND JobId = ''
              AND (ExecutionStartedAt IS NOT NULL OR ({Active}));
            """, new { BatchId = batchId, JobId = jobId });
        if (row is not null)
        {
            return row.ToStatus();
        }

        var persisted = await GetByBatchIdAsync(batchId);
        if (persisted?.JobId == jobId && (!persisted.IsTerminal || persisted.ExecutionStartedAt is not null))
        {
            return persisted;
        }

        throw new InvalidOperationException($"Unable to attach Hangfire job {jobId} to batch {batchId}.");
    }

    public Task<bool> CancelUnclaimedAsync(int batchId, string failureMessage) =>
        CancelUnclaimedAsync(db, batchId, failureMessage);

    private static async Task<bool> CancelUnclaimedAsync(IDbConnection connection, int batchId, string failureMessage,
        IDbTransaction? transaction = null) =>
        await connection.QuerySingleAsync<int>("BibDedupe.CancelUnclaimedDecisionBatch",
            new { BatchId = batchId, FailureMessage = failureMessage, BatchTimeZone },
            transaction, commandType: CommandType.StoredProcedure) == 1;

    public Task<bool> TryClaimAsync(int batchId, string userEmail, Guid claimAttemptId, DateTimeOffset executionStartedAt, string? jobId = null) =>
        UpdateAsync("""
            ExecutionStartedAt = @ExecutionStartedAt, ExecutionClaimAttemptId = @ClaimAttemptId,
            JobId = CASE WHEN JobId = '' THEN COALESCE(@JobId, JobId) ELSE JobId END
            """, """
            UserEmail = @UserEmail AND DispatchStartedAt IS NOT NULL AND ExecutionStartedAt IS NULL
            AND (@JobId IS NULL OR JobId = '' OR
                (JobId COLLATE Latin1_General_100_BIN2 = @JobId AND DATALENGTH(JobId) = DATALENGTH(@JobId)))
            """, new
            {
                BatchId = batchId, UserEmail = userEmail, ClaimAttemptId = claimAttemptId,
                ExecutionStartedAt = executionStartedAt.LocalDateTime, JobId = jobId
            });

    public Task<bool> CompleteAsync(int batchId, DateTimeOffset completedAt)
    {
        var parameters = new DynamicParameters(new { BatchId = batchId });
        parameters.Add("CompletedAt", completedAt.LocalDateTime, DbType.DateTime2);
        return UpdateAsync("CompletedAt = @CompletedAt", "ProcessingFinishedAt IS NOT NULL AND ProcessingSucceeded = 1", parameters);
    }

    public Task<bool> FailAsync(int batchId, DateTimeOffset failedAt, string errorMessage)
    {
        var parameters = new DynamicParameters(new { BatchId = batchId, FailureMessage = errorMessage });
        parameters.Add("FailedAt", failedAt.LocalDateTime, DbType.DateTime2);
        return UpdateAsync("FailedAt = @FailedAt, FailureMessage = @FailureMessage",
            "ProcessingFinishedAt IS NOT NULL AND ProcessingSucceeded = 0", parameters);
    }

    public Task<bool> TryRecordRecoveryDiagnosticAsync(int batchId, Guid claimAttemptId, string diagnostic)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(diagnostic);
        // Match the whitespace that the recovery views treat as a missing diagnostic.
        const string nonWhitespace = "%[^\t-\r \u0085\u00a0\u1680\u2000-\u200a\u2028\u2029\u202f\u205f\u3000]%";
        return UpdateAsync("FailureMessage = @Diagnostic", """
            ExecutionStartedAt IS NOT NULL AND ExecutionClaimAttemptId = @ClaimAttemptId
            AND (FailureMessage IS NULL OR FailureMessage COLLATE Latin1_General_100_BIN2 NOT LIKE @NonWhitespace)
            """, new
            {
                BatchId = batchId, ClaimAttemptId = claimAttemptId, NonWhitespace = nonWhitespace,
                Diagnostic = DecisionBatchStatus.LimitFailureMessage(diagnostic)
            });
    }

    private async Task<bool> UpdateAsync(string update, string condition, object parameters) =>
        await db.QuerySingleAsync<int>($"""
            {SetOptions}
            UPDATE {Table} SET {update} WHERE BatchId = @BatchId AND {Active} AND {condition};
            SELECT @@ROWCOUNT;
            """, parameters) == 1;

    private sealed class DecisionBatchRow
    {
        public int BatchId { get; init; }
        public string JobId { get; init; } = string.Empty;
        public DateTime StartedAt { get; init; }
        public DateTime? DispatchStartedAt { get; init; }
        public DateTime? ExecutionStartedAt { get; init; }
        public Guid? ExecutionClaimAttemptId { get; init; }
        public DateTime? ProcessingStartedAt { get; init; }
        public DateTime? ProcessingFinishedAt { get; init; }
        public DateTime? CompletedAt { get; init; }
        public DateTime? FailedAt { get; init; }
        public string? FailureMessage { get; init; }

        public DecisionBatchStatus ToStatus() => new()
        {
            BatchId = BatchId,
            JobId = JobId,
            StartedAt = AsLocal(StartedAt),
            DispatchStartedAt = AsLocalNullable(DispatchStartedAt),
            ExecutionStartedAt = AsLocalNullable(ExecutionStartedAt),
            ExecutionClaimAttemptId = ExecutionClaimAttemptId,
            ProcessingStartedAt = AsLocalNullable(ProcessingStartedAt),
            ProcessingFinishedAt = AsLocalNullable(ProcessingFinishedAt),
            CompletedAt = AsLocalNullable(CompletedAt),
            FailedAt = AsLocalNullable(FailedAt),
            FailureMessage = FailureMessage
        };

        private static DateTimeOffset AsLocal(DateTime timestamp) => new(DateTime.SpecifyKind(timestamp, DateTimeKind.Local));
        private static DateTimeOffset? AsLocalNullable(DateTime? timestamp) => timestamp is null ? null : AsLocal(timestamp.Value);
    }
}
