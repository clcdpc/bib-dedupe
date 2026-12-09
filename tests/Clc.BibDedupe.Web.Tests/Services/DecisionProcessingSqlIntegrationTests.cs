using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Clc.BibDedupe.Web.Models;
using Clc.BibDedupe.Web.Services;
using Clc.BibDedupe.Web.Tests.TestUtilities;
using Dapper;
using Hangfire;
using Hangfire.Common;
using Hangfire.Server;
using Hangfire.SqlServer;
using Hangfire.States;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Clc.BibDedupe.Web.Tests.Services;

[TestClass]
[TestCategory("SqlIntegration")]
public class DecisionProcessingSqlIntegrationTests
{
    private const string Reviewer = "reviewer@example.test";
    private const string OtherReviewer = "other@example.test";
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [TestMethod]
    public async Task Concurrent_Submissions_Reserve_Once_Per_Reviewer_And_Find_Active_Batches_Before_Newer_History()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        await db.ExecuteAsync("""
            INSERT INTO BibDedupe.DecisionBatches (UserEmail, JobId, StartedAt, CompletedAt)
            VALUES (@Reviewer, 'newer-history', '2099-01-01T09:00:00', '2099-01-01T09:01:00');
            """, new { Reviewer });

        var ready = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestsChecked = 0;
        var executor = new Mock<IDecisionProcessingExecutor>();
        executor.Setup(e => e.CanProcessAsync()).Returns(() =>
        {
            if (Interlocked.Increment(ref requestsChecked) == 3)
            {
                ready.SetResult(true);
            }

            return ready.Task;
        });
        var jobs = new Mock<IBackgroundJobClient>();
        var scheduled = 0;
        jobs.Setup(j => j.Create(It.IsAny<Job>(), It.IsAny<EnqueuedState>()))
            .Returns(() => $"job-{Interlocked.Increment(ref scheduled)}");

        async Task<DecisionSubmissionResult> SubmitAsync(string reviewer)
        {
            await using var connection = database.CreateConnection();
            var service = new DecisionSubmissionService(new SqlDecisionBatchTracker(connection), executor.Object,
                jobs.Object, NullLogger<DecisionSubmissionService>.Instance);
            return await service.SubmitAsync(reviewer);
        }

        var attempts = await Task.WhenAll(SubmitAsync(Reviewer), SubmitAsync(Reviewer), SubmitAsync(OtherReviewer))
            .WaitAsync(TestTimeout);

        attempts.Take(2).Count(result => result.Success).Should().Be(1);
        var reviewerBatch = (await new SqlDecisionBatchTracker(db).GetCurrentAsync(Reviewer))!;
        attempts.Take(2).Select(result => result.BatchStatus?.BatchId).Should().Equal(reviewerBatch.BatchId, reviewerBatch.BatchId);
        attempts.Take(2).Single(result => !result.Success).ErrorMessage
            .Should().Be(DecisionSubmissionResult.AlreadyInProgress(reviewerBatch).ErrorMessage);
        attempts[2].Success.Should().BeTrue();
        attempts[2].BatchStatus!.BatchId.Should().NotBe(reviewerBatch.BatchId);
        (await SubmitAsync("empty@example.test")).ErrorMessage.Should().Be(DecisionSubmissionResult.NoDecisions().ErrorMessage);
        scheduled.Should().Be(2);
        (await db.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM BibDedupe.DecisionBatches")).Should().Be(3);
    }

