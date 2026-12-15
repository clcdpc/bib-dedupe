using System.Diagnostics;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Dapper;
using Microsoft.Data.SqlClient;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
[TestCategory("SqlIntegration")]
public class DecisionBatchMigrationTests
{
    private const string Reviewer = "migration@example.com";
    private const string RejectActiveIndexCreation = """
        CREATE TRIGGER InjectFilteredIndexFailure ON DATABASE FOR CREATE_INDEX AS
        BEGIN
            IF EVENTDATA().value('(/EVENT_INSTANCE/ObjectName)[1]', 'sysname') = N'UX_DecisionBatches_ActivePerUser'
                THROW 51012, 'Synthetic filtered index creation failure.', 1;
        END;
        """;

    [TestMethod]
    public async Task DeletionReview_upgrade_and_repeat_preserve_existing_requests_and_decisions()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        async Task Initialize()
        {
            var migration = await RunMigrationAsync(database);
            Assert.AreEqual(0, migration.ExitCode, migration.Output);
        }

        await Initialize();
        await using var db = database.CreateConnection();
        const string table = "SELECT OBJECT_ID('BibDedupe.DeletionReviewFlags', 'U')";
        Assert.IsNotNull(await db.ExecuteScalarAsync<int?>(table));
        await db.ExecuteAsync("""
            DROP TABLE BibDedupe.DeletionReviewFlags;
            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 10, 20, 3);
            """, new { Reviewer });
        var before = await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer);
        await Initialize();
        await db.ExecuteAsync("INSERT INTO BibDedupe.DeletionReviewFlags (UserEmail, BibId) VALUES (@Reviewer, 10)", new { Reviewer });
        await Initialize();
        Assert.AreEqual(10, await db.ExecuteScalarAsync<int>("SELECT BibId FROM BibDedupe.DeletionReviewFlags"));
        Assert.IsTrue(before.SetEquals(await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer)));
    }

    [TestMethod]
    public async Task Sqlcmd_Initializes_An_Empty_Database_Twice_And_Application_Writes_Work()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var admin = new SqlConnection(database.AdminConnectionString);
        await admin.ExecuteAsync($"DROP DATABASE [{database.DatabaseName}]");
        var migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);

        await using var db = database.CreateConnection();
        await db.OpenAsync();
        (await ReadActiveIndexIncludesAsync(db)).Should().Equal("CompletedAt", "FailedAt");
        await db.ExecuteAsync("SET QUOTED_IDENTIFIER OFF;");
        var store = new SqlDecisionStore(db);
        var pair = new BibDupePair { LeftBibId = 100, RightBibId = 200 };
        (await store.TryAddAsync(Reviewer, new PairDecision { Pair = pair, Action = BibDupePairAction.Skip })).Should().BeTrue();
        var version = await db.ExecuteScalarAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue");
        Assert.IsTrue(await store.UpdateAsync(Reviewer, new PairDecision { Pair = pair, Action = BibDupePairAction.NotDuplicate }, version!));
        var tracker = new SqlDecisionBatchTracker(db);
        var started = await tracker.StartAsync(Reviewer, DateTimeOffset.Now, await SqlTestDatabase.ReadQueueSnapshotAsync(db, Reviewer));
        Assert.IsNotNull(started);
        Assert.IsTrue(await tracker.TryBeginDispatchAsync(started.BatchId, DateTimeOffset.Now));
        Assert.AreEqual("job-1", (await tracker.SetJobIdAsync(started.BatchId, "job-1")).JobId);

        await db.ExecuteAsync("SET QUOTED_IDENTIFIER ON;");
        var duplicate = await Assert.ThrowsExceptionAsync<SqlException>(() => db.ExecuteAsync("""
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt)
            VALUES (@Reviewer, 'duplicate', SYSDATETIME());
            """, new { Reviewer }));
        Assert.AreEqual(2601, duplicate.Number);
        StringAssert.Contains(duplicate.Message, "UX_DecisionBatches_ActivePerUser");
        await db.ExecuteAsync("SET QUOTED_IDENTIFIER OFF;");
        Assert.IsTrue(await tracker.CancelUnclaimedAsync(started.BatchId, "Synthetic cancellation"));
        var currentVersion = await db.ExecuteScalarAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue");
        Assert.IsTrue(await store.RemoveAsync(Reviewer, 100, 200, currentVersion!));
        Assert.AreEqual(0, await store.CountAsync(Reviewer));
    }

    [TestMethod]
    public async Task Sqlcmd_Replaces_The_Old_Active_Index_Once_And_Preserves_Batch_History()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        var migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        await using var db = database.CreateConnection();
        await db.ExecuteAsync("""
            DROP INDEX UX_DecisionBatches_ActivePerUser ON BibDedupe.DecisionBatches;
            CREATE UNIQUE NONCLUSTERED INDEX UX_DecisionBatches_ActivePerUser
                ON BibDedupe.DecisionBatches (UserEmail)
                WHERE CompletedAt IS NULL AND FailedAt IS NULL;
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt, CompletedAt, FailedAt)
            VALUES (@Reviewer, 'active', '2026-01-01', NULL, NULL),
                   (@Reviewer, 'completed', '2026-01-02', '2026-01-02T01:00:00', NULL),
                   ('terminal@example.com', 'failed', '2026-01-03', NULL, '2026-01-03T01:00:00');
            """, new { Reviewer });
        const string historyQuery = """
            SELECT BatchId, JobId, StartedAt, CompletedAt, FailedAt FROM BibDedupe.DecisionBatches ORDER BY BatchId;
            """;
        var history = await db.QueryAsync<(int, string, DateTime, DateTime?, DateTime?)>(historyQuery);

        await db.ExecuteAsync(RejectActiveIndexCreation);
        migration = await RunMigrationAsync(database);
        Assert.AreNotEqual(0, migration.ExitCode);
        StringAssert.Contains(migration.Output, "Synthetic filtered index creation failure");
        (await ReadActiveIndexIncludesAsync(db)).Should().BeEmpty();
        var duplicate = await Assert.ThrowsExceptionAsync<SqlException>(() => db.ExecuteAsync("""
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt)
            VALUES (@Reviewer, 'duplicate', SYSDATETIME());
            """, new { Reviewer }));
        Assert.AreEqual(2601, duplicate.Number);

        await db.ExecuteAsync("DROP TRIGGER InjectFilteredIndexFailure ON DATABASE;");
        migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        (await ReadActiveIndexIncludesAsync(db)).Should().Equal("CompletedAt", "FailedAt");

        await db.ExecuteAsync(RejectActiveIndexCreation);
        migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        (await db.QueryAsync<(int, string, DateTime, DateTime?, DateTime?)>(historyQuery)).Should().Equal(history);
        var tracker = new SqlDecisionBatchTracker(db);
        (await tracker.GetCurrentAsync(Reviewer))!.JobId.Should().Be("active");
        (await tracker.GetCurrentAsync("terminal@example.com")).Should().BeNull();
    }

    [TestMethod]
    public async Task Sqlcmd_Rolls_Back_Lifecycle_Changes_And_Preserves_History_Before_A_Successful_Upgrade()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        var migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        await using var db = database.CreateConnection();
        await db.ExecuteAsync("""
            DROP INDEX UX_DecisionBatches_ActivePerUser ON BibDedupe.DecisionBatches;
            DROP INDEX UX_DecisionBatches_ProcessingPair ON BibDedupe.DecisionBatches;
            ALTER TABLE BibDedupe.DecisionBatches
                DROP COLUMN DispatchStartedAt, ExecutionStartedAt, ExecutionClaimAttemptId, ProcessingStartedAt,
                            ProcessingFinishedAt, ProcessingSucceeded, ProcessingPairLowBibId, ProcessingPairHighBibId;
            ALTER TABLE BibDedupe.DecisionQueue DROP COLUMN QueueVersion;
            DROP PROCEDURE BibDedupe.CancelUnclaimedDecisionBatch;

            INSERT INTO BibDedupe.DecisionQueue (UserEmail, LeftBibId, RightBibId, ActionId)
            VALUES (@Reviewer, 102, 202, 3);
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt, CompletedAt)
            VALUES (@Reviewer, 'legacy-complete', '2025-01-01T09:00:00', '2025-01-01T09:01:00');
            INSERT INTO BibDedupe.DecisionBatchResults
                (BatchId, LeftBibId, RightBibId, ActionId, Succeeded, ProcessedAt)
            VALUES (SCOPE_IDENTITY(), 101, 201, 2, 1, '2025-01-01T09:00:30');
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt)
            VALUES (@Reviewer, 'legacy-a', '2025-01-02T09:00:00'),
                   (@Reviewer, 'legacy-b', '2025-01-02T10:00:00');
            """, new { Reviewer });

        migration = await RunMigrationAsync(database);
        Assert.AreNotEqual(0, migration.ExitCode);
        StringAssert.Contains(migration.Output, "Legacy active decision batches require stopped workers");
        Assert.AreEqual(2, await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM BibDedupe.DecisionBatches
            WHERE CompletedAt IS NULL AND FailedAt IS NULL AND FailureMessage IS NULL;
            """));
        await AssertNoLifecycleChangesAsync(db);

        // The fixture has no old workers and these synthetic active rows have no effects.
        await db.ExecuteAsync("""
            UPDATE BibDedupe.DecisionBatches SET FailedAt = '2025-01-03T09:00:00', FailureMessage = N'Reconciled'
            WHERE JobId IN ('legacy-a', 'legacy-b');
            """);
        await db.ExecuteAsync(RejectActiveIndexCreation);

        migration = await RunMigrationAsync(database);
        Assert.AreNotEqual(0, migration.ExitCode);
        StringAssert.Contains(migration.Output, "Synthetic filtered index creation failure");
        await AssertNoLifecycleChangesAsync(db);

        await db.ExecuteAsync("DROP TRIGGER InjectFilteredIndexFailure ON DATABASE;");
        migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        var queueEntry = await db.QuerySingleAsync<(int LeftBibId, int RightBibId, int ActionId, byte[] Version)>(
            "SELECT LeftBibId, RightBibId, ActionId, QueueVersion FROM BibDedupe.DecisionQueue;");
        Assert.AreEqual((102, 202, 3), (queueEntry.LeftBibId, queueEntry.RightBibId, queueEntry.ActionId));
        Assert.AreEqual(8, queueEntry.Version.Length);
        migration = await RunMigrationAsync(database);
        Assert.AreEqual(0, migration.ExitCode, migration.Output);
        CollectionAssert.AreEqual(queueEntry.Version,
            await db.ExecuteScalarAsync<byte[]>("SELECT QueueVersion FROM BibDedupe.DecisionQueue;"));
        Assert.AreEqual(2, await db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*) FROM BibDedupe.DecisionBatches WHERE FailureMessage = N'Reconciled';
            """));
        Assert.AreEqual(1, await CountPreservedResultAsync(db));
        Assert.AreEqual(3, await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BibDedupe.DecisionBatches WHERE ExecutionClaimAttemptId IS NULL;"));
    }

    private static Task<IEnumerable<string>> ReadActiveIndexIncludesAsync(SqlConnection db) =>
        db.QueryAsync<string>("""
            SELECT COL_NAME(c.object_id, c.column_id)
            FROM sys.indexes i JOIN sys.index_columns c ON i.object_id = c.object_id AND i.index_id = c.index_id
            WHERE i.object_id = OBJECT_ID('BibDedupe.DecisionBatches')
              AND i.name = 'UX_DecisionBatches_ActivePerUser' AND c.is_included_column = 1
            ORDER BY COL_NAME(c.object_id, c.column_id);
            """);

    private static async Task AssertNoLifecycleChangesAsync(SqlConnection db)
    {
        Assert.IsNull(await db.ExecuteScalarAsync<int?>("""
            SELECT COL_LENGTH('BibDedupe.DecisionBatches', 'DispatchStartedAt');
            """));
        Assert.IsNull(await db.ExecuteScalarAsync<int?>("SELECT COL_LENGTH('BibDedupe.DecisionQueue', 'QueueVersion');"));
        Assert.IsNull(await db.ExecuteScalarAsync<int?>("SELECT COL_LENGTH('BibDedupe.DecisionBatches', 'ProcessingPairLowBibId');"));
        Assert.IsNull(await db.ExecuteScalarAsync<int?>("SELECT COL_LENGTH('BibDedupe.DecisionBatches', 'ExecutionClaimAttemptId');"));
        Assert.IsNull(await db.ExecuteScalarAsync<int?>("SELECT OBJECT_ID('BibDedupe.CancelUnclaimedDecisionBatch');"));
        Assert.AreEqual(1, await CountPreservedResultAsync(db));
    }

    private static Task<int> CountPreservedResultAsync(SqlConnection db) =>
        db.ExecuteScalarAsync<int>("""
            SELECT COUNT(*)
            FROM BibDedupe.DecisionBatches b JOIN BibDedupe.DecisionBatchResults r ON r.BatchId = b.BatchId
            WHERE b.JobId = 'legacy-complete' AND b.CompletedAt = '2025-01-01T09:01:00'
              AND r.LeftBibId = 101 AND r.RightBibId = 201 AND r.Succeeded = 1
              AND r.ProcessedAt = '2025-01-01T09:00:30';
            """);

    private static async Task<(int ExitCode, string Output)> RunMigrationAsync(SqlTestDatabase database)
    {
        var polarisDatabase = database.DatabaseName + "_Polaris";
        var connection = new SqlConnectionStringBuilder(database.AdminConnectionString);
        await using var admin = new SqlConnection(database.AdminConnectionString);
        await admin.ExecuteAsync($"CREATE DATABASE [{polarisDatabase}]");
        try
        {
            await admin.ExecuteAsync($"EXEC [{polarisDatabase}].sys.sp_executesql N'CREATE SCHEMA Polaris';");
            await admin.ExecuteAsync($"""
                USE [{polarisDatabase}];
                CREATE TABLE Polaris.BibliographicRecords
                    (BibliographicRecordID int PRIMARY KEY, BrowseTitle nvarchar(100), BrowseAuthor nvarchar(100), RecordStatusID int);
                CREATE TABLE Polaris.MARCTypeOfMaterial (MARCTypeOfMaterialID int PRIMARY KEY, Description nvarchar(100));
                CREATE TABLE Polaris.SysHoldRequests (BibliographicRecordID int, SysHoldStatusID int);
                """);

            var file = Path.GetTempFileName();
            try
            {
                var migration = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "BibDedupe_Initialize.sql"));
                migration = migration.Replace("'clcdb'", $"'{database.DatabaseName}'", StringComparison.Ordinal)
                    .Replace("[clcdb]", $"[{database.DatabaseName}]", StringComparison.Ordinal)
                    .Replace("DB_ID(N'Polaris')", $"DB_ID(N'{polarisDatabase}')", StringComparison.Ordinal)
                    .Replace("[Polaris].sys.", $"[{polarisDatabase}].sys.", StringComparison.Ordinal)
                    .Replace("polaris.polaris.", $"[{polarisDatabase}].Polaris.", StringComparison.OrdinalIgnoreCase);
                await File.WriteAllTextAsync(file, """
                    SET QUOTED_IDENTIFIER OFF;
                    GO
                    IF SESSIONPROPERTY('QUOTED_IDENTIFIER') <> 0
                        THROW 51010, 'Expected QUOTED_IDENTIFIER OFF at initialization entry.', 1;
                    GO
                    """ + Environment.NewLine + migration);
                var start = new ProcessStartInfo("sqlcmd")
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true
                };
                foreach (var argument in new[] { "-S", connection.DataSource, "-U", connection.UserID, "-C", "-b", "-i", file })
                {
                    start.ArgumentList.Add(argument);
                }

                start.Environment["SQLCMDPASSWORD"] = connection.Password;
                using var sqlcmd = Process.Start(start)!;
                var stdout = sqlcmd.StandardOutput.ReadToEndAsync();
                var stderr = sqlcmd.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try
                {
                    await sqlcmd.WaitForExitAsync(timeout.Token);
                }
                finally
                {
                    if (!sqlcmd.HasExited)
                    {
                        sqlcmd.Kill();
                        await sqlcmd.WaitForExitAsync();
                    }
                }

                return (sqlcmd.ExitCode, await stdout + await stderr);
            }
            finally
            {
                File.Delete(file);
            }
        }
        finally
        {
            await admin.ExecuteAsync($"DROP DATABASE [{polarisDatabase}]");
        }
    }
}
