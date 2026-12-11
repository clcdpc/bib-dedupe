using System.Data;
using Dapper;

namespace Clc.BibDedupe.Web.Services;

internal static class SqlDecisionQueueLock
{
    public static async Task AcquireAsync(IDbConnection db, IDbTransaction transaction, string userEmail)
    {
        // shortcut: distinct reviewers can share a short-lived lock on hash collision. Use a keyed lock table if contention warrants it.
        var result = await db.QuerySingleAsync<int>("""
            DECLARE @Resource nvarchar(255) = CONCAT(N'BibDedupe.DecisionQueue:',
                CHECKSUM(CONVERT(nvarchar(256), @UserEmail) COLLATE DATABASE_DEFAULT));
            DECLARE @Result int;
            EXEC @Result = sys.sp_getapplock @Resource = @Resource, @LockMode = 'Exclusive',
                @LockOwner = 'Transaction', @LockTimeout = 15000;
            SELECT @Result;
            """, new { UserEmail = userEmail }, transaction);

        if (result < 0)
        {
            throw new InvalidOperationException($"Could not lock the decision queue (SQL application lock result {result}).");
        }
    }

    public static async Task ThrowIfActiveAsync(IDbConnection db, IDbTransaction transaction, string userEmail)
    {
        var activeBatchExists = await db.ExecuteScalarAsync<bool>($"""
            SELECT CAST(CASE WHEN EXISTS (
                SELECT 1 FROM BibDedupe.DecisionBatches
                WHERE UserEmail = @UserEmail AND {SqlDecisionBatchTracker.Active}
            ) THEN 1 ELSE 0 END AS bit);
            """, new { UserEmail = userEmail }, transaction);
        if (activeBatchExists)
        {
            throw new ActiveDecisionBatchExistsException(userEmail);
        }
    }
}