    [DataTestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Hangfire_Accepts_An_Untracked_Job_And_Delayed_Delivery_Cannot_Touch_The_Next_Batch(bool loseAcknowledgement)
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var storage = new SqlServerStorage(database.ConnectionString, new SqlServerStorageOptions
        {
            PrepareSchemaIfNecessary = true,
            TryAutoDetectSchemaDependentOptions = false
        });
        var client = new BackgroundJobClient(storage);
        var acknowledgingClient = new AcknowledgingClient(client, loseAcknowledgement);
        var submission = new DecisionSubmissionService(tracker, executor, acknowledgingClient,
            NullLogger<DecisionSubmissionService>.Instance);
        await AddDecisionsAsync(db);

        if (!loseAcknowledgement)
        {
            await db.ExecuteAsync("""
                CREATE TRIGGER BibDedupe.DenyJobIdAttachment ON BibDedupe.DecisionBatches AFTER UPDATE AS
                BEGIN
                    IF UPDATE(JobId)
                        THROW 51090, 'Synthetic JobId attachment failure.', 1;
                END;
                """);
        }

        (await submission.SubmitAsync(Reviewer)).Success.Should().BeFalse();
        var batchA = (await tracker.GetCurrentAsync(Reviewer))!;
        batchA.Should().NotBeNull();
        batchA.JobId.Should().BeEmpty();
        batchA.ExecutionStartedAt.Should().BeNull();
        var jobId = acknowledgingClient.AcceptedJobId!;
        using (var hangfireConnection = storage.GetConnection())
        {
            hangfireConnection.GetJobData(jobId).State.Should().Be(EnqueuedState.StateName);
        }

        await db.ExecuteAsync("""
            UPDATE BibDedupe.DecisionBatches SET StartedAt = DATEADD(minute, -15, StartedAt) WHERE BatchId = @BatchId;
            """, new { batchA.BatchId });
        var blocked = await submission.SubmitAsync(Reviewer);
        blocked.Success.Should().BeFalse();
        blocked.BatchStatus!.BatchId.Should().Be(batchA.BatchId);

        if (!loseAcknowledgement)
        {
            await db.ExecuteAsync("DROP TRIGGER BibDedupe.DenyJobIdAttachment;");
        }

        await using var workerConnection = database.CreateConnection();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        if (loseAcknowledgement)
        {
            notifications.Setup(n => n.NotifyCompletedAsync(Reviewer,
                    It.Is<DecisionProcessingSummary>(s => s.TotalDecisions == 2 && s.SucceededCount == 1 && s.FailedCount == 1),
                    It.IsAny<DateTimeOffset>()))
                .Returns(Task.CompletedTask);
        }

        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(workerConnection),
            new SqlDecisionBatchTracker(workerConnection), notifications.Object, NullLogger<DecisionProcessingJob>.Instance);
        var observer = new PerformedJobs();
        var filters = new JobFilterCollection { observer };
        if (!loseAcknowledgement)
        {
            (await tracker.CancelUnclaimedAsync(batchA.BatchId, "Operator verified that this reservation should be canceled."))
                .Should().BeTrue();
        }

        BackgroundJobServer StartServer() => new(new BackgroundJobServerOptions
        {
            Activator = new WorkerActivator(worker),
            FilterProvider = new JobFilterProviderCollection { filters, new JobFilterAttributeFilterProvider() },
            WorkerCount = 1,
            IsLightweightServer = true
        }, storage);

        using var recoveryServer = loseAcknowledgement ? StartServer() : null;
        if (loseAcknowledgement)
        {
            (await observer.WaitAsync(jobId)).Should().BeNull();
            var completed = (await tracker.GetByBatchIdAsync(batchA.BatchId))!;
            completed.JobId.Should().Be(jobId);
            completed.CompletedAt.Should().NotBeNull();
            (await db.QueryAsync<(int BatchId, int LeftBibId, bool Succeeded)>(
                "SELECT BatchId, LeftBibId, Succeeded FROM BibDedupe.DecisionBatchResults ORDER BY LeftBibId"))
                .Should().Equal((batchA.BatchId, 10, true), (batchA.BatchId, 30, false));
        }

        await db.ExecuteAsync("""
            DELETE FROM BibDedupe.DecisionQueue WHERE UserEmail = @Reviewer;
            INSERT INTO BibDedupe.DecisionQueue(UserEmail, LeftBibId, RightBibId, ActionId) VALUES (@Reviewer, 90, 91, 3);
            """, new { Reviewer });
        var batchB = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now))!;
        if (loseAcknowledgement)
        {
            jobId = client.Enqueue<DecisionProcessingJob>(job => job.ExecuteAsync(batchA.BatchId, Reviewer, null));
        }

        using var delayedServer = loseAcknowledgement ? null : StartServer();
        (await observer.WaitAsync(jobId)).Should().BeNull();
        var unaffected = (await tracker.GetCurrentAsync(Reviewer))!;
        unaffected.BatchId.Should().Be(batchB.BatchId);
        unaffected.ExecutionStartedAt.Should().BeNull();
        unaffected.IsTerminal.Should().BeFalse();
        (await tracker.CompleteAsync(batchA.BatchId, DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.FailAsync(batchA.BatchId, DateTimeOffset.Now, "Late failure")).Should().BeFalse();
        (await db.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM BibDedupe.DecisionBatchResults WHERE BatchId = @BatchId", new { batchB.BatchId }))
            .Should().Be(0);
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue ORDER BY LeftBibId"))
            .Should().Equal(50, 90);
        (await tracker.TryBeginDispatchAsync(batchB.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batchB.BatchId, Reviewer, DateTimeOffset.Now)).Should().BeTrue();
        await executor.ExecuteAsync(batchB.BatchId, Reviewer);
        (await tracker.CompleteAsync(batchA.BatchId, DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.GetCurrentAsync(Reviewer))!.BatchId.Should().Be(batchB.BatchId);
        (await tracker.CompleteAsync(batchB.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        notifications.Verify(n => n.NotifyCompletedAsync(Reviewer,
            It.IsAny<DecisionProcessingSummary>(), It.IsAny<DateTimeOffset>()), loseAcknowledgement ? Times.Once() : Times.Never());
        notifications.VerifyNoOtherCalls();
    }

    [TestMethod]
    public async Task Concurrent_Sql_Claims_And_Procedure_Calls_Execute_Only_Once_For_The_Correct_Reviewer()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        var tracker = new SqlDecisionBatchTracker(db);
        var executor = new SqlDecisionProcessingExecutor(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now))!;
        var otherBatch = (await tracker.StartAsync(OtherReviewer, DateTimeOffset.Now))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.TryClaimAsync(batch.BatchId, OtherReviewer, DateTimeOffset.Now)).Should().BeFalse();
        (await FluentActions.Awaiting(() => executor.ExecuteAsync(batch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var attempts = Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var connection = database.CreateConnection();
            await start.Task;
            return await new SqlDecisionBatchTracker(connection).TryClaimAsync(batch.BatchId, Reviewer, DateTimeOffset.Now);
        }).ToArray();
        start.SetResult();
        (await Task.WhenAll(attempts).WaitAsync(TestTimeout)).Count(claimed => claimed).Should().Be(1);

        (await FluentActions.Awaiting(() => executor.ExecuteAsync(batch.BatchId, OtherReviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);
        (await FluentActions.Awaiting(() => executor.ExecuteAsync(otherBatch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);
        (await tracker.CancelUnclaimedAsync(batch.BatchId, "Cancel after claim")).Should().BeFalse();
        (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeFalse();
        (await tracker.FailAsync(batch.BatchId, DateTimeOffset.Now, "Unconfirmed worker outcome")).Should().BeFalse();

        var beginProcessing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var executions = Enumerable.Range(0, 4).Select(async _ =>
        {
            await using var connection = database.CreateConnection();
            await beginProcessing.Task;
            try
            {
                return await new SqlDecisionProcessingExecutor(connection).ExecuteAsync(batch.BatchId, Reviewer);
            }
            catch (SqlException ex) when (ex.Number == 51002)
            {
                return null;
            }
        }).ToArray();
        beginProcessing.SetResult();
        var summary = (await Task.WhenAll(executions).WaitAsync(TestTimeout)).OfType<DecisionProcessingSummary>().Should()
            .ContainSingle().Which;
        summary.TotalDecisions.Should().Be(2);
        summary.SucceededCount.Should().Be(1);
        summary.FailedCount.Should().Be(1);
        (await FluentActions.Awaiting(() => executor.ExecuteAsync(batch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51002);
        (await tracker.FailAsync(batch.BatchId, DateTimeOffset.Now, "Lost successful acknowledgement")).Should().BeFalse();
        (await tracker.CompleteAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        (await tracker.SetJobIdAsync(batch.BatchId, "fast-job")).IsCompleted.Should().BeTrue();
        (await tracker.SetJobIdAsync(batch.BatchId, "fast-job")).JobId.Should().Be("fast-job");
        await FluentActions.Awaiting(() => tracker.SetJobIdAsync(batch.BatchId, "different-job"))
            .Should().ThrowAsync<InvalidOperationException>();
        (await tracker.GetCurrentAsync(OtherReviewer))!.BatchId.Should().Be(otherBatch.BatchId);
        (await db.QueryAsync<int>("SELECT DISTINCT BatchId FROM BibDedupe.DecisionBatchResults")).Should().Equal(batch.BatchId);
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue")).Should().Equal(50);
    }

    [TestMethod]
    public async Task Fatal_Sql_Error_After_One_Result_Leaves_The_Active_Batch_And_Does_Not_Replay()
    {
        await using var database = await SqlTestDatabase.CreateAsync();
        await using var db = database.CreateConnection();
        await CreateSchemaAsync(db);
        await AddDecisionsAsync(db);
        await db.ExecuteAsync("""
            CREATE TRIGGER BibDedupe.DenySecondResult ON BibDedupe.DecisionBatchResults AFTER INSERT AS
            BEGIN
                IF EXISTS (SELECT 1 FROM inserted WHERE LeftBibId = 30)
                    THROW 51091, 'Synthetic second result failure.', 1;
            END;
            """);
        var tracker = new SqlDecisionBatchTracker(db);
        var batch = (await tracker.StartAsync(Reviewer, DateTimeOffset.Now))!;
        (await tracker.TryBeginDispatchAsync(batch.BatchId, DateTimeOffset.Now)).Should().BeTrue();
        var notifications = new Mock<IDecisionBatchNotificationService>(MockBehavior.Strict);
        var worker = new DecisionProcessingJob(new SqlDecisionProcessingExecutor(db), tracker, notifications.Object,
            NullLogger<DecisionProcessingJob>.Instance);

        (await FluentActions.Awaiting(() => worker.ExecuteAsync(batch.BatchId, Reviewer))
            .Should().ThrowAsync<SqlException>()).Which.Number.Should().Be(51091);
        await worker.ExecuteAsync(batch.BatchId, Reviewer);

        var blocked = (await tracker.GetCurrentAsync(Reviewer))!;
        blocked.BatchId.Should().Be(batch.BatchId);
        blocked.IsTerminal.Should().BeFalse();
        (await tracker.CancelUnclaimedAsync(batch.BatchId, "Cancel partial processing")).Should().BeFalse();
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionBatchResults")).Should().Equal(10);
        (await db.QueryAsync<int>("SELECT LeftBibId FROM BibDedupe.DecisionQueue ORDER BY LeftBibId"))
            .Should().Equal(10, 30, 50);
        notifications.VerifyNoOtherCalls();
    }

    private static async Task CreateSchemaAsync(SqlConnection db)
    {
        await db.OpenAsync();
        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "BibDedupe_Initialize.sql"));
        var batches = Regex.Split(script, @"(?im)^\s*GO\s*$");
        await db.ExecuteAsync(batches[0].Replace(":ON ERROR EXIT", string.Empty));
        await db.ExecuteAsync("CREATE SCHEMA BibDedupe;");
        foreach (var declaration in new[]
        {
            "CREATE TABLE BibDedupe.Actions", "MERGE BibDedupe.Actions AS target", "CREATE TABLE BibDedupe.PairDecisions",
            "CREATE TABLE BibDedupe.DecisionQueue", "CREATE TABLE BibDedupe.DecisionBatches",
            "CREATE TABLE BibDedupe.DecisionBatchResults", "CREATE OR ALTER PROCEDURE BibDedupe.Skip",
            "CREATE OR ALTER PROCEDURE BibDedupe.CancelUnclaimedDecisionBatch",
            "CREATE OR ALTER PROCEDURE BibDedupe.ProcessDecisionBatch"
        })
        {
            await db.ExecuteAsync(batches.Single(batch => batch.Contains(declaration, StringComparison.Ordinal)));
        }

        // No Polaris database is present. These procedures intentionally have no bibliographic side effects.
        await db.ExecuteAsync("""
            CREATE PROCEDURE BibDedupe.MergeBibs @LeftBibId INT, @RightBibId INT, @UserEmail NVARCHAR(256)
            AS SELECT 1;
            """);
        await db.ExecuteAsync("""
            CREATE PROCEDURE BibDedupe.MarkNotDuplicate @LeftBibId INT, @RightBibId INT, @UserEmail NVARCHAR(256)
            AS THROW 51090, 'Synthetic decision failure.', 1;
            """);
    }

    private static Task AddDecisionsAsync(SqlConnection db) => db.ExecuteAsync("""
        INSERT INTO BibDedupe.DecisionQueue(UserEmail, LeftBibId, RightBibId, ActionId)
        VALUES (@Reviewer, 10, 20, 1), (@Reviewer, 30, 40, 2), (@OtherReviewer, 50, 60, 3);
        """, new { Reviewer, OtherReviewer });

    private sealed class AcknowledgingClient(IBackgroundJobClient client, bool loseAcknowledgement) : IBackgroundJobClient
    {
        public string? AcceptedJobId { get; private set; }

        public string Create(Job job, IState state)
        {
            AcceptedJobId = client.Create(job, state);
            return loseAcknowledgement
                ? throw new InvalidOperationException("Hangfire accepted the job but its acknowledgement was lost.")
                : AcceptedJobId;
        }

        public bool ChangeState(string jobId, IState state, string expectedState) =>
            client.ChangeState(jobId, state, expectedState);
    }

    private sealed class WorkerActivator(DecisionProcessingJob worker) : JobActivator
    {
        public override object ActivateJob(Type jobType) => worker;
    }

    private sealed class PerformedJobs : IServerFilter
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource<Exception?>> _completion = new();

        public Task<Exception?> WaitAsync(string jobId) => Completion(jobId).Task.WaitAsync(TestTimeout);

        public void OnPerforming(PerformingContext context) { }

        public void OnPerformed(PerformedContext context) =>
            Completion(context.BackgroundJob.Id).TrySetResult(context.Exception);

        private TaskCompletionSource<Exception?> Completion(string jobId) =>
            _completion.GetOrAdd(jobId, static _ => new(TaskCreationOptions.RunContinuationsAsynchronously));
    }
}
